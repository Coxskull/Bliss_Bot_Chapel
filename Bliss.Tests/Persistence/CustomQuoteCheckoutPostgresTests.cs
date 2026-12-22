using System.Net;
using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Migrations;
using Bliss.Tests.Api;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Issue #891 stage 5 end to end on a throwaway database with a FAKE provider (no network, no real payment): issue and
// accept a synthetic offer, start checkout (instruction persisted before the request, binding before the link), lose a
// response and retry the identical request, reuse an open session, expire and re-attempt, refuse on a provider
// rejection or an unverified merchant, then reconcile: an exact paid session settles once; a tampered amount or a
// session that does not name the offer never settles.
public sealed class CustomQuoteCheckoutPostgresTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private sealed class FakeProvider : ICustomQuoteCheckoutProvider
    {
        public string Provider => CustomQuotePayment.Stripe;
        public bool Configured => true;
        public CheckoutCreationStatus NextCreate { get; set; } = CheckoutCreationStatus.Created;
        public List<string> Requests { get; } = [];
        public Dictionary<string, CheckoutSessionState> Sessions { get; } = [];
        public Dictionary<string, string> SnapshotBySession { get; } = [];

        // When set, a create call signals Entered and then waits for Release: the send is in flight.
        public TaskCompletionSource? Entered { get; set; }
        public TaskCompletionSource? Release { get; set; }

        public async Task<CheckoutCreation> CreateSessionAsync(string requestSnapshot, CancellationToken ct)
        {
            lock (Requests) Requests.Add(requestSnapshot);
            if (Release is { } gate)
            {
                Entered?.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
            lock (Requests) return Create(requestSnapshot);
        }

        private CheckoutCreation Create(string requestSnapshot)
        {
            if (NextCreate != CheckoutCreationStatus.Created) return new CheckoutCreation(NextCreate, null, null, "fake");
            // Like the provider: the same idempotency key returns the same session.
            using var json = JsonDocument.Parse(requestSnapshot);
            var session = "cs_test_" + json.RootElement.GetProperty("idempotency_key").GetString()!.Replace("-", "_");
            SnapshotBySession[session] = requestSnapshot;
            Sessions.TryAdd(session, Open(session));
            return new CheckoutCreation(CheckoutCreationStatus.Created, session, "https://checkout.example/" + session, null);
        }

        public Task<CheckoutSessionState> ReadSessionAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(Sessions.TryGetValue(sessionId, out var s) ? s
                : new CheckoutSessionState(false, null, null, null, 0, null, false, null, new Dictionary<string, string>(), new Dictionary<string, string>(), null, null, null));

        private static CheckoutSessionState Open(string session) => new(true, "open", "unpaid", null, 0, null, true, null,
            new Dictionary<string, string>(), new Dictionary<string, string>(), null, null, "https://checkout.example/" + session);

        // The provider's own record of a completed payment for a session: amounts and metadata exactly as requested.
        public void Pay(string session, string intent, long? amountOverride = null, bool nameOffer = true, string? reversal = null)
        {
            using var json = JsonDocument.Parse(SnapshotBySession[session]);
            var root = json.RootElement;
            var metadata = root.GetProperty("metadata").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!);
            if (!nameOffer) metadata["alpha_offer_id"] = Guid.NewGuid().ToString("D");
            var paid = amountOverride ?? root.GetProperty("unit_amount").GetInt64();
            var currency = root.GetProperty("currency").GetString();
            // The provider's subtotal, the PaymentIntent's received money and the one line item (quantity 1 at the charged
            // amount) agree with the session total.
            Sessions[session] = new(true, "complete", "paid", intent, paid,
                currency, true, root.GetProperty("client_reference_id").GetString(), metadata, metadata, "succeeded",
                DateTimeOffset.UtcNow, null, reversal, paid, paid, currency, new CheckoutLineItem[] { new(1, paid, paid, paid, currency) });
        }

        public void Expire(string session) => Sessions[session] = Sessions[session] with { Status = "expired", Url = null };
    }

    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci" or "task3b_disposable_ci"))
            throw new InvalidOperationException("Custom quote checkout tests require a loopback campaign_test or bliss_ci fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Checkout_persists_before_requesting_retries_identically_and_settles_only_exact_verified_payments()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_checkout_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(connection))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        builder.Database = database;
        var target = builder.ConnectionString;
        try
        {
            async Task<long> Count(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            async Task<string?> Scalar(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return (await cmd.ExecuteScalarAsync())?.ToString();
            }
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                foreach (var sql in new[] { CustomQuotePersistence.UpSql, CustomQuotePayments.UpSql, CustomQuoteProduction.UpSql })
                {
                    await using var up = new NpgsqlCommand(sql, c);
                    await up.ExecuteNonQueryAsync();
                }
            }
            var input = CustomQuoteDeskTests.Input();
            async Task<CustomQuoteOfferStore.StoredOffer> IssueAndAccept()
            {
                var snapshot = CustomQuoteDeskTests.Snapshot(quoteId: Guid.NewGuid());
                var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
                var composition = CustomQuoteDesk.Compose(snapshot, input, 1, at);
                CustomQuoteOfferStore.StoredOffer offer;
                await using (var c = new NpgsqlConnection(target))
                {
                    await c.OpenAsync();
                    await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
                    var issued = await CustomQuoteOfferStore.IssueAsync(c, tx, snapshot.QuoteId, v => Task.FromResult<CustomQuoteOfferStore.IssueSource?>(
                        new(CustomQuoteDesk.Compose(snapshot, input, v, at), snapshot.ApprovalDecisionId!.Value, snapshot.VersionAuthor)),
                        Key, "issuer-subject", Guid.NewGuid().ToString("D"), composition.PreviewSha256, CustomQuoteDesk.InputSha256(snapshot.QuoteId, input), default);
                    offer = issued.Offer ?? throw new InvalidOperationException(issued.RefusalCode);
                }
                await using (var c = new NpgsqlConnection(target))
                {
                    await c.OpenAsync();
                    await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
                    var accepted = await CustomQuoteAcceptance.AcceptAsync(c, tx, offer.Id, offer.AdvertiserId, "customer-a", offer.BindingDigest,
                        composition.TermsSha256, Guid.NewGuid().ToString("D"), Key, default);
                    Assert.Equal("ACCEPTED", accepted.Outcome);
                }
                return offer;
            }

            var provider = new FakeProvider();
            var service = new CustomQuoteCheckoutService(provider);
            var verified = true;
            Task<CustomQuoteCheckout.CheckoutResult> Start(CustomQuoteOfferStore.StoredOffer o, Guid? advertiser = null) =>
                service.StartAsync(target, o.Id, advertiser ?? o.AdvertiserId, "customer-a", Key, _ => Task.FromResult(verified),
                    CustomQuotePayment.DefaultReturnBaseUrl, default);

            // 1. Happy path: instruction persisted, then the provider request, then the binding, then the link.
            var a = await IssueAndAccept();
            Assert.Equal("NOT_FOUND", (await Start(a, Guid.NewGuid())).Outcome);   // another advertiser
            var ready = await Start(a);
            Assert.Equal(("CHECKOUT_READY", 1), (ready.Outcome, ready.Attempt));
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_bindings b JOIN commercial.custom_quote_payment_instructions i ON i.id=b.instruction_id WHERE i.offer_id='{a.Id}'"));
            Assert.Equal(1, provider.Requests.Count);
            Assert.Contains("\"unit_amount\":1344000", provider.Requests[0]);
            // 2. An open session is reused, never duplicated.
            Assert.Equal("OPEN_SESSION_REUSED", (await Start(a)).Outcome);
            Assert.Equal(1, provider.Requests.Count);
            // 3. Expired unpaid -> reconciliation records it -> a new attempt is allowed.
            var sessionA1 = provider.Sessions.Keys.Single();
            provider.Expire(sessionA1);
            Assert.Equal(["SESSION_EXPIRED_UNPAID"], (await service.ReconcileAsync(target, a.Id, Key, true, default)).Recorded);
            var second = await Start(a);
            Assert.Equal(("CHECKOUT_READY", 2), (second.Outcome, second.Attempt));
            // 4. Paid exactly -> linked and settled once; nothing further can be started.
            var sessionA2 = provider.Sessions.Keys.Single(k => k != sessionA1);
            provider.Pay(sessionA2, "pi_test_a2");
            Assert.Contains("MATCHED", (await service.ReconcileAsync(target, a.Id, Key, true, default)).Recorded);
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{a.Id}' AND outcome='MATCHED'"));
            Assert.Empty((await service.ReconcileAsync(target, a.Id, Key, true, default)).Recorded.Where(x => x == "MATCHED"));   // idempotent
            Assert.Equal("PAYMENT_LINKED_OR_SETTLED", (await Start(a)).Outcome);

            // 5. Lost response: the same attempt is retried with the byte-identical persisted request.
            var b = await IssueAndAccept();
            provider.NextCreate = CheckoutCreationStatus.Unknown;
            Assert.Equal("PROVIDER_OUTCOME_UNKNOWN", (await Start(b)).Outcome);
            provider.NextCreate = CheckoutCreationStatus.Created;
            var retried = await Start(b);
            Assert.Equal(("CHECKOUT_READY", 1), (retried.Outcome, retried.Attempt));
            Assert.Equal(provider.Requests[^2], provider.Requests[^1]);
            // 6. A provider amount that differs from the offer never settles. The provider's line item (charged at the other
            //    amount) no longer equals the persisted request, so it is held before any link, never matched.
            var sessionB = provider.SnapshotBySession.Single(x => x.Value == provider.Requests[^1]).Key;
            provider.Pay(sessionB, "pi_test_b", amountOverride: 1_000_000);
            Assert.Equal(["HELD_FOR_RECONCILIATION"], (await service.ReconcileAsync(target, b.Id, Key, true, default)).Recorded);
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{b.Id}' AND e.provider_event_id LIKE '%:line:LINE_ITEM_UNIT_AMOUNT_MISMATCH'"));
            Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{b.Id}' AND outcome='MATCHED'"));

            // 7. Provider rejection is confirmed non-creation: the next attempt is allowed.
            var c3 = await IssueAndAccept();
            provider.NextCreate = CheckoutCreationStatus.Rejected;
            Assert.Equal("PROVIDER_REJECTED", (await Start(c3)).Outcome);
            provider.NextCreate = CheckoutCreationStatus.Created;
            var afterRejection = await Start(c3);
            Assert.Equal(("CHECKOUT_READY", 2), (afterRejection.Outcome, afterRejection.Attempt));
            // 8. A paid session that does not name this offer is held, never linked or settled.
            var sessionC = provider.SnapshotBySession.Where(x => x.Value.Contains(c3.Id.ToString("D"))).Select(x => x.Key).Single();
            provider.Pay(sessionC, "pi_test_c", nameOffer: false);
            Assert.Equal(["HELD_FOR_RECONCILIATION"], (await service.ReconcileAsync(target, c3.Id, Key, true, default)).Recorded);
            Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{c3.Id}' AND e.event='PAYMENT_LINKED'"));

            // 9a. A late provider payment on an attempt that was already closed and superseded is held, never linked or settled.
            var late = await IssueAndAccept();
            Assert.Equal("CHECKOUT_READY", (await Start(late)).Outcome);
            var lateFirst = provider.SnapshotBySession.Where(x => x.Value.Contains(late.Id.ToString("D"))).Select(x => x.Key).Single();
            provider.Expire(lateFirst);
            Assert.Equal(["SESSION_EXPIRED_UNPAID"], (await service.ReconcileAsync(target, late.Id, Key, true, default)).Recorded);
            Assert.Equal("CHECKOUT_READY", (await Start(late)).Outcome);
            provider.Pay(lateFirst, "pi_test_late");
            Assert.Contains("HELD_FOR_RECONCILIATION", (await service.ReconcileAsync(target, late.Id, Key, true, default)).Recorded);
            Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{late.Id}' AND outcome='MATCHED'"));
            Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{late.Id}' AND e.event='PAYMENT_LINKED'"));

            // 10. Concurrency: while one request's provider send is in flight, a second checkout request and a reconciliation
            //     for the same offer are refused CHECKOUT_IN_PROGRESS without touching the provider or the database, so no
            //     second attempt, second session or racing outcome record can exist. A different offer is not blocked.
            var e = await IssueAndAccept();
            var other = await IssueAndAccept();
            provider.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestsBefore = provider.Requests.Count;
            var inFlight = Start(e);
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("CHECKOUT_IN_PROGRESS", (await Start(e)).Outcome);
            Assert.Equal("CHECKOUT_IN_PROGRESS", (await service.ReconcileAsync(target, e.Id, Key, true, default)).Outcome);
            Assert.Equal(requestsBefore + 1, provider.Requests.Count);
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_instructions WHERE offer_id='{e.Id}'"));
            var otherStart = Start(other);   // independent offer: its own lease, enters the provider too
            provider.Release.SetResult();
            Assert.Equal(("CHECKOUT_READY", 1), ((await inFlight).Outcome, (await inFlight).Attempt));
            Assert.Equal("CHECKOUT_READY", (await otherStart).Outcome);
            provider.Entered = null;
            provider.Release = null;
            // After release the lease is free: the open session is reused, never duplicated.
            Assert.Equal("OPEN_SESSION_REUSED", (await Start(e)).Outcome);
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_instructions WHERE offer_id='{e.Id}'"));
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_bindings b JOIN commercial.custom_quote_payment_instructions i ON i.id=b.instruction_id WHERE i.offer_id='{e.Id}'"));
            // A misconfigured return origin is refused before any attempt exists.
            var f = await IssueAndAccept();
            Assert.Equal("RETURN_ORIGIN_NOT_AUTHORIZED", (await service.StartAsync(target, f.Id, f.AdvertiserId, "customer-a", Key, _ => Task.FromResult(true),
                "https://attacker.example", default)).Outcome);
            Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_instructions WHERE offer_id='{f.Id}'"));

            // 10b. Factory overlap reproducer: A commits attempt 1 and pauses inside its merchant check; B (a retry of the same
            //      offer) is refused CHECKOUT_IN_PROGRESS instead of sending attempt 1; A then records the confirmed
            //      non-creation truthfully; C allocates attempt 2. Exactly one provider session exists and it is bound.
            var g = await IssueAndAccept();
            var merchantEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var merchantAnswer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sessionsBefore = provider.Sessions.Count;
            var paused = service.StartAsync(target, g.Id, g.AdvertiserId, "customer-a", Key, async token =>
            {
                merchantEntered.TrySetResult();
                return await merchantAnswer.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            }, CustomQuotePayment.DefaultReturnBaseUrl, default);
            await merchantEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("CHECKOUT_IN_PROGRESS", (await Start(g)).Outcome);
            Assert.Equal(sessionsBefore, provider.Sessions.Count);                        // B never reached the provider
            merchantAnswer.SetResult(false);
            Assert.Equal("MERCHANT_NOT_VERIFIED", (await paused).Outcome);
            var c2 = await Start(g);
            Assert.Equal(("CHECKOUT_READY", 2), (c2.Outcome, c2.Attempt));
            Assert.Equal(sessionsBefore + 1, provider.Sessions.Count);
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_bindings b JOIN commercial.custom_quote_payment_instructions i ON i.id=b.instruction_id WHERE i.offer_id='{g.Id}'"));

            // 10c. Factory reversal reproducer: a refunded, partially refunded or disputed charge before the first
            //      reconciliation is held, never linked or settled; a reversal after settlement puts the order on hold.
            foreach (var reversal in new[] { "REFUNDED", "PARTIALLY_REFUNDED", "DISPUTED", "REVERSAL_EVIDENCE_MISSING" })
            {
                var r = await IssueAndAccept();
                Assert.Equal("CHECKOUT_READY", (await Start(r)).Outcome);
                var session = provider.SnapshotBySession.Where(x => x.Value.Contains(r.Id.ToString("D"))).Select(x => x.Key).Single();
                provider.Pay(session, "pi_test_rev_" + reversal.ToLowerInvariant(), reversal: reversal);
                Assert.Equal(["HELD_FOR_RECONCILIATION"], (await service.ReconcileAsync(target, r.Id, Key, true, default)).Recorded);
                Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{r.Id}'"));
                Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{r.Id}' AND e.event='PAYMENT_LINKED'"));
                Assert.Equal("HELD_FOR_RECONCILIATION", (await Start(r)).Outcome);     // held: no new attempt, no second session
            }
            var settled = await IssueAndAccept();
            Assert.Equal("CHECKOUT_READY", (await Start(settled)).Outcome);
            var settledSession = provider.SnapshotBySession.Where(x => x.Value.Contains(settled.Id.ToString("D"))).Select(x => x.Key).Single();
            provider.Pay(settledSession, "pi_test_settled");
            Assert.Contains("MATCHED", (await service.ReconcileAsync(target, settled.Id, Key, true, default)).Recorded);
            provider.Pay(settledSession, "pi_test_settled", reversal: "REFUNDED");
            Assert.Equal(["HELD_FOR_RECONCILIATION"], (await service.ReconcileAsync(target, settled.Id, Key, true, default)).Recorded);
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{settled.Id}' AND e.event='HELD_FOR_RECONCILIATION'"));

            // 9. Unverified merchant: nothing is sent, the attempt is closed as not created.
            var d = await IssueAndAccept();
            verified = false;
            var before = provider.Requests.Count;
            Assert.Equal("MERCHANT_NOT_VERIFIED", (await Start(d)).Outcome);
            Assert.Equal(before, provider.Requests.Count);
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{d.Id}' AND e.event='CREATION_FAILED_CONFIRMED'"));

            // 11. Fulfillment derived from the recorded evidence: production is authorized only for the exactly settled offer.
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                var all = new[] { a, b, c3, late, d, e, other, f };
                var evidence = await CustomQuoteFulfillmentReader.LoadAsync(c, null, all.Select(o => o.Id).ToList(), default);
                string StageOf(CustomQuoteOfferStore.StoredOffer o)
                {
                    var x = evidence[o.Id];
                    Assert.True(x.PaymentsAvailable);
                    return CustomQuoteFulfillment.Derive(new("ACCEPTED", x.PaymentsAvailable, x.Attempts, x.Observations)).Code;
                }
                Assert.Equal("PAID_READY_FOR_PRODUCTION", StageOf(a));   // attempt 1 expired, attempt 2 linked and MATCHED
                Assert.Equal("PAYMENT_REVIEW", StageOf(b));              // other amount: line item differs from the request, held before link
                Assert.Equal("PAYMENT_REVIEW", StageOf(c3));             // paid session not naming the offer: held
                Assert.Equal("PAYMENT_REVIEW", StageOf(late));           // late payment on a closed attempt: held
                Assert.Equal("AWAITING_CHECKOUT", StageOf(d));           // confirmed not created
                Assert.Equal("AWAITING_PAYMENT", StageOf(e));            // open session
                Assert.Equal("AWAITING_CHECKOUT", StageOf(f));           // no attempt (origin refused before allocation)
                Assert.Single(all, o => CustomQuoteFulfillment.Derive(new("ACCEPTED", true, evidence[o.Id].Attempts, evidence[o.Id].Observations)).ProductionAuthorized);
                var staff = await CustomQuoteFulfillmentReader.StaffOrdersAsync(c, DateTimeOffset.UtcNow, 50, default);
                Assert.Contains(staff, x => x.Offer.Id == a.Id && x.State == "ACCEPTED");
            }

            // 12. Production orders (stage 7): opened only for the cleanly settled offer, once, bound to its terms; every
            //     other payment state is refused by the database; the lifecycle advances in order and fulfillment follows it.
            Task<CustomQuoteProductionStore.Result> Open(CustomQuoteOfferStore.StoredOffer o, string key) =>
                CustomQuoteProductionStore.OpenAsync(target, o.Id, "producer", key, default);
            Assert.Equal("PRODUCTION_SETTLEMENT_NOT_MATCHED", (await Open(b, "o-b")).Outcome);          // held (line item), never MATCHED
            Assert.Equal("PRODUCTION_SETTLEMENT_NOT_MATCHED", (await Open(c3, "o-c3")).Outcome);        // held, never settled
            Assert.Equal("PRODUCTION_SETTLEMENT_NOT_MATCHED", (await Open(e, "o-e")).Outcome);          // open session, unpaid
            Assert.Equal("PRODUCTION_PAYMENT_HELD", (await Open(settled, "o-settled")).Outcome);        // refunded after MATCHED
            var opened = await Open(a, "o-a");
            Assert.Equal(("OPENED", false), (opened.Outcome, opened.Replay));
            var replayed = await Open(a, "o-a");
            Assert.Equal(("OPENED", true, opened.Id), (replayed.Outcome, replayed.Replay, replayed.Id));       // exact replay
            Assert.Equal("IDEMPOTENCY_CONFLICT", (await Open(b, "o-a")).Outcome);                      // same key, other offer
            Assert.Equal(("PRODUCTION_ORDER_EXISTS", opened.Id), ((await Open(a, "o-a2")).Outcome, (await Open(a, "o-a3")).Id));
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_production_orders WHERE offer_id='{a.Id}'"));

            var order = opened.Id!.Value;
            var art = new string('a', 64);
            Task<CustomQuoteProductionStore.Result> Record(string ev, string key, string? artifact = null) =>
                CustomQuoteProductionStore.RecordAsync(target, order, ev, artifact, "factory-job-1", "producer", key, default);
            Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", (await Record("IN_PRODUCTION", "p0")).Outcome);
            Assert.Equal("RECORDED", (await Record("BRIEF_RECORDED", "p1")).Outcome);
            Assert.True((await Record("BRIEF_RECORDED", "p1")).Replay);
            Assert.Equal("IDEMPOTENCY_CONFLICT", (await Record("IN_PRODUCTION", "p1")).Outcome);
            Assert.Equal("RECORDED", (await Record("IN_PRODUCTION", "p2")).Outcome);
            Assert.Equal("PRODUCTION_EVENT_INVALID", (await Record("QA_PASSED", "p3")).Outcome);      // QA needs the artifact digest
            Assert.Equal("RECORDED", (await Record("QA_PASSED", "p4", art)).Outcome);
            Assert.Equal("PRODUCTION_DELIVERY_NOT_QA_ARTIFACT", (await Record("DELIVERED", "p5", new string('b', 64))).Outcome);
            Assert.Equal("RECORDED", (await Record("DELIVERED", "p6", art)).Outcome);
            Assert.Equal("PRODUCTION_ORDER_NOT_FOUND", (await CustomQuoteProductionStore.RecordAsync(target, Guid.NewGuid(), "BRIEF_RECORDED", null, null,
                "producer", "p7", default)).Outcome);

            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                var ev = (await CustomQuoteFulfillmentReader.LoadAsync(c, null, [a.Id], default))[a.Id];
                Assert.Equal(order, ev.ProductionOrderId);
                Assert.Equal(["BRIEF_RECORDED", "IN_PRODUCTION", "QA_PASSED", "DELIVERED"], ev.Production!.Select(x => x.Event));
                var stage = CustomQuoteFulfillment.Derive(new("ACCEPTED", ev.PaymentsAvailable, ev.Attempts, ev.Observations, ev.Production));
                Assert.Equal("DELIVERED", stage.Code);
                Assert.False(CustomQuoteFulfillment.ForStaff(stage, new("ACCEPTED", true, ev.Attempts, ev.Observations, ev.Production), true).StartProduction);
            }
            // Delivery acceptance is the customer's own action, for the exact delivered artifact of their own offer.
            Task<CustomQuoteProductionStore.Result> AcceptDelivery(Guid advertiser, string artifact, string key) =>
                CustomQuoteProductionStore.CustomerAcceptDeliveryAsync(target, a.Id, advertiser, "customer-a", artifact, key, default);
            Assert.Equal("PRODUCTION_ORDER_NOT_FOUND", (await AcceptDelivery(Guid.NewGuid(), art, "c0")).Outcome);   // another business
            Assert.Equal("DELIVERY_ARTIFACT_MISMATCH", (await AcceptDelivery(a.AdvertiserId, new string('b', 64), "c1")).Outcome);
            var acceptedDelivery = await AcceptDelivery(a.AdvertiserId, art, "c2");
            Assert.Equal(("RECORDED", false), (acceptedDelivery.Outcome, acceptedDelivery.Replay));
            Assert.True((await AcceptDelivery(a.AdvertiserId, art, "c2")).Replay);
            Assert.Equal("customer-a", await Scalar($"SELECT recorded_by_subject FROM commercial.custom_quote_production_events WHERE order_id='{order}' AND event='CUSTOMER_ACCEPTED'"));
            Assert.Equal("delivered:" + art, await Scalar($"SELECT reference FROM commercial.custom_quote_production_events WHERE order_id='{order}' AND event='CUSTOMER_ACCEPTED'"));
            Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", (await Record("ON_HOLD", "p9")).Outcome);
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                var ev = (await CustomQuoteFulfillmentReader.LoadAsync(c, null, [a.Id], default))[a.Id];
                Assert.Equal("COMPLETED", CustomQuoteFulfillment.Derive(new("ACCEPTED", true, ev.Attempts, ev.Observations, ev.Production)).Code);
            }
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand("UPDATE commercial.custom_quote_production_events SET reference='x'", c);
                await cmd.ExecuteNonQueryAsync();
            });
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(connection);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
