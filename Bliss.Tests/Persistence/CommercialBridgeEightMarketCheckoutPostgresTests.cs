using System.Net;
using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Migrations;
using Bliss.Tests.Api;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-COMMERCIAL-BRIDGE-20261218-01, service level. For each of the eight pilot markets, the full custom-quote money
// path runs through the real stage 3-5 services on a THROWAWAY PostgreSQL database with a FAKE checkout provider:
//   CustomQuoteDesk.Compose -> CustomQuoteOfferStore.IssueAsync -> CustomQuoteAcceptance.AcceptAsync
//   -> CustomQuoteCheckoutService.StartAsync (instruction persisted, then provider request, then binding)
//   -> fake provider settlement -> CustomQuoteCheckoutService.ReconcileAsync -> exactly one MATCHED receipt outcome.
// A paid session in the wrong currency or for the wrong amount never settles, in any market. Settlement also requires the
// provider's independent readback (session subtotal, PaymentIntent amount received and currency) to equal the session
// total; a received amount off by one, a wrong or missing received currency, or a missing subtotal is held for staff.
// Every market, amount, tax rate and key below is FICTIONAL. No network, no real provider, no live payment: the fake's
// "live mode" flag is only the field the matcher requires before it records MATCHED. Nothing here enables a route;
// stage 4 and stage 5 stay default-off in configuration.
public sealed class CommercialBridgeEightMarketCheckoutPostgresTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    // Market key, country, currency, fictional creator floor (major units), fictional VAT basis points.
    // Same markets as CommercialBridgeEightMarketTests (domain level).
    private static readonly (string Market, string Country, string Currency, decimal Floor, int TaxBp)[] Markets =
    [
        ("MADRID", "ES", "EUR", 420.00m, 2_100),
        ("LISBON", "PT", "EUR", 385.00m, 2_300),
        ("VILNIUS", "LT", "EUR", 330.00m, 2_100),
        ("BUCHAREST", "RO", "RON", 1_800.00m, 1_900),
        ("MEDELLIN", "CO", "COP", 520_000.00m, 1_900),
        ("SANTO_DOMINGO", "DO", "DOP", 24_000.00m, 1_800),
        ("MANILA", "PH", "PHP", 4_200.00m, 1_200),
        ("KUALA_LUMPUR", "MY", "MYR", 1_200.00m, 800),
    ];

    private sealed class FakeProvider : ICustomQuoteCheckoutProvider
    {
        public string Provider => CustomQuotePayment.Stripe;
        public bool Configured => true;
        public List<string> Requests { get; } = [];
        public Dictionary<string, CheckoutSessionState> Sessions { get; } = [];
        public Dictionary<string, string> SnapshotBySession { get; } = [];

        public Task<CheckoutCreation> CreateSessionAsync(string requestSnapshot, CancellationToken ct)
        {
            Requests.Add(requestSnapshot);
            using var json = JsonDocument.Parse(requestSnapshot);
            var session = "cs_test_" + json.RootElement.GetProperty("idempotency_key").GetString()!.Replace("-", "_");
            SnapshotBySession[session] = requestSnapshot;
            Sessions.TryAdd(session, new(true, "open", "unpaid", null, 0, null, true, null,
                new Dictionary<string, string>(), new Dictionary<string, string>(), null, null, "https://checkout.example/" + session));
            return Task.FromResult(new CheckoutCreation(CheckoutCreationStatus.Created, session, "https://checkout.example/" + session, null));
        }

        public Task<CheckoutSessionState> ReadSessionAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(Sessions.TryGetValue(sessionId, out var s) ? s
                : new CheckoutSessionState(false, null, null, null, 0, null, false, null, new Dictionary<string, string>(),
                    new Dictionary<string, string>(), null, null, null));

        // The fake provider's record of a completed payment, exactly as requested unless overridden. By default the session
        // subtotal, the PaymentIntent's independently received amount and currency, and the single line item (quantity 1 at
        // the charged amount) all agree with the session total.
        public void Pay(string session, string intent, long? amount = null, string? currency = null,
            Func<CheckoutSessionState, CheckoutSessionState>? readback = null)
        {
            using var json = JsonDocument.Parse(SnapshotBySession[session]);
            var root = json.RootElement;
            var metadata = root.GetProperty("metadata").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!);
            var paid = amount ?? root.GetProperty("unit_amount").GetInt64();
            var cur = currency ?? root.GetProperty("currency").GetString();
            CheckoutSessionState state = new(true, "complete", "paid", intent, paid, cur, true, root.GetProperty("client_reference_id").GetString(),
                metadata, metadata, "succeeded", DateTimeOffset.UtcNow, null, null, paid, paid, cur, new CheckoutLineItem[] { new(1, paid, paid, paid, cur) });
            Sessions[session] = readback is null ? state : readback(state);
        }
    }

    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci" or "task3b_disposable_ci"))
            throw new InvalidOperationException("Eight-market checkout tests require a loopback campaign_test or bliss_ci fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Every_pilot_market_settles_exactly_once_through_the_service_and_never_on_a_wrong_amount_or_currency()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "eight_market_checkout_" + Guid.NewGuid().ToString("N");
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
            async Task<(long Amount, string Currency)> Settlement(Guid offerId)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(
                    $"SELECT amount_minor, currency_code FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{offerId}' AND outcome='MATCHED'", c);
                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                return (reader.GetInt64(0), reader.GetString(1));
            }
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                foreach (var sql in new[] { CustomQuotePersistence.UpSql, CustomQuotePayments.UpSql })
                {
                    await using var up = new NpgsqlCommand(sql, c);
                    await up.ExecuteNonQueryAsync();
                }
            }

            async Task<CustomQuoteOfferStore.StoredOffer> IssueAndAccept(string country, string currency, decimal floor, int taxBp)
            {
                var snapshot = CustomQuoteDeskTests.Snapshot(quoteId: Guid.NewGuid(), marketCountry: country, marketCurrency: currency,
                    versionCurrency: currency, amount: floor) with { OpportunityCountry = country };
                var input = new CustomQuoteDesk.DeskInput(2000, country, taxBp, $"FICTIONAL {country} VAT reference (test only)", true, 14);
                var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
                var composition = CustomQuoteDesk.Compose(snapshot, input, 1, at);
                Assert.True(composition.Missing.Count == 0, country + ": " + string.Join(",", composition.Missing));
                Assert.Equal(QuoteComputationStatus.Ready, composition.Computation!.Status);
                CustomQuoteOfferStore.StoredOffer offer;
                await using (var c = new NpgsqlConnection(target))
                {
                    await c.OpenAsync();
                    await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
                    var issued = await CustomQuoteOfferStore.IssueAsync(c, tx, snapshot.QuoteId, v => Task.FromResult<CustomQuoteOfferStore.IssueSource?>(
                        new(CustomQuoteDesk.Compose(snapshot, input, v, at), snapshot.ApprovalDecisionId!.Value, snapshot.VersionAuthor)),
                        Key, "issuer-subject", Guid.NewGuid().ToString("D"), composition.PreviewSha256,
                        CustomQuoteDesk.InputSha256(snapshot.QuoteId, input), default);
                    offer = issued.Offer ?? throw new InvalidOperationException(country + ": " + issued.RefusalCode);
                }
                Assert.Equal(currency, offer.CurrencyCode);
                Assert.Equal(composition.Computation.TotalMinor, offer.AmountMinor);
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
            Task<CustomQuoteCheckout.CheckoutResult> Start(CustomQuoteOfferStore.StoredOffer o) =>
                service.StartAsync(target, o.Id, o.AdvertiserId, "customer-a", Key, _ => Task.FromResult(true),
                    CustomQuotePayment.DefaultReturnBaseUrl, default);
            string SessionFor(CustomQuoteOfferStore.StoredOffer o) =>
                provider.SnapshotBySession.Where(x => x.Value.Contains(o.Id.ToString("D"))).Select(x => x.Key).Single();

            var settledCurrencies = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (market, country, currency, floor, taxBp) in Markets)
            {
                Assert.True(StripeCurrencyRules.ConfiguredCurrencies.Contains(currency), market + " currency not configured");

                // 1. Exact payment: one instruction, one provider request in the market's own currency, one MATCHED.
                var offer = await IssueAndAccept(country, currency, floor, taxBp);
                Assert.True(StripeCurrencyRules.TryProviderAmount(offer.AmountMinor, currency, out var providerAmount, out var reason),
                    market + ": " + reason);
                var ready = await Start(offer);
                Assert.Equal(("CHECKOUT_READY", 1), (ready.Outcome, ready.Attempt));
                using (var request = JsonDocument.Parse(provider.SnapshotBySession[SessionFor(offer)]))
                {
                    Assert.Equal(currency.ToLowerInvariant(), request.RootElement.GetProperty("currency").GetString());
                    Assert.Equal(providerAmount, request.RootElement.GetProperty("unit_amount").GetInt64());
                    Assert.Equal(offer.Id.ToString("D"), request.RootElement.GetProperty("client_reference_id").GetString());
                }
                Assert.Equal("OPEN_SESSION_REUSED", (await Start(offer)).Outcome);
                provider.Pay(SessionFor(offer), "pi_test_" + market.ToLowerInvariant());
                Assert.Contains("MATCHED", (await service.ReconcileAsync(target, offer.Id, Key, true, default)).Recorded);
                Assert.DoesNotContain("MATCHED", (await service.ReconcileAsync(target, offer.Id, Key, true, default)).Recorded);   // idempotent
                Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{offer.Id}' AND outcome='MATCHED'"));
                Assert.Equal((offer.AmountMinor, currency), await Settlement(offer.Id));
                Assert.Equal("PAYMENT_LINKED_OR_SETTLED", (await Start(offer)).Outcome);
                settledCurrencies.Add(currency);

                // 2. A paid session in a different currency never settles.
                var wrongCurrency = await IssueAndAccept(country, currency, floor, taxBp);
                Assert.Equal("CHECKOUT_READY", (await Start(wrongCurrency)).Outcome);
                provider.Pay(SessionFor(wrongCurrency), "pi_test_cur_" + market.ToLowerInvariant(), currency: currency == "USD" ? "eur" : "usd");
                Assert.DoesNotContain("MATCHED", (await service.ReconcileAsync(target, wrongCurrency.Id, Key, true, default)).Recorded);
                Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{wrongCurrency.Id}' AND outcome='MATCHED'"));

                // 3. A paid session for one minor unit less never settles.
                var short1 = await IssueAndAccept(country, currency, floor, taxBp);
                Assert.Equal("CHECKOUT_READY", (await Start(short1)).Outcome);
                provider.Pay(SessionFor(short1), "pi_test_amt_" + market.ToLowerInvariant(), amount: providerAmount - 1);
                Assert.DoesNotContain("MATCHED", (await service.ReconcileAsync(target, short1.Id, Key, true, default)).Recorded);
                Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{short1.Id}' AND outcome='MATCHED'"));

                // 4. Session total exact but the independent readback disagrees or is missing: held before any link or match,
                //    and no further attempt or session is started for that offer.
                var holds = new (string Name, Func<CheckoutSessionState, CheckoutSessionState> Readback)[]
                {
                    ("received_plus_one", x => x with { PaymentIntentAmountReceived = x.AmountTotal + 1 }),
                    ("received_minus_one", x => x with { PaymentIntentAmountReceived = x.AmountTotal - 1 }),
                    ("received_missing", x => x with { PaymentIntentAmountReceived = null }),
                    ("received_zero", x => x with { PaymentIntentAmountReceived = 0 }),
                    ("received_currency_wrong", x => x with { PaymentIntentCurrency = currency == "USD" ? "eur" : "usd" }),
                    ("received_currency_missing", x => x with { PaymentIntentCurrency = null }),
                    ("subtotal_mismatch", x => x with { AmountSubtotal = x.AmountTotal - 1 }),
                    ("subtotal_missing", x => x with { AmountSubtotal = null }),
                };
                foreach (var (name, readback) in holds)
                {
                    var held = await IssueAndAccept(country, currency, floor, taxBp);
                    Assert.Equal("CHECKOUT_READY", (await Start(held)).Outcome);
                    var heldSession = SessionFor(held);
                    provider.Pay(heldSession, $"pi_test_{name}_{market.ToLowerInvariant()}", readback: readback);
                    Assert.Equal(["HELD_FOR_RECONCILIATION"], (await service.ReconcileAsync(target, held.Id, Key, true, default)).Recorded);
                    Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{held.Id}'"));
                    Assert.Equal(0, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{held.Id}' AND e.event='PAYMENT_LINKED'"));
                    var sessions = provider.Sessions.Count;
                    Assert.Equal("HELD_FOR_RECONCILIATION", (await Start(held)).Outcome);
                    Assert.Equal(sessions, provider.Sessions.Count);
                }
            }

            Assert.Equal(new[] { "COP", "DOP", "EUR", "MYR", "PHP", "RON" }, settledCurrencies.Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(Markets.Length, await Count("SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE outcome='MATCHED'"));
            Assert.Equal(Markets.Length * 11, provider.Requests.Count);   // one request per offer: reuse and holds never re-send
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
