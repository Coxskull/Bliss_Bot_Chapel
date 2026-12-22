using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Migrations;
using Bliss.Tests.Api;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-COMMERCIAL-BRIDGE-20261218-01: shared, test-only pieces for the eight-market checkout recovery and HTTP tests.
// Every market, amount, tax rate, key and identity is FICTIONAL. Nothing here makes a network request: the provider is a
// fake, and its "live mode" flag is only the field the matcher requires before it records MATCHED.
internal static class CommercialBridgeCheckoutFixture
{
    public static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    // Market key, country, currency, fictional creator floor (major units), fictional VAT basis points.
    // Same markets as CommercialBridgeEightMarketTests and CommercialBridgeEightMarketCheckoutPostgresTests.
    public static readonly (string Market, string Country, string Currency, decimal Floor, int TaxBp)[] Markets =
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

    public static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci" or "task3b_disposable_ci"))
            throw new InvalidOperationException("Commercial bridge checkout tests require a loopback campaign_test or bliss_ci fixture.");
    }

    // A throwaway database on the loopback fixture with only the stage 2 and stage 5 schema (and optionally stage 7) applied.
    public static async Task<string> CreateDatabaseAsync(string prefix, bool production = false)
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = prefix + "_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(connection))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        builder.Database = database;
        await using (var c = new NpgsqlConnection(builder.ConnectionString))
        {
            await c.OpenAsync();
            foreach (var sql in production
                ? new[] { CustomQuotePersistence.UpSql, CustomQuotePayments.UpSql, CustomQuoteProduction.UpSql }
                : new[] { CustomQuotePersistence.UpSql, CustomQuotePayments.UpSql })
            {
                await using var up = new NpgsqlCommand(sql, c);
                await up.ExecuteNonQueryAsync();
            }
        }
        return builder.ConnectionString;
    }

    public static async Task DropDatabaseAsync(string target)
    {
        NpgsqlConnection.ClearAllPools();
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var database = new NpgsqlConnectionStringBuilder(target).Database;
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    public static async Task<long> CountAsync(string target, string sql)
    {
        await using var c = new NpgsqlConnection(target);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    public static async Task<IReadOnlyList<object?[]>> RowsAsync(string target, string sql)
    {
        var rows = new List<object?[]>();
        await using var c = new NpgsqlConnection(target);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var row = new object?[r.FieldCount];
            for (var i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    public sealed record Issued(CustomQuoteOfferStore.StoredOffer Offer, string TermsSha256, long ProviderAmount);

    // Stage 3: compose and issue one offer for the market through the real offer store (the same call the staff desk makes).
    public static async Task<Issued> IssueAsync(string target, string country, string currency, decimal floor, int taxBp, Guid? advertiser = null)
    {
        var snapshot = CustomQuoteDeskTests.Snapshot(quoteId: Guid.NewGuid(), advertiser: advertiser, marketCountry: country, marketCurrency: currency,
            versionCurrency: currency, amount: floor) with { OpportunityCountry = country };
        var input = new CustomQuoteDesk.DeskInput(2000, country, taxBp, $"FICTIONAL {country} VAT reference (test only)", true, 14);
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
        var composition = CustomQuoteDesk.Compose(snapshot, input, 1, at);
        Assert.True(composition.Missing.Count == 0, country + ": " + string.Join(",", composition.Missing));
        Assert.Equal(QuoteComputationStatus.Ready, composition.Computation!.Status);
        await using var c = new NpgsqlConnection(target);
        await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        var issued = await CustomQuoteOfferStore.IssueAsync(c, tx, snapshot.QuoteId, v => Task.FromResult<CustomQuoteOfferStore.IssueSource?>(
            new(CustomQuoteDesk.Compose(snapshot, input, v, at), snapshot.ApprovalDecisionId!.Value, snapshot.VersionAuthor)),
            Key, "issuer-subject", Guid.NewGuid().ToString("D"), composition.PreviewSha256,
            CustomQuoteDesk.InputSha256(snapshot.QuoteId, input), default);
        var offer = issued.Offer ?? throw new InvalidOperationException(country + ": " + issued.RefusalCode);
        Assert.Equal(currency, offer.CurrencyCode);
        Assert.Equal(composition.Computation.TotalMinor, offer.AmountMinor);
        Assert.True(StripeCurrencyRules.TryProviderAmount(offer.AmountMinor, currency, out var providerAmount, out var reason), country + ": " + reason);
        return new(offer, composition.TermsSha256, providerAmount);
    }

    // Stage 4: the customer's acceptance of the exact stored terms.
    public static async Task<CustomQuoteAcceptance.AcceptResult> AcceptAsync(string target, Issued issued, string idempotencyKey,
        string subject = "customer-a")
    {
        await using var c = new NpgsqlConnection(target);
        await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        return await CustomQuoteAcceptance.AcceptAsync(c, tx, issued.Offer.Id, issued.Offer.AdvertiserId, subject, issued.Offer.BindingDigest,
            issued.TermsSha256, idempotencyKey, Key, default);
    }

    public static async Task<Issued> IssueAndAcceptAsync(string target, string country, string currency, decimal floor, int taxBp)
    {
        var issued = await IssueAsync(target, country, currency, floor, taxBp);
        Assert.Equal("ACCEPTED", (await AcceptAsync(target, issued, Guid.NewGuid().ToString("D"))).Outcome);
        return issued;
    }
}

// A fake checkout provider with the two properties of the real one that recovery depends on: the same idempotency key
// returns the same session, and a session's state is only what the provider records. CreateMode simulates a confirmed
// refusal, a lost request (nothing created) and a lost RESPONSE (session created, caller never told).
internal sealed class CommercialBridgeFakeCheckoutProvider : ICustomQuoteCheckoutProvider
{
    public enum CreateMode { Created, Rejected, LostRequest, LostResponse }

    private readonly object gate = new();
    public string Provider => CustomQuotePayment.Stripe;
    public bool Configured { get; set; } = true;
    // Test-only Stripe-shaped URL for the shipped adapter; no navigation or provider request.
    public bool AdapterCompatibleUrl { get; set; }
    public CreateMode NextCreate { get; set; } = CreateMode.Created;
    public List<string> Requests { get; } = [];
    public ConcurrentDictionary<string, CheckoutSessionState> Sessions { get; } = new();
    public ConcurrentDictionary<string, string> SnapshotBySession { get; } = new();

    public static CheckoutSessionState NotFound => new(false, null, null, null, 0, null, false, null, new Dictionary<string, string>(),
        new Dictionary<string, string>(), null, null, null);

    public Task<CheckoutCreation> CreateSessionAsync(string requestSnapshot, CancellationToken ct)
    {
        lock (gate)
        {
            Requests.Add(requestSnapshot);
            if (NextCreate == CreateMode.Rejected) return Task.FromResult(new CheckoutCreation(CheckoutCreationStatus.Rejected, null, null, "fake"));
            if (NextCreate == CreateMode.LostRequest) return Task.FromResult(new CheckoutCreation(CheckoutCreationStatus.Unknown, null, null, "fake"));
            using var json = JsonDocument.Parse(requestSnapshot);
            var session = "cs_test_" + json.RootElement.GetProperty("idempotency_key").GetString()!.Replace("-", "_");
            var url = (AdapterCompatibleUrl ? "https://checkout.stripe.com/c/pay/" : "https://checkout.example/") + session;
            SnapshotBySession.TryAdd(session, requestSnapshot);
            Sessions.TryAdd(session, new(true, "open", "unpaid", null, 0, null, true, null, new Dictionary<string, string>(),
                new Dictionary<string, string>(), null, null, url));
            return Task.FromResult(NextCreate == CreateMode.LostResponse
                ? new CheckoutCreation(CheckoutCreationStatus.Unknown, null, null, "fake-lost-response")
                : new CheckoutCreation(CheckoutCreationStatus.Created, session, url, null));
        }
    }

    public Task<CheckoutSessionState> ReadSessionAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult(Sessions.TryGetValue(sessionId, out var s) ? s : NotFound);

    public string SessionFor(Guid offerId) =>
        SnapshotBySession.Where(x => x.Value.Contains(offerId.ToString("D"))).Select(x => x.Key).Single();

    public int SessionsFor(Guid offerId) => SnapshotBySession.Count(x => x.Value.Contains(offerId.ToString("D")));

    // The provider's record of a completed payment, exactly as requested unless overridden: session subtotal, PaymentIntent
    // received amount and currency, and one line item (quantity 1 at the charged amount) all agree with the session total.
    public void Pay(string session, string intent, long? amount = null, string? currency = null, bool liveMode = true, string? reversal = null,
        Func<CheckoutSessionState, CheckoutSessionState>? readback = null)
    {
        using var json = JsonDocument.Parse(SnapshotBySession[session]);
        var root = json.RootElement;
        var metadata = root.GetProperty("metadata").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!);
        var paid = amount ?? root.GetProperty("unit_amount").GetInt64();
        var cur = currency ?? root.GetProperty("currency").GetString();
        CheckoutSessionState state = new(true, "complete", "paid", intent, paid, cur, liveMode, root.GetProperty("client_reference_id").GetString(),
            metadata, metadata, "succeeded", DateTimeOffset.UtcNow, null, reversal, paid, paid, cur, new CheckoutLineItem[] { new(1, paid, paid, paid, cur) });
        Sessions[session] = readback is null ? state : readback(state);
    }

    // Completed by the customer but not paid (for example a delayed payment method).
    public void CompleteUnpaid(string session) => Sessions[session] = Sessions[session] with { Status = "complete", PaymentStatus = "unpaid", Url = null };
}
