using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Npgsql;
using static Bliss.Tests.Persistence.CommercialBridgeCheckoutFixture;

namespace Bliss.Tests.Persistence;

// Bridge 7931978325 / 7924348483 / 7924513517: the custom-quote production lifecycle (stage 7, ported from #910) applies
// ONE authoritative payment predicate when an order is opened, at every forward step and at every RESUMED: exactly one
// MATCHED settlement (the order's own), no observation needing a staff decision (only NOT_PAID and a same-payment
// DUPLICATE are informational), and no held payment attempt. Every settlement observation, payment event and production
// event is serialized on the same per-quote lock BEFORE any outcome-specific early return, so a late contradictory
// observation or hold cannot interleave with a forward step. Holds are append-only: nothing here clears one.
// Throwaway loopback PostgreSQL database, fake provider, FICTIONAL money. No network, no live payment, no migration of
// any real database.
public sealed class CustomQuoteProductionPaymentReviewPostgresTests
{
    private const string Art = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private sealed record Settled(Issued Issued, string Session, string Intent, Guid OrderId);

    private sealed record LateWrite(string Name, Func<NpgsqlConnection, NpgsqlTransaction, Settled, Task> Write, string Code);

    private static async Task<Settled> SettleAndOpenAsync(string target, CommercialBridgeFakeCheckoutProvider provider, CustomQuoteCheckoutService service,
        string label)
    {
        var (_, country, currency, floor, tax) = Markets.Single(m => m.Market == "MANILA");
        var issued = await IssueAndAcceptAsync(target, country, currency, floor, tax);
        Assert.Equal("CHECKOUT_READY", (await service.StartAsync(target, issued.Offer.Id, issued.Offer.AdvertiserId, "customer-a", Key,
            _ => Task.FromResult(true), CustomQuotePayment.DefaultReturnBaseUrl, default)).Outcome);
        var session = provider.SessionFor(issued.Offer.Id);
        var intent = "pi_test_production_" + label;
        provider.Pay(session, intent);
        Assert.Contains("MATCHED", (await service.ReconcileAsync(target, issued.Offer.Id, Key, true, default)).Recorded);
        var opened = await CustomQuoteProductionStore.OpenAsync(target, issued.Offer.Id, "producer", "open-" + label, default);
        Assert.Equal("OPENED", opened.Outcome);
        return new(issued, session, intent, opened.Id!.Value);
    }

    private static Task<CustomQuoteProductionStore.Result> Record(string target, Guid order, string ev, string key, string? artifact = null) =>
        CustomQuoteProductionStore.RecordAsync(target, order, ev, artifact, null, "producer", key, default);

    private static async Task InsertObservationAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Settled s, string outcome, string paymentReference)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO commercial.custom_quote_receipt_outcomes(id,offer_id,provider,provider_event_id,receipt_id,outcome,provider_payment_reference,
             amount_minor,currency_code,provider_paid_at,live_mode,observed_at)
            VALUES(gen_random_uuid(),@o,@p,@e,@r,@out,@pi,@amt,@cur,clock_timestamp(),true,clock_timestamp())
            """, c, tx);
        insert.Parameters.AddWithValue("o", s.Issued.Offer.Id);
        insert.Parameters.AddWithValue("p", CustomQuotePayment.Stripe);
        insert.Parameters.AddWithValue("e", "test:late:" + Guid.NewGuid().ToString("N"));
        insert.Parameters.AddWithValue("r", s.Session);
        insert.Parameters.AddWithValue("out", outcome);
        insert.Parameters.AddWithValue("pi", paymentReference);
        insert.Parameters.AddWithValue("amt", s.Issued.Offer.AmountMinor - 1);
        insert.Parameters.AddWithValue("cur", s.Issued.Offer.CurrencyCode);
        await insert.ExecuteNonQueryAsync();
    }

    private static async Task InsertHoldAsync(NpgsqlConnection c, NpgsqlTransaction tx, Settled s)
    {
        Guid instruction;
        await using (var read = new NpgsqlCommand("SELECT id FROM commercial.custom_quote_payment_instructions WHERE offer_id=@o", c, tx))
        {
            read.Parameters.AddWithValue("o", s.Issued.Offer.Id);
            instruction = (Guid)(await read.ExecuteScalarAsync())!;
        }
        await CustomQuoteCheckout.InsertEventAsync(c, tx, instruction, CustomQuotePayment.Stripe, "test:late-hold:" + Guid.NewGuid().ToString("N"),
            AttemptEvent.HeldForReconciliation, null, DateTimeOffset.UtcNow, default);
    }

    private static async Task InsertProductionEventAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid order, string ev)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO commercial.custom_quote_production_events(id,order_id,sequence,event,artifact_sha256,reference,recorded_by_subject,idempotency_key)
            SELECT gen_random_uuid(), @order, coalesce(max(sequence),0)+1, @ev, NULL, NULL, 'producer', @k
            FROM commercial.custom_quote_production_events WHERE order_id=@order
            """, c, tx);
        insert.Parameters.AddWithValue("order", order);
        insert.Parameters.AddWithValue("ev", ev);
        insert.Parameters.AddWithValue("k", "race-" + Guid.NewGuid().ToString("N"));
        await insert.ExecuteNonQueryAsync();
    }

    private static async Task<string> StageAsync(string target, Guid offerId)
    {
        await using var c = new NpgsqlConnection(target);
        await c.OpenAsync();
        var e = (await CustomQuoteFulfillmentReader.LoadAsync(c, null, [offerId], default))[offerId];
        return CustomQuoteFulfillment.Derive(new("ACCEPTED", e.PaymentsAvailable, e.Attempts, e.Observations, e.Production)).Code;
    }

    // Waits until another session is blocked on the per-quote advisory lock (bounded), proving serialization.
    private static async Task WaitForLockWaiterAsync(string target)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await CountAsync(target, "SELECT count(*) FROM pg_locks WHERE locktype='advisory' AND NOT granted AND database=(SELECT oid FROM pg_database WHERE datname=current_database())") > 0) return;
            await Task.Delay(50);
        }
        Assert.Fail("Expected a session waiting on the per-quote lock.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Forward_steps_and_resume_reuse_the_opening_payment_predicate_and_never_clear_a_hold()
    {
        var target = await CreateDatabaseAsync("production_payment_review", production: true);
        try
        {
            var provider = new CommercialBridgeFakeCheckoutProvider();
            var service = new CustomQuoteCheckoutService(provider);
            string Events(Guid order) => $"SELECT count(*) FROM commercial.custom_quote_production_events WHERE order_id='{order}'";

            // 1. Positive control: an ordinary production ON_HOLD / RESUMED with no payment problem works, and a same-payment
            //    DUPLICATE re-observation (reconciling the settled order again) is informational.
            var clean = await SettleAndOpenAsync(target, provider, service, "clean");
            Assert.Equal("RECORDED", (await Record(target, clean.OrderId, "BRIEF_RECORDED", "c1")).Outcome);
            Assert.Equal("RECORDED", (await Record(target, clean.OrderId, "ON_HOLD", "c2")).Outcome);
            Assert.Equal("PRODUCTION_ON_HOLD", (await Record(target, clean.OrderId, "IN_PRODUCTION", "c3")).Outcome);
            Assert.Equal("RECORDED", (await Record(target, clean.OrderId, "RESUMED", "c4")).Outcome);
            Assert.Contains("DUPLICATE", (await service.ReconcileAsync(target, clean.Issued.Offer.Id, Key, true, default)).Recorded);
            Assert.Equal("RECORDED", (await Record(target, clean.OrderId, "IN_PRODUCTION", "c5")).Outcome);
            Assert.Equal("RECORDED", (await Record(target, clean.OrderId, "QA_PASSED", "c6", Art)).Outcome);
            Assert.Equal("IN_PRODUCTION", await StageAsync(target, clean.Issued.Offer.Id));

            // 2. A late contradictory observation (another payment reference, wrong amount) after the order opened: every forward
            //    step and RESUMED is refused with the opening predicate's code; ON_HOLD stays allowed; the projection is review.
            var review = await SettleAndOpenAsync(target, provider, service, "review");
            Assert.Equal("RECORDED", (await Record(target, review.OrderId, "BRIEF_RECORDED", "r1")).Outcome);
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await InsertObservationAsync(c, null, review, "AMOUNT_MISMATCH", "pi_test_other_payment");
            }
            Assert.Equal("PAYMENT_REVIEW", await StageAsync(target, review.Issued.Offer.Id));
            Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED", (await Record(target, review.OrderId, "IN_PRODUCTION", "r2")).Outcome);
            Assert.Equal("RECORDED", (await Record(target, review.OrderId, "ON_HOLD", "r3")).Outcome);
            Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED", (await Record(target, review.OrderId, "RESUMED", "r4")).Outcome);
            Assert.Equal(2, await CountAsync(target, Events(review.OrderId)));   // no extra rows from refused steps

            // 3. A DUPLICATE for a DIFFERENT payment reference is a second payment, not a re-observation: blocking.
            var second = await SettleAndOpenAsync(target, provider, service, "second");
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await InsertObservationAsync(c, null, second, "DUPLICATE", "pi_test_second_payment");
            }
            Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED", (await Record(target, second.OrderId, "BRIEF_RECORDED", "s1")).Outcome);

            // 4. Late payment hold after exactly one MATCHED (a refund read on reconciliation): forward and RESUMED refused with
            //    PRODUCTION_PAYMENT_HELD; ON_HOLD allowed; the hold is append-only and is never removed to let RESUMED pass.
            var held = await SettleAndOpenAsync(target, provider, service, "held");
            Assert.Equal("RECORDED", (await Record(target, held.OrderId, "BRIEF_RECORDED", "h1")).Outcome);
            provider.Pay(held.Session, held.Intent, reversal: "REFUNDED");
            Assert.Equal(["HELD_FOR_RECONCILIATION"], (await service.ReconcileAsync(target, held.Issued.Offer.Id, Key, true, default)).Recorded);
            Assert.Equal(1, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{held.Issued.Offer.Id}' AND outcome='MATCHED'"));
            Assert.Equal("PAYMENT_REVIEW", await StageAsync(target, held.Issued.Offer.Id));
            Assert.Equal("PRODUCTION_PAYMENT_HELD", (await Record(target, held.OrderId, "IN_PRODUCTION", "h2")).Outcome);
            Assert.Equal("RECORDED", (await Record(target, held.OrderId, "ON_HOLD", "h3")).Outcome);
            Assert.Equal("PRODUCTION_PAYMENT_HELD", (await Record(target, held.OrderId, "RESUMED", "h4")).Outcome);
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var delete = new NpgsqlCommand("DELETE FROM commercial.custom_quote_payment_events WHERE event='HELD_FOR_RECONCILIATION'", c);
                await delete.ExecuteNonQueryAsync();
            });
            Assert.Equal("PRODUCTION_PAYMENT_HELD", (await Record(target, held.OrderId, "RESUMED", "h5")).Outcome);
            Assert.Equal(2, await CountAsync(target, Events(held.OrderId)));

            // 5. Precedence when both apply: the observation needing review is reported before the hold (as at opening), and
            //    lifecycle order is still checked first.
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await InsertObservationAsync(c, null, held, "CURRENCY_MISMATCH", "pi_test_third_payment");
            }
            Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED", (await Record(target, held.OrderId, "RESUMED", "h6")).Outcome);
            Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", (await Record(target, held.OrderId, "ON_HOLD", "h7")).Outcome);   // already on hold
            Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED", CustomQuoteProductionLifecycle.PaymentBlock(1, true, true));

            // 6. Opening refuses the same evidence with the same codes.
            var unopened = await IssueAndAcceptAsync(target, "PH", "PHP", 4_200.00m, 1_200);
            Assert.Equal("CHECKOUT_READY", (await service.StartAsync(target, unopened.Offer.Id, unopened.Offer.AdvertiserId, "customer-a", Key,
                _ => Task.FromResult(true), CustomQuotePayment.DefaultReturnBaseUrl, default)).Outcome);
            var unopenedSession = provider.SessionFor(unopened.Offer.Id);
            provider.Pay(unopenedSession, "pi_test_production_unopened");
            Assert.Contains("MATCHED", (await service.ReconcileAsync(target, unopened.Offer.Id, Key, true, default)).Recorded);
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await InsertObservationAsync(c, null, new Settled(unopened, unopenedSession, "pi_test_production_unopened", Guid.Empty),
                    "AMOUNT_MISMATCH", "pi_test_unopened_other");
            }
            Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED",
                (await CustomQuoteProductionStore.OpenAsync(target, unopened.Offer.Id, "producer", "open-unopened", default)).Outcome);
            Assert.Equal(0, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_production_orders WHERE offer_id='{unopened.Offer.Id}'"));
        }
        finally
        {
            await DropDatabaseAsync(target);
        }
    }

    [CampaignAuthorityPostgresFact]
    public async Task Late_observations_and_holds_are_serialized_with_forward_steps_in_both_commit_orders()
    {
        var target = await CreateDatabaseAsync("production_payment_race", production: true);
        try
        {
            var provider = new CommercialBridgeFakeCheckoutProvider();
            var service = new CustomQuoteCheckoutService(provider);
            var late = new LateWrite[]
            {
                new("observation", (c, tx, s) => InsertObservationAsync(c, tx, s, "AMOUNT_MISMATCH", "pi_test_race_other"), "PRODUCTION_PAYMENT_REVIEW_REQUIRED"),
                new("hold", (c, tx, s) => InsertHoldAsync(c, tx, s), "PRODUCTION_PAYMENT_HELD"),
            };
            foreach (var (name, write, code) in late)
            {
                // Receipt/hold first: the forward step waits on the quote lock, then sees the committed evidence and is refused.
                var first = await SettleAndOpenAsync(target, provider, service, name + "_first");
                Assert.Equal("RECORDED", (await Record(target, first.OrderId, "BRIEF_RECORDED", name + "-f1")).Outcome);
                await using (var a = new NpgsqlConnection(target))
                await using (var b = new NpgsqlConnection(target))
                {
                    await a.OpenAsync();
                    await b.OpenAsync();
                    await using var ta = await a.BeginTransactionAsync();
                    await write(a, ta, first);
                    await using var tb = await b.BeginTransactionAsync();
                    var forward = InsertProductionEventAsync(b, tb, first.OrderId, "IN_PRODUCTION");
                    await WaitForLockWaiterAsync(target);
                    Assert.False(forward.IsCompleted);
                    await ta.CommitAsync();
                    var refused = await Assert.ThrowsAsync<PostgresException>(() => forward);
                    Assert.Equal(code, refused.MessageText);
                }
                Assert.Equal(1, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_production_events WHERE order_id='{first.OrderId}'"));
                Assert.Equal("PAYMENT_REVIEW", await StageAsync(target, first.Issued.Offer.Id));

                // Forward first: it may finish before the late evidence; the evidence then waits and commits; the projection goes
                // to payment review and every further forward step or RESUMED is refused. Nothing is claimed retroactively.
                var second = await SettleAndOpenAsync(target, provider, service, name + "_second");
                Assert.Equal("RECORDED", (await Record(target, second.OrderId, "BRIEF_RECORDED", name + "-s1")).Outcome);
                await using (var a = new NpgsqlConnection(target))
                await using (var b = new NpgsqlConnection(target))
                {
                    await a.OpenAsync();
                    await b.OpenAsync();
                    await using var tb = await b.BeginTransactionAsync();
                    await InsertProductionEventAsync(b, tb, second.OrderId, "IN_PRODUCTION");
                    await using var ta = await a.BeginTransactionAsync();
                    var evidence = write(a, ta, second);
                    await WaitForLockWaiterAsync(target);
                    Assert.False(evidence.IsCompleted);
                    await tb.CommitAsync();
                    await evidence;
                    await ta.CommitAsync();
                }
                Assert.Equal(2, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_production_events WHERE order_id='{second.OrderId}'"));
                Assert.Equal("PAYMENT_REVIEW", await StageAsync(target, second.Issued.Offer.Id));
                Assert.Equal(code, (await Record(target, second.OrderId, "QA_PASSED", name + "-s2", Art)).Outcome);
                Assert.Equal("RECORDED", (await Record(target, second.OrderId, "ON_HOLD", name + "-s3")).Outcome);
                Assert.Equal(code, (await Record(target, second.OrderId, "RESUMED", name + "-s4")).Outcome);
            }
        }
        finally
        {
            await DropDatabaseAsync(target);
        }
    }
}
