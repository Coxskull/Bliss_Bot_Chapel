using System.Net;
using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Migrations;
using Bliss.Tests.Api;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Issue #891 stage 3: issuance through CustomQuoteOfferStore on a throwaway database with the stage 2 schema. The stored
// row equals the composed offer and its server-keyed digest; replays never write twice; a changed preview, missing
// information, a reused idempotency key and issuing after acceptance are refused.
public sealed class CustomQuoteOfferStorePostgresTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
            throw new InvalidOperationException("Custom quote store tests require a loopback campaign_test or bliss_ci fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Issues_exact_bound_offers_once_and_refuses_changed_or_unissuable_requests()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_store_" + Guid.NewGuid().ToString("N");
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
                Assert.False(await CustomQuoteOfferStore.SchemaPresentAsync(c, default));
                await using (var up = new NpgsqlCommand(CustomQuotePersistence.UpSql, c)) await up.ExecuteNonQueryAsync();
                Assert.True(await CustomQuoteOfferStore.SchemaPresentAsync(c, default));
            }

            var snapshot = CustomQuoteDeskTests.Snapshot(quoteId: Guid.NewGuid());
            var input = CustomQuoteDeskTests.Input();
            CustomQuoteDesk.DeskComposition Compose(int v) => CustomQuoteDesk.Compose(snapshot, input, v, Now);
            Task<CustomQuoteOfferStore.IssueResult> Issue(string key, string preview, Func<int, CustomQuoteDesk.DeskComposition>? compose = null, Guid? quote = null) =>
                CustomQuoteOfferStore.IssueAsync(target, quote ?? snapshot.QuoteId, compose ?? Compose, Key, "issuer-subject",
                    snapshot.ApprovalDecisionId!.Value, key, preview, default);

            // A preview that differs from what is recomputed at issuance is refused; nothing is written.
            Assert.Equal("PREVIEW_CHANGED", (await Issue("k1", new string('0', 64))).RefusalCode);
            Assert.Equal("0", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));

            var first = await Issue("k1", Compose(1).PreviewSha256);
            var o = Assert.IsType<CustomQuoteOfferStore.StoredOffer>(first.Offer);
            Assert.False(first.Replay);
            Assert.Equal((1, 1_344_000L, "PHP", "AQ-" + snapshot.QuoteId.ToString("N")[..12].ToUpperInvariant() + "-V1"),
                (o.VersionNumber, o.AmountMinor, o.CurrencyCode, o.OrderReference));
            var expected = QuoteBinding.Issue(Compose(1).Request!);
            Assert.Equal(QuoteBinding.Digest(expected, Key), o.BindingDigest);
            Assert.Equal("1344000|PHP|PH|1200|2000|1000000|200000|144000", await Scalar(
                $"SELECT amount_minor||'|'||currency_code||'|'||market_country||'|'||tax_basis_points||'|'||margin_basis_points||'|'||subtotal_minor||'|'||margin_minor||'|'||tax_minor FROM commercial.custom_quote_offers WHERE id='{o.Id}'"));
            Assert.Equal(snapshot.ApprovalDecisionId.ToString(), await Scalar($"SELECT approval_decision_id FROM commercial.custom_quote_offers WHERE id='{o.Id}'"));

            // Replay of the same issuer and key returns the stored offer without writing again.
            var replay = await Issue("k1", Compose(1).PreviewSha256);
            Assert.True(replay.Replay);
            Assert.Equal(o.Id, replay.Offer!.Id);
            Assert.Equal("1", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));
            Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await Issue("k1", Compose(1).PreviewSha256, quote: Guid.NewGuid())).RefusalCode);

            // Missing information never issues.
            var unverified = CustomQuoteDeskTests.Snapshot(quoteId: snapshot.QuoteId, profileVerification: "ESTIMATED");
            Assert.Equal("INFORMATION_REQUIRED", (await Issue("k2", Compose(2).PreviewSha256, v => CustomQuoteDesk.Compose(unverified, input, v, Now))).RefusalCode);

            // The next version is issued sequentially from a preview of that version.
            var second = await Issue("k3", Compose(2).PreviewSha256);
            Assert.Equal(2, second.Offer!.VersionNumber);

            // Once a version is accepted, the database refuses further versions.
            await Scalar($"""
                INSERT INTO commercial.custom_quote_acceptances(offer_id,advertiser_id,accepted_by_subject,presented_digest,idempotency_key)
                VALUES('{second.Offer.Id}','{snapshot.AdvertiserId}','advertiser-test','{second.Offer.BindingDigest}','a1')
                """);
            Assert.Equal("QUOTE_ALREADY_ACCEPTED", (await Issue("k4", Compose(3).PreviewSha256)).RefusalCode);
            Assert.Equal("2", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));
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
