using System.Data;
using System.Net;
using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Bliss.Tests.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using T = Bliss.Tests.Api.OpportunityAuthorityVerificationPreviewTests;
using V = Bliss.Api.Operations.OpportunityAuthorityVerification;

namespace Bliss.Tests.Persistence;

// AGM-015 T02: the non-authorizing opportunity verification preview on a throwaway PostgreSQL database (the main CI service
// and the dedicated PostgreSQL 18 job) with the full model and the guarded budget statement store. Covers the coherent
// snapshot path, draft lineage, repeat and revoke-after-preview, and proves nothing is written. Fictional identities only.
public sealed class OpportunityAuthorityVerificationPostgresTests
{
    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci" or "task3b_disposable_ci"))
            throw new InvalidOperationException("Authority preview tests require a loopback disposable PostgreSQL fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Coherent_preview_never_claims_eligibility_detects_draft_lineage_rechecks_revocation_and_writes_nothing()
    {
        var admin = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(admin);
        RequireDisposableFixture(builder);
        var database = "authority_preview_" + Guid.NewGuid().ToString("N");
        await using (var c = new NpgsqlConnection(admin))
        {
            await c.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", c);
            await create.ExecuteNonQueryAsync();
        }
        builder.Database = database;
        var target = builder.ConnectionString;
        try
        {
            BlissDbContext Db() => new(new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(target).Options);
            await using (var db = Db()) await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            T.Fixture f;
            Guid lineage;
            await using (var db = Db())
            {
                f = await T.Seed(db);
                // An ACTIVE opportunity under an ordinary program that a customer used as its own budget scope: the program
                // marker cannot catch it, the statement lineage must.
                var program = new AdvertiserProgram { Id = Guid.NewGuid(), AdvertiserId = f.Advertiser, Name = "Lineage program", Status = "ACTIVE" };
                lineage = Guid.NewGuid();
                db.AdvertiserPrograms.Add(program);
                db.AdvertiserOpportunities.Add(new AdvertiserOpportunity { Id = lineage, AdvertiserProgramId = program.Id, Name = "Lineage scope",
                    MarketCountryCode = "PH", Status = "ACTIVE", AuthorityStatus = "UNVERIFIED" });
                await db.SaveChangesAsync();
            }
            async Task<V.Preview> Coherent(Guid opportunity, string reviewer = T.Staff)
            {
                await using var db = Db();
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
                var p = await V.EvaluateAsync(db, f.Advertiser, opportunity, reviewer, "SIGNED_INSERTION_ORDER", T.GoodDigest, default);
                await tx.RollbackAsync();
                return p!;
            }

            // Without the budget statement store, lineage cannot be checked: UNAVAILABLE, never PASS.
            var storeAbsent = await Coherent(f.Candidate);
            Assert.Equal(V.Unavailable, T.Result(storeAbsent, "NO_CUSTOMER_DRAFT_LINEAGE"));
            Assert.Equal(V.Blocked, storeAbsent.Readiness);

            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await using var schema = new NpgsqlCommand("CREATE SCHEMA IF NOT EXISTS commercial", c);
                await schema.ExecuteNonQueryAsync();
            }
            await CustomerBudgetStatements.InstallOnceAsync(target);
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                var (_, statement) = await CustomerBudgetStatements.StateAsync(c, new CustomerBudgetStatements.Scope(f.Advertiser, lineage, "PH", null),
                    123_456, "PHP", 2, T.Customer, "lineage-budget-0001", default);
                Assert.NotNull(statement);
            }

            async Task<(int Events, int Quotes, long Statements, string[] Authority, string Membership)> Records()
            {
                await using var db = Db();
                var authority = (await db.AdvertiserOpportunities.AsNoTracking().OrderBy(o => o.Id)
                        .Select(o => new { o.Id, o.AuthorityStatus, o.Status }).ToListAsync())
                    .Select(o => $"{o.Id}:{o.AuthorityStatus}:{o.Status}").ToArray();
                var membership = (await db.AdvertiserAccountMemberships.AsNoTracking().SingleAsync(m => m.Subject == T.Customer)).Status;
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var count = new NpgsqlCommand("SELECT count(*) FROM commercial.customer_budget_statements", c);
                return (await db.WeddingPlannerAuditEvents.CountAsync(), await db.Quotes.CountAsync(), (long)(await count.ExecuteScalarAsync())!,
                    authority, membership);
            }
            var before = await Records();

            // AP-01 / AP-31: every structural precondition holds in one coherent snapshot, yet the result is NOT_ESTABLISHED.
            var complete = await Coherent(f.Candidate);
            Assert.Equal("COHERENT", complete.Snapshot);
            Assert.Equal(V.Pass, T.Result(complete, "COHERENT_SNAPSHOT"));
            Assert.Equal(V.Pass, T.Result(complete, "NO_CUSTOMER_DRAFT_LINEAGE"));
            Assert.DoesNotContain(complete.Checks, c => c.Result is V.Fail or V.Unavailable or V.NotProvided);
            Assert.Equal(V.NotEstablished, complete.Readiness);
            T.AssertNeverEligible(complete);

            // AP-32: an identical repeat gives the same result.
            var repeat = await Coherent(f.Candidate);
            Assert.Equal(complete.Readiness, repeat.Readiness);
            Assert.Equal(complete.Checks, repeat.Checks);

            // AP-18: draft lineage through a customer budget statement blocks even an ACTIVE, ordinary program.
            var drafted = await Coherent(lineage);
            Assert.Equal(V.Fail, T.Result(drafted, "NO_CUSTOMER_DRAFT_LINEAGE"));
            Assert.Equal(V.Pass, T.Result(drafted, "NOT_RESERVED_CUSTOMER_DRAFT_PROGRAM"));
            Assert.Equal(V.Blocked, drafted.Readiness);
            Assert.Equal(V.Fail, T.Result(await Coherent(f.ReservedDraft), "NOT_RESERVED_CUSTOMER_DRAFT_PROGRAM"));
            // A stored VERIFIED status is reported as observed, and readiness is still decided by the blockers alone.
            var verified = await Coherent(f.Verified);
            Assert.Equal("VERIFIED", verified.StoredAuthorityStatus);
            Assert.Equal(V.Blocked, verified.Readiness);

            // AP-34: outside one repeatable-read transaction the snapshot is never presented as current.
            await using (var db = Db())
            {
                var mixed = (await V.EvaluateAsync(db, f.Advertiser, f.Candidate, T.Staff, "SIGNED_INSERTION_ORDER", T.GoodDigest, default))!;
                Assert.Equal("NON_TRANSACTIONAL", mixed.Snapshot);
                Assert.Equal(V.Blocked, mixed.Readiness);
            }

            // The controller opens its own repeatable-read snapshot on PostgreSQL and rolls it back.
            await using (var db = Db())
            {
                var (status, value) = await T.Call(db, T.Config(preview: true, lane: true), T.User(T.Staff, "bliss.reviewer"), f.Advertiser, f.Candidate);
                Assert.Equal(200, status);
                var viaHttp = Assert.IsType<V.Preview>(value);
                Assert.Equal("COHERENT", viaHttp.Snapshot);
                Assert.Equal(V.NotEstablished, viaHttp.Readiness);
                Assert.Null(db.Database.CurrentTransaction);
            }

            var mid = await Records();   // nothing written by any preview
            Assert.Equal((before.Events, before.Quotes, before.Statements, before.Membership), (mid.Events, mid.Quotes, mid.Statements, mid.Membership));
            Assert.Equal(before.Authority, mid.Authority);

            // AP-34 (actual concurrent change): a revocation committed by ANOTHER connection while a preview transaction is
            // open is not seen by later reads in that transaction, so one preview never mixes pre- and post-revocation
            // state. The open preview stays a coherent as-of snapshot; it is not re-labelled current.
            await using (var reader = Db())
            {
                await using var tx = await reader.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
                var first = (await V.EvaluateAsync(reader, f.Advertiser, f.Candidate, T.Staff, "SIGNED_INSERTION_ORDER", T.GoodDigest, default))!;
                Assert.Equal(V.Pass, T.Result(first, "BASELINE_ACCOUNT_CONSENT"));
                await using (var writer = Db())
                {
                    (await writer.AdvertiserAccountMemberships.SingleAsync(m => m.Subject == T.Customer)).Status = "REVOKED";
                    await writer.SaveChangesAsync();   // committed concurrently, outside the preview transaction
                }
                var second = (await V.EvaluateAsync(reader, f.Advertiser, f.Candidate, T.Staff, "SIGNED_INSERTION_ORDER", T.GoodDigest, default))!;
                Assert.Equal(first.Checks, second.Checks);       // same snapshot: no partial view of the concurrent change
                Assert.Equal("COHERENT", second.Snapshot);
                Assert.Equal(V.NotEstablished, second.Readiness);  // as-of snapshot still never claims eligibility
                await tx.RollbackAsync();
            }

            // AP-33: after the revocation is committed, the next preview (a new snapshot) rechecks it and blocks.
            var revoked = await Coherent(f.Candidate);
            Assert.Equal(V.Fail, T.Result(revoked, "BASELINE_ACCOUNT_CONSENT"));
            Assert.Equal(V.Blocked, revoked.Readiness);
            var after = await Records();
            Assert.Equal((before.Events, before.Quotes, before.Statements), (after.Events, after.Quotes, after.Statements));
            Assert.Equal(before.Authority, after.Authority);   // no authority or status ever changed
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = new NpgsqlConnection(admin);
            await c.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", c);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
