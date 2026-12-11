using System.Net;
using Bliss.Api.Operations;
using Bliss.Infrastructure.Migrations;
using Bliss.Tests.Api;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Issue #891 stage 4 on a throwaway database with the stage 2 schema: the advertiser lists only its own verifiable offers
// and accepts exactly one current, unexpired, untampered offer; foreign, tampered, superseded, expired, self-issued and
// second acceptances are refused; a same-person same-key retry replays.
public sealed class CustomQuoteAcceptancePostgresTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
            throw new InvalidOperationException("Custom quote acceptance tests require a loopback campaign_test or bliss_ci fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Advertiser_accepts_exactly_one_current_untampered_offer_of_its_own()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_accept_" + Guid.NewGuid().ToString("N");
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
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await using var up = new NpgsqlCommand(CustomQuotePersistence.UpSql, c);
                await up.ExecuteNonQueryAsync();
            }
            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var input = CustomQuoteDeskTests.Input();
            async Task<CustomQuoteOfferStore.StoredOffer> Issue(CustomQuoteDesk.DeskSnapshot s, int version, DateTimeOffset at, string key)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
                var preview = CustomQuoteDesk.Compose(s, input, version, at).PreviewSha256;
                var result = await CustomQuoteOfferStore.IssueAsync(c, tx, s.QuoteId, v => Task.FromResult<CustomQuoteOfferStore.IssueSource?>(
                    new(CustomQuoteDesk.Compose(s, input, v, at), s.ApprovalDecisionId!.Value, s.VersionAuthor)),
                    Key, "issuer-subject", key, preview, CustomQuoteDesk.InputSha256(s.QuoteId, input), default);
                return result.Offer ?? throw new InvalidOperationException(result.RefusalCode);
            }
            async Task<CustomQuoteAcceptance.AcceptResult> Accept(Guid offerId, Guid advertiser, string subject, string digest, string key,
                byte[]? serverKey = null)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
                return await CustomQuoteAcceptance.AcceptAsync(c, tx, offerId, advertiser, subject, digest, key, serverKey ?? Key, default);
            }
            async Task<IReadOnlyList<CustomQuoteAcceptance.CustomerOffer>> List(Guid advertiser, byte[]? serverKey = null)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                return await CustomQuoteAcceptance.ListAsync(c, advertiser, serverKey ?? Key, DateTimeOffset.UtcNow, default);
            }

            var snapshot = CustomQuoteDeskTests.Snapshot(quoteId: Guid.NewGuid());
            var advertiser = snapshot.AdvertiserId!.Value;
            var other = Guid.NewGuid();
            var v1 = await Issue(snapshot, 1, now, "i1");

            var listed = Assert.Single(await List(advertiser));
            Assert.Equal(("AWAITING_ACCEPTANCE", 1_344_000L, "PHP"), (listed.State, listed.Offer.AmountMinor, listed.Offer.CurrencyCode));
            Assert.Empty(await List(other));
            Assert.Empty(await List(advertiser, serverKey: Enumerable.Repeat((byte)7, 32).ToArray()));   // unverifiable: never shown

            Assert.Equal("NOT_FOUND", (await Accept(v1.Id, other, "customer-b", v1.BindingDigest, "a1")).Outcome);
            Assert.Equal("TERMS_CHANGED_OR_TAMPERED", (await Accept(v1.Id, advertiser, "customer-a", new string('0', 64), "a1")).Outcome);
            Assert.Equal("ISSUER_CANNOT_ACCEPT", (await Accept(v1.Id, advertiser, "issuer-subject", v1.BindingDigest, "a1")).Outcome);
            Assert.Equal("STORED_OFFER_INTEGRITY_FAILED",
                (await Accept(v1.Id, advertiser, "customer-a", v1.BindingDigest, "a1", Enumerable.Repeat((byte)7, 32).ToArray())).Outcome);

            // A newer version supersedes v1.
            var v2 = await Issue(snapshot, 2, now, "i2");
            Assert.Equal("NOT_CURRENT_VERSION", (await Accept(v1.Id, advertiser, "customer-a", v1.BindingDigest, "a1")).Outcome);
            Assert.Equal("SUPERSEDED", (await List(advertiser)).Single(x => x.Offer.Id == v1.Id).State);

            var accepted = await Accept(v2.Id, advertiser, "customer-a", v2.BindingDigest, "a2");
            Assert.Equal("ACCEPTED", accepted.Outcome);
            Assert.NotNull(accepted.AcceptedAt);
            var replay = await Accept(v2.Id, advertiser, "customer-a", v2.BindingDigest, "a2");
            Assert.Equal(("REPLAYED", accepted.AcceptedAt), (replay.Outcome, replay.AcceptedAt));
            Assert.Equal("ALREADY_ACCEPTED", (await Accept(v2.Id, advertiser, "customer-a", v2.BindingDigest, "a3")).Outcome);
            Assert.Equal("ALREADY_ACCEPTED", (await Accept(v2.Id, advertiser, "customer-c", v2.BindingDigest, "a2")).Outcome);
            Assert.Equal("ACCEPTED", (await List(advertiser)).Single(x => x.Offer.Id == v2.Id).State);

            // An expired offer of another quote cannot be accepted.
            var stale = CustomQuoteDeskTests.Snapshot(quoteId: Guid.NewGuid());
            var expired = await Issue(stale, 1, now.AddDays(-20), "i3");
            Assert.Equal("EXPIRED", (await Accept(expired.Id, advertiser, "customer-a", expired.BindingDigest, "a4")).Outcome);
            Assert.Equal("EXPIRED", (await List(advertiser)).Single(x => x.Offer.Id == expired.Id).State);

            await using var check = new NpgsqlConnection(target);
            await check.OpenAsync();
            await using var count = new NpgsqlCommand("SELECT count(*) FROM commercial.custom_quote_acceptances", check);
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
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
