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
            // Each issuance runs in its own READ COMMITTED transaction, as the controller does; the loader stands in for
            // the controller's source-row lock and re-read of the approved source at write time.
            async Task<CustomQuoteOfferStore.IssueResult> Issue(string key, string preview,
                Func<int, CustomQuoteDesk.DeskSnapshot>? source = null, Guid? quote = null, string issuer = "issuer-subject",
                CustomQuoteDesk.DeskInput? typed = null, CommissionPolicy? policy = null)
            {
                var used = typed ?? input;
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
                return await CustomQuoteOfferStore.IssueAsync(c, tx, quote ?? snapshot.QuoteId, v =>
                {
                    var s = (source ?? (_ => snapshot))(v);
                    return Task.FromResult<CustomQuoteOfferStore.IssueSource?>(new CustomQuoteOfferStore.IssueSource(
                        CustomQuoteDesk.Compose(s, used, v, Now, policy), s.ApprovalDecisionId ?? Guid.Empty, s.VersionAuthor));
                }, Key, issuer, key, preview, CustomQuoteDesk.InputSha256(quote ?? snapshot.QuoteId, used), default);
            }

            // A preview that differs from what is recomputed at issuance is refused; nothing is written.
            Assert.Equal("PREVIEW_CHANGED", (await Issue("k1", new string('0', 64))).RefusalCode);
            // The plan author may not issue.
            Assert.Equal("ISSUER_MUST_DIFFER_FROM_PLAN_AUTHOR", (await Issue("k1", Compose(1).PreviewSha256, issuer: "author-subject")).RefusalCode);
            // Intervening change of the server-owned source between preview and write: re-read at write time refuses.
            Assert.Equal("INFORMATION_REQUIRED", (await Issue("k1", Compose(1).PreviewSha256,
                _ => CustomQuoteDeskTests.Snapshot(quoteId: snapshot.QuoteId, sameVersionApproval: false))).RefusalCode);
            Assert.Equal("PREVIEW_CHANGED", (await Issue("k1", Compose(1).PreviewSha256,
                _ => CustomQuoteDeskTests.Snapshot(quoteId: snapshot.QuoteId, amount: 10500.00m))).RefusalCode);
            Assert.Equal("0", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));

            // Two identical retries at once: the quote lock serializes them; one writes, the other replays.
            var racing = await Task.WhenAll(Issue("k1", Compose(1).PreviewSha256), Issue("k1", Compose(1).PreviewSha256));
            Assert.Single(racing, r => r.Offer is not null && !r.Replay);
            Assert.Single(racing, r => r.Offer is not null && r.Replay);
            var o = racing.Single(r => !r.Replay).Offer!;
            Assert.Equal("1", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));
            Assert.Equal((1, 1_344_000L, "PHP", "AQ-" + snapshot.QuoteId.ToString("N")[..12].ToUpperInvariant() + "-V1"),
                (o.VersionNumber, o.AmountMinor, o.CurrencyCode, o.OrderReference));
            Assert.Equal(QuoteBinding.Digest(QuoteBinding.Issue(Compose(1).Request!, Compose(1).TermsSha256), Key), o.BindingDigest);
            Assert.Equal("1344000|PHP|PH|1200|2000|1000000|200000|144000", await Scalar(
                $"SELECT amount_minor||'|'||currency_code||'|'||market_country||'|'||tax_basis_points||'|'||margin_basis_points||'|'||subtotal_minor||'|'||margin_minor||'|'||tax_minor FROM commercial.custom_quote_offers WHERE id='{o.Id}'"));
            Assert.Equal(snapshot.ApprovalDecisionId.ToString(), await Scalar($"SELECT approval_decision_id FROM commercial.custom_quote_offers WHERE id='{o.Id}'"));

            // A replay is bound to the stored reviewed preview: same key with changed terms, or on another quote, is refused.
            var replay = await Issue("k1", Compose(1).PreviewSha256);
            Assert.True(replay.Replay);
            Assert.Equal(o.Id, replay.Offer!.Id);
            Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await Issue("k1", Compose(2).PreviewSha256)).RefusalCode);
            Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await Issue("k1", Compose(1).PreviewSha256, quote: Guid.NewGuid())).RefusalCode);
            // Changed inputs presented with the OLD reviewed preview digest never replay the old offer.
            Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await Issue("k1", Compose(1).PreviewSha256, typed: CustomQuoteDeskTests.Input(margin: 2500))).RefusalCode);
            Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await Issue("k1", Compose(1).PreviewSha256, typed: CustomQuoteDeskTests.Input(days: 7))).RefusalCode);
            Assert.Equal("1", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));

            // Policy transition: the exact previously stored legacy request is recoverable in a separate
            // connection under today's commission policy. It must not compose a new legacy offer or
            // reinterpret its old margin as a commission. A fresh key with missing commission is refused.
            var ownerPolicy = new CommissionPolicy(2000, 2500);
            var frozenLegacy = await Issue("k1", Compose(1).PreviewSha256, policy: ownerPolicy);
            Assert.True(frozenLegacy.Replay);
            Assert.Equal(o, frozenLegacy.Offer);
            Assert.Equal("INFORMATION_REQUIRED", (await Issue("legacy-new", Compose(2).PreviewSha256,
                policy: ownerPolicy)).RefusalCode);
            Assert.Equal("1", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));

            // Commission mode: one offer under the actual 20–25% fixture policy. Each call opens a new
            // connection/transaction, modeling a new HTTP request or lost-response retry at the store boundary.
            var commissionSnapshot = CustomQuoteDeskTests.Snapshot(quoteId: Guid.NewGuid());
            var commissionInput = CustomQuoteDeskTests.Input(margin: 0) with { CommissionBasisPoints = 2250 };
            var commissionPreview = CustomQuoteDesk.Compose(commissionSnapshot, commissionInput, 1, Now, ownerPolicy);
            Assert.Empty(commissionPreview.Missing);
            Assert.NotNull(commissionPreview.Request);
            var commissionSplit = Assert.Single(commissionPreview.CommissionSplits!);
            Assert.True(commissionSplit.CreatorMinor >= 1_000_000L);
            Assert.Equal(commissionSplit.PlacementMinor, commissionSplit.CreatorMinor + commissionSplit.AlphaMinor);
            Task<CustomQuoteOfferStore.IssueResult> CommissionIssue(string key, string preview,
                CustomQuoteDesk.DeskInput typed, string issuer = "issuer-subject") =>
                Issue(key, preview, _ => commissionSnapshot, commissionSnapshot.QuoteId, issuer, typed, ownerPolicy);
            var firstCommission = await CommissionIssue("commission-k1", commissionPreview.PreviewSha256, commissionInput);
            Assert.False(firstCommission.Replay);
            Assert.NotNull(firstCommission.Offer);
            var commissionOffer = firstCommission.Offer!;
            Assert.Equal(commissionPreview.Computation!.TotalMinor, commissionOffer.AmountMinor);
            Assert.Equal(QuoteBinding.Digest(QuoteBinding.Issue(commissionPreview.Request!, commissionPreview.TermsSha256), Key),
                commissionOffer.BindingDigest);
            var recovered = await CommissionIssue("commission-k1", commissionPreview.PreviewSha256, commissionInput);
            Assert.True(recovered.Replay);
            Assert.Equal(commissionOffer, recovered.Offer);
            foreach (var changed in new[] {
                commissionInput with { CommissionBasisPoints = 2500 },
                commissionInput with { CommissionBasisPoints = null },
                commissionInput with { MarginBasisPoints = 1 },
                commissionInput with { ValidDays = 7 }
            })
                Assert.Equal("IDEMPOTENCY_KEY_REUSED",
                    (await CommissionIssue("commission-k1", commissionPreview.PreviewSha256, changed)).RefusalCode);
            // A distinct key or different authenticated issuer cannot replay this frozen request.
            // Its version-1 preview is stale after the committed offer, so no replacement is issued.
            Assert.Equal("PREVIEW_CHANGED", (await CommissionIssue("commission-k2", commissionPreview.PreviewSha256, commissionInput)).RefusalCode);
            Assert.Equal("PREVIEW_CHANGED", (await CommissionIssue("commission-k1", commissionPreview.PreviewSha256,
                commissionInput, issuer: "another-issuer")).RefusalCode);
            Assert.Equal("1", await Scalar($"SELECT count(*) FROM commercial.custom_quote_offers WHERE quote_id='{commissionSnapshot.QuoteId}'"));

            // Missing information never issues.
            Assert.Equal("INFORMATION_REQUIRED", (await Issue("k2", Compose(2).PreviewSha256,
                _ => CustomQuoteDeskTests.Snapshot(quoteId: snapshot.QuoteId, profileVerification: "ESTIMATED"))).RefusalCode);

            // The next version is issued sequentially from a preview of that version.
            var second = await Issue("k3", Compose(2).PreviewSha256);
            Assert.Equal(2, second.Offer!.VersionNumber);

            // Once a version is accepted, the database refuses further versions.
            await Scalar($"""
                INSERT INTO commercial.custom_quote_acceptances(offer_id,advertiser_id,accepted_by_subject,presented_digest,idempotency_key)
                VALUES('{second.Offer.Id}','{snapshot.AdvertiserId}','advertiser-test','{second.Offer.BindingDigest}','a1')
                """);
            Assert.Equal("QUOTE_ALREADY_ACCEPTED", (await Issue("k4", Compose(3).PreviewSha256)).RefusalCode);
            Assert.Equal("2", await Scalar($"SELECT count(*) FROM commercial.custom_quote_offers WHERE quote_id='{snapshot.QuoteId}'"));

            // The source-row lock: while an issuance holds FOR SHARE on the placement quote row, a QuoteService-style
            // change to that row (every revision, approval decision and outcome updates it) waits for the issuance.
            await Scalar("CREATE TABLE public.\"Quotes\"(\"Id\" uuid PRIMARY KEY, \"UpdatedAt\" timestamptz NOT NULL)");
            await Scalar($"INSERT INTO public.\"Quotes\" VALUES('{snapshot.QuoteId}', now())");
            await using (var holder = new NpgsqlConnection(target))
            {
                await holder.OpenAsync();
                await using var tx = await holder.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
                Assert.True(await CustomQuoteOfferStore.LockSourceQuoteAsync(holder, tx, snapshot.QuoteId, default));
                Assert.False(await CustomQuoteOfferStore.LockSourceQuoteAsync(holder, tx, Guid.NewGuid(), default));
                var change = Scalar($"UPDATE public.\"Quotes\" SET \"UpdatedAt\"=now() WHERE \"Id\"='{snapshot.QuoteId}'");
                await Task.Delay(750);
                Assert.False(change.IsCompleted, "a source quote change must wait for the open issuance");
                await tx.CommitAsync();
                await change;
            }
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
