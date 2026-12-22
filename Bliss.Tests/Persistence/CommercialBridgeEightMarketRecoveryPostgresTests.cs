using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using static Bliss.Tests.Persistence.CommercialBridgeCheckoutFixture;

namespace Bliss.Tests.Persistence;

// AGM-COMMERCIAL-BRIDGE-20261218-01, remaining gaps 1 and 3, service level on a THROWAWAY loopback PostgreSQL database with a
// FAKE provider, for each of the eight pilot markets:
//   1. Line-item readback: a paid session whose single line item does not carry exactly the persisted request's quantity,
//      unit amount and currency is held for staff before any link or settlement, even when the aggregate total, the
//      PaymentIntent's received money and the session subtotal all agree.
//   3. Replay and lost-response recovery: a replayed acceptance, a lost provider request, a lost provider RESPONSE (session
//      created, caller never told), repeated checkout calls and repeated or concurrent reconciliation all preserve the
//      frozen terms (amount, currency, binding digest, terms digest, the byte-identical request) and leave exactly one
//      instruction, one binding, one PaymentIntent link and one MATCHED outcome: no duplicated payment or settlement.
// Every market, amount, tax rate and key is FICTIONAL. No network, no real provider, no live payment.
public sealed class CommercialBridgeEightMarketRecoveryPostgresTests
{
    private static Task<CustomQuoteCheckout.CheckoutResult> Start(CustomQuoteCheckoutService service, string target, Issued issued) =>
        service.StartAsync(target, issued.Offer.Id, issued.Offer.AdvertiserId, "customer-a", Key, _ => Task.FromResult(true),
            CustomQuotePayment.DefaultReturnBaseUrl, default);

    [CampaignAuthorityPostgresFact]
    public async Task Every_pilot_market_holds_a_paid_session_whose_line_item_quantity_or_unit_differs_even_when_the_total_agrees()
    {
        var target = await CreateDatabaseAsync("eight_market_line_items");
        try
        {
            var provider = new CommercialBridgeFakeCheckoutProvider();
            var service = new CustomQuoteCheckoutService(provider);
            var holds = 0;
            foreach (var (market, country, currency, floor, taxBp) in Markets)
            {
                var probe = await IssueAsync(target, country, currency, floor, taxBp);
                var unit = probe.ProviderAmount;
                var cur = currency.ToLowerInvariant();
                // Each variant keeps the session total, subtotal and received money equal to the requested amount.
                var variants = new List<(string Name, string Code, IReadOnlyList<CheckoutLineItem>? Lines)>
                {
                    ("quantity_times_unit_one", "LINE_ITEM_QUANTITY_MISMATCH", new CheckoutLineItem[] { new(unit, 1, unit, unit, cur) }),
                    ("split_over_two_lines", "LINE_ITEM_COUNT_MISMATCH", new CheckoutLineItem[] { new(1, unit - 1, unit - 1, unit - 1, cur), new(1, 1, 1, 1, cur) }),
                    ("discounted_higher_unit", "LINE_ITEM_UNIT_AMOUNT_MISMATCH", new CheckoutLineItem[] { new(1, unit + 1, unit + 1, unit, cur) }),
                    ("zero_quantity", "LINE_ITEM_QUANTITY_MISMATCH", new CheckoutLineItem[] { new(0, unit, unit, unit, cur) }),
                    ("line_items_missing", "LINE_ITEMS_MISSING", null),
                };
                if (unit % 2 == 0) variants.Add(("two_at_half_price", "LINE_ITEM_QUANTITY_MISMATCH", new CheckoutLineItem[] { new(2, unit / 2, unit, unit, cur) }));
                foreach (var (name, code, lines) in variants)
                {
                    var issued = await IssueAndAcceptAsync(target, country, currency, floor, taxBp);
                    Assert.Equal(unit, issued.ProviderAmount);
                    Assert.Equal("CHECKOUT_READY", (await Start(service, target, issued)).Outcome);
                    var session = provider.SessionFor(issued.Offer.Id);
                    provider.Pay(session, $"pi_test_line_{name}_{market.ToLowerInvariant()}", readback: s => s with { LineItems = lines });
                    var state = provider.Sessions[session];
                    Assert.Null(state.MoneyHold());   // the aggregate money agrees; only the line items differ
                    Assert.Equal(code, state.LineItemHold(provider.SnapshotBySession[session]));
                    Assert.Equal(["HELD_FOR_RECONCILIATION"], (await service.ReconcileAsync(target, issued.Offer.Id, Key, true, default)).Recorded);
                    Assert.Equal(0, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{issued.Offer.Id}'"));
                    Assert.Equal(0, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{issued.Offer.Id}' AND e.event='PAYMENT_LINKED'"));
                    Assert.Equal(1, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{issued.Offer.Id}' AND e.event='HELD_FOR_RECONCILIATION' AND e.provider_event_id='alpha:held:{session}:line:{code}'"));
                    // Held attempts are not read again and no new attempt or session is started for the offer.
                    Assert.Empty((await service.ReconcileAsync(target, issued.Offer.Id, Key, true, default)).Recorded);
                    var requests = provider.Requests.Count;
                    Assert.Equal("HELD_FOR_RECONCILIATION", (await Start(service, target, issued)).Outcome);
                    Assert.Equal(requests, provider.Requests.Count);
                    Assert.Equal(1, provider.SessionsFor(issued.Offer.Id));
                    holds++;
                }

                // Control: the exact single line settles exactly once in the market's currency.
                var exact = await IssueAndAcceptAsync(target, country, currency, floor, taxBp);
                Assert.Equal("CHECKOUT_READY", (await Start(service, target, exact)).Outcome);
                provider.Pay(provider.SessionFor(exact.Offer.Id), "pi_test_line_exact_" + market.ToLowerInvariant());
                Assert.Contains("MATCHED", (await service.ReconcileAsync(target, exact.Offer.Id, Key, true, default)).Recorded);
                var settled = await RowsAsync(target, $"SELECT amount_minor, currency_code FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{exact.Offer.Id}' AND outcome='MATCHED'");
                Assert.Equal((exact.Offer.AmountMinor, currency), ((long)settled.Single()[0]!, (string)settled.Single()[1]!));
            }
            Assert.True(holds >= Markets.Length * 5, "holds=" + holds);
            Assert.Equal(Markets.Length, await CountAsync(target, "SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE outcome='MATCHED'"));
            Assert.Equal(0, await CountAsync(target, "SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE outcome<>'MATCHED'"));
        }
        finally
        {
            await DropDatabaseAsync(target);
        }
    }

    [CampaignAuthorityPostgresFact]
    public async Task Every_pilot_market_survives_replay_and_lost_responses_with_frozen_terms_and_exactly_one_settlement()
    {
        var target = await CreateDatabaseAsync("eight_market_recovery");
        try
        {
            var provider = new CommercialBridgeFakeCheckoutProvider();
            var service = new CustomQuoteCheckoutService(provider);

            async Task AssertFrozenAndSettledOnce(string market, Issued issued, string firstRequest)
            {
                var id = issued.Offer.Id;
                // Frozen offer terms: amount, currency, binding digest and terms digest exactly as issued.
                var offer = await RowsAsync(target, $"SELECT amount_minor, currency_code, binding_digest FROM commercial.custom_quote_offers WHERE id='{id}'");
                Assert.Equal((issued.Offer.AmountMinor, issued.Offer.CurrencyCode, issued.Offer.BindingDigest),
                    ((long)offer.Single()[0]!, (string)offer.Single()[1]!, (string)offer.Single()[2]!));
                // One instruction whose persisted request is byte-identical to the first one sent, and one binding.
                var instruction = await RowsAsync(target, $"SELECT request_snapshot, request_sha256, provider_amount, provider_currency FROM commercial.custom_quote_payment_instructions WHERE offer_id='{id}'");
                Assert.Equal(firstRequest, (string)instruction.Single()[0]!);
                Assert.Equal(CustomQuotePayment.Sha256(firstRequest), (string)instruction.Single()[1]!);
                Assert.Equal((issued.ProviderAmount, issued.Offer.CurrencyCode.ToLowerInvariant()),
                    (Convert.ToInt64(instruction.Single()[2]), ((string)instruction.Single()[3]!).ToLowerInvariant()));
                using (var request = JsonDocument.Parse(firstRequest))
                {
                    Assert.Equal(issued.ProviderAmount, request.RootElement.GetProperty("unit_amount").GetInt64());
                    Assert.Equal(1, request.RootElement.GetProperty("quantity").GetInt64());
                    Assert.Equal(issued.Offer.CurrencyCode.ToLowerInvariant(), request.RootElement.GetProperty("currency").GetString());
                    Assert.Equal(issued.Offer.BindingDigest, request.RootElement.GetProperty("metadata").GetProperty("alpha_binding_digest").GetString());
                }
                Assert.Equal(1, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_payment_bindings b JOIN commercial.custom_quote_payment_instructions i ON i.id=b.instruction_id WHERE i.offer_id='{id}'"));
                Assert.Equal(1, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{id}' AND e.event='PAYMENT_LINKED'"));
                // Exactly one MATCHED settlement in the offer's own amount and currency. A repeated read of an already settled
                // session is recorded at most once as a DUPLICATE observation (never a second settlement); nothing else.
                await AssertOneSettlement(issued);
                Assert.Equal(1, provider.SessionsFor(id));
                // Settled: no further checkout is started and nothing more is sent.
                var requests = provider.Requests.Count;
                Assert.Equal("PAYMENT_LINKED_OR_SETTLED", (await Start(service, target, issued)).Outcome);
                Assert.Equal(requests, provider.Requests.Count);
                Assert.DoesNotContain("MATCHED", (await service.ReconcileAsync(target, id, Key, true, default)).Recorded);
                await AssertOneSettlement(issued);
            }

            async Task AssertOneSettlement(Issued issued)
            {
                var id = issued.Offer.Id;
                var settled = await RowsAsync(target, $"SELECT amount_minor, currency_code FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{id}' AND outcome='MATCHED'");
                Assert.Equal((issued.Offer.AmountMinor, issued.Offer.CurrencyCode), ((long)settled.Single()[0]!, (string)settled.Single()[1]!));
                Assert.True(await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{id}' AND outcome='DUPLICATE'") <= 1);
                Assert.Equal(0, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{id}' AND outcome NOT IN ('MATCHED','DUPLICATE')"));
            }

            foreach (var (market, country, currency, floor, taxBp) in Markets)
            {
                // A. Replayed acceptance (same idempotency key) returns the original acceptance and terms; then a lost provider
                //    REQUEST (nothing created) is retried as the same attempt with the byte-identical request.
                var a = await IssueAsync(target, country, currency, floor, taxBp);
                var acceptKey = Guid.NewGuid().ToString("D");
                var accepted = await AcceptAsync(target, a, acceptKey);
                Assert.Equal("ACCEPTED", accepted.Outcome);
                var replayed = await AcceptAsync(target, a, acceptKey);
                Assert.Equal("REPLAYED", replayed.Outcome);
                Assert.Equal(accepted.AcceptedAt, replayed.AcceptedAt);
                Assert.Equal((accepted.TermsSha256, accepted.TermsJson), (replayed.TermsSha256, replayed.TermsJson));
                Assert.Equal(1, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_acceptances WHERE offer_id='{a.Offer.Id}'"));

                provider.NextCreate = CommercialBridgeFakeCheckoutProvider.CreateMode.LostRequest;
                var lost = await Start(service, target, a);
                Assert.Equal(("PROVIDER_OUTCOME_UNKNOWN", 1), (lost.Outcome, lost.Attempt));
                var firstA = provider.Requests[^1];
                Assert.Equal(0, provider.SessionsFor(a.Offer.Id));
                provider.NextCreate = CommercialBridgeFakeCheckoutProvider.CreateMode.Created;
                var retried = await Start(service, target, a);
                Assert.Equal(("CHECKOUT_READY", 1), (retried.Outcome, retried.Attempt));
                Assert.Equal(firstA, provider.Requests[^1]);
                // Repeated checkout calls while the session is open reuse it and send nothing.
                var sent = provider.Requests.Count;
                for (var i = 0; i < 3; i++)
                {
                    var again = await Start(service, target, a);
                    Assert.Equal(("OPEN_SESSION_REUSED", 1, retried.Url), (again.Outcome, again.Attempt, again.Url));
                }
                Assert.Equal(sent, provider.Requests.Count);
                provider.Pay(provider.SessionFor(a.Offer.Id), "pi_test_replay_" + market.ToLowerInvariant());
                // Concurrent reconciliation: the lease admits one; together they record exactly one MATCHED.
                var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => service.ReconcileAsync(target, a.Offer.Id, Key, true, default)));
                Assert.Equal(1, concurrent.Sum(r => r.Recorded.Count(x => x == "MATCHED")));
                Assert.All(concurrent, r => Assert.Contains(r.Outcome, new[] { "RECONCILED", "CHECKOUT_IN_PROGRESS" }));
                // A reconcile whose answer was lost is simply repeated: nothing more is recorded.
                Assert.DoesNotContain("MATCHED", (await service.ReconcileAsync(target, a.Offer.Id, Key, true, default)).Recorded);
                await AssertFrozenAndSettledOnce(market, a, firstA);

                // B. Lost provider RESPONSE: the provider created the session but the caller was never told. The retry re-sends
                //    the identical request and key, the provider returns the SAME session, and only one session is ever bound.
                var b = await IssueAndAcceptAsync(target, country, currency, floor, taxBp);
                provider.NextCreate = CommercialBridgeFakeCheckoutProvider.CreateMode.LostResponse;
                Assert.Equal("PROVIDER_OUTCOME_UNKNOWN", (await Start(service, target, b)).Outcome);
                var firstB = provider.Requests[^1];
                Assert.Equal(1, provider.SessionsFor(b.Offer.Id));
                Assert.Equal(0, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_payment_bindings b JOIN commercial.custom_quote_payment_instructions i ON i.id=b.instruction_id WHERE i.offer_id='{b.Offer.Id}'"));
                // Paid on the provider before the caller ever learned the session: nothing is bound, so nothing can settle yet.
                var orphan = provider.SessionFor(b.Offer.Id);
                provider.Pay(orphan, "pi_test_lost_response_" + market.ToLowerInvariant());
                Assert.Empty((await service.ReconcileAsync(target, b.Offer.Id, Key, true, default)).Recorded);
                Assert.Equal(0, await CountAsync(target, $"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{b.Offer.Id}'"));
                provider.NextCreate = CommercialBridgeFakeCheckoutProvider.CreateMode.Created;
                var recovered = await Start(service, target, b);
                Assert.Equal(("CHECKOUT_READY", 1), (recovered.Outcome, recovered.Attempt));
                Assert.Equal(firstB, provider.Requests[^1]);
                Assert.Equal(1, provider.SessionsFor(b.Offer.Id));
                Assert.Equal(orphan, provider.SessionFor(b.Offer.Id));
                Assert.Contains("MATCHED", (await service.ReconcileAsync(target, b.Offer.Id, Key, true, default)).Recorded);
                await AssertFrozenAndSettledOnce(market, b, firstB);
            }

            Assert.Equal(Markets.Length * 2, await CountAsync(target, "SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE outcome='MATCHED'"));
            Assert.Equal(Markets.Length * 2, await CountAsync(target, "SELECT count(*) FROM commercial.custom_quote_payment_instructions"));
            Assert.Equal(Markets.Length * 2, await CountAsync(target, "SELECT count(*) FROM commercial.custom_quote_payment_bindings"));
            Assert.Equal(Markets.Length * 2, await CountAsync(target, "SELECT count(DISTINCT payment_intent_id) FROM commercial.custom_quote_payment_events WHERE event='PAYMENT_LINKED'"));
            Assert.Equal(0, await CountAsync(target, "SELECT count(*) FROM commercial.custom_quote_payment_events WHERE event='HELD_FOR_RECONCILIATION'"));
        }
        finally
        {
            await DropDatabaseAsync(target);
        }
    }
}
