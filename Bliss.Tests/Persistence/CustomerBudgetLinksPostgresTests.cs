using System.Net;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-015 T02: a staff-reviewed link from a customer's own budget statement (stated on its DRAFT/UNVERIFIED campaign
// opportunity) to a separate VERIFIED opportunity of the same advertiser, on a throwaway PostgreSQL database with the full
// model and the guarded budget table. Fictional identities only.
public sealed class CustomerBudgetLinksPostgresTests
{
    private const string Staff = "staff-reviewer-subject";
    private const string Customer = "customer-a-subject";

    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
            throw new InvalidOperationException("Budget link tests require a loopback campaign_test or bliss_ci fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Staff_link_is_exact_same_advertiser_same_market_consented_audited_and_promotes_nothing()
    {
        var admin = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(admin);
        RequireDisposableFixture(builder);
        var database = "customer_budget_link_" + Guid.NewGuid().ToString("N");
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
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await using var schema = new NpgsqlCommand("CREATE SCHEMA IF NOT EXISTS commercial", c);
                await schema.ExecuteNonQueryAsync();
            }
            await CustomerBudgetStatements.InstallOnceAsync(target);

            var a = Guid.NewGuid(); var b = Guid.NewGuid();
            Guid Opp(BlissDbContext db, Guid advertiser, string authority, string status, string? market, string name)
            {
                var program = new AdvertiserProgram { Id = Guid.NewGuid(), AdvertiserId = advertiser, Name = name + " program", Status = status };
                var opportunity = new AdvertiserOpportunity { Id = Guid.NewGuid(), AdvertiserProgramId = program.Id, Name = name,
                    MarketCountryCode = market, Status = status, AuthorityStatus = authority };
                db.AdvertiserPrograms.Add(program); db.AdvertiserOpportunities.Add(opportunity);
                return opportunity.Id;
            }
            Guid draft, verifiedPh, verifiedId, unverifiedPh, otherAdvertiserPh;
            await using (var db = Db())
            {
                db.Advertisers.AddRange(new Advertiser { Id = a, Name = "Fictional A", CountryCode = "PH", CreatedAt = DateTime.UtcNow },
                    new Advertiser { Id = b, Name = "Fictional B", CountryCode = "PH", CreatedAt = DateTime.UtcNow });
                draft = Opp(db, a, "UNVERIFIED", "DRAFT", null, "Customer draft");
                verifiedPh = Opp(db, a, "VERIFIED", "ACTIVE", "PH", "Verified PH");
                verifiedId = Opp(db, a, "VERIFIED", "ACTIVE", "ID", "Verified ID");
                unverifiedPh = Opp(db, a, "UNVERIFIED", "ACTIVE", "PH", "Unverified PH");
                otherAdvertiserPh = Opp(db, b, "VERIFIED", "ACTIVE", "PH", "Other advertiser PH");
                db.AdvertiserAccountMemberships.Add(new AdvertiserAccountMembership { Id = Guid.NewGuid(), Subject = Customer, AdvertiserId = a,
                    Status = "ACTIVE", CreatedAt = DateTime.UtcNow });
                db.AdvertiserRegistrationReceipts.Add(new AdvertiserRegistrationReceipt { Id = Guid.NewGuid(), RequestKey = Guid.NewGuid(),
                    Subject = Customer, AdvertiserId = a, RequestSha256 = new string('a', 64),
                    PrivacyNoticeVersion = AdvertiserRegistrationController.PrivacyNoticeVersion,
                    TermsVersion = AdvertiserRegistrationController.TermsVersion, ProcessingConsent = true, TermsAccepted = true,
                    CreatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            CustomerBudgetStatements.Statement statement;
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                statement = (await CustomerBudgetStatements.StateAsync(c, new CustomerBudgetStatements.Scope(a, draft, "PH", null),
                    606_967, "PHP", 2, Customer, "draft-budget-0001", default)).Statement!;
            }

            CustomerBudgetLinks.LinkRequest Request(Guid targetOpp, string key, long amount = 606_967, string market = "PH", bool reviewed = true,
                Guid? statementId = null) => new(statementId ?? statement.Id, targetOpp, amount, "PHP", market, reviewed, key);
            async Task<CustomerBudgetLinks.Result> Link(CustomerBudgetLinks.LinkRequest r)
            {
                await using var db = Db();
                return await CustomerBudgetLinks.LinkAsync(db, Staff, r, DateTime.UtcNow, default);
            }
            async Task<CustomQuoteDesk.CustomerBudget?> Desk(Guid opportunity)
            {
                await using var db = Db();
                return await CustomQuoteDesk.CustomerBudgetAsync(db, a, opportunity, default);
            }
            async Task<string> State(Guid opportunity)
            {
                await using var db = Db();
                var (_, state) = await CustomQuoteDesk.CustomerBudgetWithLinkAsync(db, a, opportunity, default);
                Assert.Equal(state, (await CustomerBudgetLinks.EvaluateAsync(db, a, opportunity, default)).State);
                return state;
            }
            async Task<(int Events, long Statements, string Membership, string Target)> Records()
            {
                await using var db = Db();
                var events = await db.WeddingPlannerAuditEvents.CountAsync(x => x.Action == CustomerBudgetLinks.Action);
                var membership = (await db.AdvertiserAccountMemberships.AsNoTracking().SingleAsync(m => m.Subject == Customer)).Status;
                var targetAuthority = (await db.AdvertiserOpportunities.AsNoTracking().SingleAsync(o => o.Id == verifiedPh)).AuthorityStatus;
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var count = new NpgsqlCommand("SELECT count(*) FROM commercial.customer_budget_statements", c);
                return (events, (long)(await count.ExecuteScalarAsync())!, membership, targetAuthority);
            }
            async Task Mutate(Action<BlissDbContext, AdvertiserAccountMembership, AdvertiserOpportunity> change)
            {
                await using var db = Db();
                var m = await db.AdvertiserAccountMemberships.SingleAsync(x => x.Subject == Customer);
                var o = await db.AdvertiserOpportunities.SingleAsync(x => x.Id == verifiedPh);
                change(db, m, o);
                await db.SaveChangesAsync();
            }

            // Before any link the verified opportunity has no budget: the draft statement is not an implicit fallback.
            Assert.Null(await Desk(verifiedPh));

            // Refusals write nothing.
            Assert.Equal((400, "BUDGET_REVIEW_REQUIRED"), Pair(await Link(Request(verifiedPh, "link-key-r1", reviewed: false))));
            Assert.Equal((409, "STATEMENT_CHANGED"), Pair(await Link(Request(verifiedPh, "link-key-r2", amount: 606_968))));
            Assert.Equal((409, "STATEMENT_CHANGED"), Pair(await Link(Request(verifiedPh, "link-key-r3", market: "ID"))));
            Assert.Equal((404, "TARGET_OPPORTUNITY_NOT_FOUND"), Pair(await Link(Request(otherAdvertiserPh, "link-key-r4"))));
            Assert.Equal((409, "TARGET_OPPORTUNITY_NOT_VERIFIED_ACTIVE"), Pair(await Link(Request(unverifiedPh, "link-key-r5"))));
            Assert.Equal((409, "MARKET_MISMATCH"), Pair(await Link(Request(verifiedId, "link-key-r6"))));
            Assert.Equal((409, "TARGET_IS_STATEMENT_SCOPE"), Pair(await Link(Request(draft, "link-key-r7"))));
            Assert.Equal((404, "STATEMENT_NOT_FOUND"), Pair(await Link(Request(verifiedPh, "link-key-r8", statementId: Guid.NewGuid()))));
            await using (var db = Db())
            {
                (await db.AdvertiserAccountMemberships.SingleAsync(m => m.Subject == Customer)).Status = "REVOKED";
                await db.SaveChangesAsync();
            }
            Assert.Equal((409, "CUSTOMER_CONSENT_NOT_CURRENT"), Pair(await Link(Request(verifiedPh, "link-key-r9"))));
            await using (var db = Db())
            {
                (await db.AdvertiserAccountMemberships.SingleAsync(m => m.Subject == Customer)).Status = "ACTIVE";
                await db.SaveChangesAsync();
                Assert.False(await db.WeddingPlannerAuditEvents.AnyAsync(x => x.Action == CustomerBudgetLinks.Action));
            }

            // The link: exact statement, same advertiser and market, consent current, audited, nothing promoted.
            var linked = await Link(Request(verifiedPh, "link-key-0001"));
            Assert.Equal(201, linked.Status);
            var budget = await Desk(verifiedPh);
            Assert.Equal(new CustomQuoteDesk.CustomerBudget(statement.Id, 6069.67m, "PHP", CustomerBudgetLinks.LinkedSource, "PH"), budget);
            Assert.Null(await Desk(verifiedId));                                     // no cross-opportunity spill
            Assert.Equal(CustomerBudgetLinks.Current, await State(verifiedPh));

            // Read-time re-validation AFTER linking: revoked consent, a demoted or re-marketed target each withhold the linked
            // budget (NOT_EVALUATED, state shown to staff) without writing or changing any link or statement record.
            var baseline = await Records();
            await Mutate((_, m, _) => m.Status = "REVOKED");
            Assert.Null(await Desk(verifiedPh));
            Assert.Equal(CustomerBudgetLinks.ReviewConsent, await State(verifiedPh));
            Assert.Equal((baseline.Events, baseline.Statements), ((await Records()).Events, (await Records()).Statements));
            await Mutate((_, m, _) => m.Status = "ACTIVE");
            Assert.Equal(CustomerBudgetLinks.Current, await State(verifiedPh));
            await Mutate((_, _, o) => o.AuthorityStatus = "UNVERIFIED");
            Assert.Null(await Desk(verifiedPh));
            Assert.Equal(CustomerBudgetLinks.ReviewTarget, await State(verifiedPh));
            await Mutate((_, _, o) => { o.AuthorityStatus = "VERIFIED"; o.Status = "PAUSED"; });
            Assert.Equal(CustomerBudgetLinks.ReviewTarget, await State(verifiedPh));
            await Mutate((_, _, o) => { o.Status = "ACTIVE"; o.MarketCountryCode = "ID"; });
            Assert.Equal(CustomerBudgetLinks.ReviewTarget, await State(verifiedPh));
            await Mutate((_, _, o) => o.MarketCountryCode = "PH");
            Assert.Equal(CustomerBudgetLinks.Current, await State(verifiedPh));
            Assert.Equal(statement.Id, (await Desk(verifiedPh))!.RecordId);
            var restored = await Records();
            Assert.Equal((baseline.Events, baseline.Statements, "ACTIVE", "VERIFIED"), restored);
            await using (var db = Db())
            {
                var e = await db.WeddingPlannerAuditEvents.SingleAsync(x => x.Id == linked.LinkId);
                Assert.Equal((CustomerBudgetLinks.Action, "OPERATOR", Staff, CustomerBudgetLinks.Linked, a),
                    (e.Action, e.ActorType, e.ActorLabel, e.Outcome, e.AdvertiserId));
                Assert.Equal(CustomerBudgetLinks.TargetKey(verifiedPh), e.RequestId);
                Assert.DoesNotContain(Customer, e.Detail);                           // the customer subject is stored only as a digest
                var d = CustomerBudgetLinks.Parse(e)!;
                Assert.Equal((statement.Id, draft, 606_967L, "PHP", "PH", true, true),
                    (d.StatementId!.Value, d.SourceOpportunityId!.Value, d.AmountMinor!.Value, d.Currency, d.MarketCountry, d.ConsentVerified, d.BudgetReviewed));
                var draftOpp = await db.AdvertiserOpportunities.AsNoTracking().SingleAsync(o => o.Id == draft);
                var verified = await db.AdvertiserOpportunities.AsNoTracking().SingleAsync(o => o.Id == verifiedPh);
                Assert.Equal(("DRAFT", "UNVERIFIED"), (draftOpp.Status, draftOpp.AuthorityStatus));
                Assert.Equal(("ACTIVE", "VERIFIED"), (verified.Status, verified.AuthorityStatus));
                Assert.False(await db.Quotes.AnyAsync());
            }

            // Idempotency: the same decision replays; the same key for another decision is refused.
            Guid secondId;
            var replay = await Link(Request(verifiedPh, "link-key-0001"));
            Assert.Equal((200, true, linked.LinkId), (replay.Status, replay.Replay, replay.LinkId));
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                var second = (await CustomerBudgetStatements.StateAsync(c, new CustomerBudgetStatements.Scope(a, draft, "PH", null),
                    700_000, "PHP", 2, Customer, "draft-budget-0002", default)).Statement!;
                Assert.Equal((409, "IDEMPOTENCY_KEY_REUSED"), Pair(await Link(Request(verifiedPh, "link-key-0001", amount: 700_000, statementId: second.Id))));
                secondId = second.Id;
            }
            // The link pins the reviewed version: a newer customer statement for the draft neither replaces it silently nor
            // keeps the stale amount in use; staff must review again. The original link stays the historical record.
            Assert.Null(await Desk(verifiedPh));
            Assert.Equal(CustomerBudgetLinks.ReviewNewer, await State(verifiedPh));
            Assert.Equal((409, "STATEMENT_SUPERSEDED"), Pair(await Link(Request(verifiedPh, "link-key-old-1"))));
            await using (var db = Db())
            {
                var historical = CustomerBudgetLinks.Parse(await db.WeddingPlannerAuditEvents.SingleAsync(x => x.Id == linked.LinkId))!;
                Assert.Equal((statement.Id, 606_967L), (historical.StatementId!.Value, historical.AmountMinor!.Value));
            }

            // Unlink needs a rationale and the current link; afterwards there is no budget (no fallback).
            await using (var db = Db())
            {
                Assert.Equal((400, "RATIONALE_REQUIRED"), Pair(await CustomerBudgetLinks.UnlinkAsync(db, Staff,
                    new(verifiedPh, linked.LinkId!.Value, "", "unlink-key-01"), DateTime.UtcNow, default)));
                var unlinked = await CustomerBudgetLinks.UnlinkAsync(db, Staff,
                    new(verifiedPh, linked.LinkId!.Value, "Linked to the wrong opportunity in review.", "unlink-key-01"), DateTime.UtcNow, default);
                Assert.Equal(201, unlinked.Status);
                var again = await CustomerBudgetLinks.UnlinkAsync(db, Staff,
                    new(verifiedPh, linked.LinkId!.Value, "Linked to the wrong opportunity in review.", "unlink-key-01"), DateTime.UtcNow, default);
                Assert.Equal((200, true), (again.Status, again.Replay));
                Assert.Equal((409, "LINK_NOT_CURRENT"), Pair(await CustomerBudgetLinks.UnlinkAsync(db, Staff,
                    new(verifiedPh, linked.LinkId!.Value, "Again.", "unlink-key-02"), DateTime.UtcNow, default)));
            }
            Assert.Null(await Desk(verifiedPh));

            // A new link wins over older direct statements; a newer direct statement on the verified opportunity wins over it.
            await Task.Delay(20);
            Assert.Equal((409, "STATEMENT_CHANGED"), Pair(await Link(Request(verifiedPh, "link-key-0002", statementId: secondId))));
            Assert.Equal(201, (await Link(Request(verifiedPh, "link-key-0002", amount: 700_000, statementId: secondId))).Status);
            Assert.Equal((secondId, CustomerBudgetLinks.LinkedSource, 7000.00m), (await Desk(verifiedPh)) is { } relinked
                ? (relinked.RecordId, relinked.Source, relinked.Amount) : default);
            Assert.Equal(CustomerBudgetLinks.Current, await State(verifiedPh));
            await Task.Delay(20);
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                var direct = (await CustomerBudgetStatements.StateAsync(c, new CustomerBudgetStatements.Scope(a, verifiedPh, "PH", null),
                    800_000, "PHP", 2, Customer, "direct-budget-01", default)).Statement!;
                var current = await Desk(verifiedPh);
                Assert.Equal((direct.Id, CustomerBudgetStatements.Source, 8000.00m), (current!.RecordId, current.Source, current.Amount));
            }

            // The staff review readback lists the advertiser's statements and the verified opportunities with their links only.
            await using (var db = Db())
            {
                var connection = (NpgsqlConnection)db.Database.GetDbConnection();
                await db.Database.OpenConnectionAsync();
                Assert.Equal(3, (await CustomerBudgetStatements.ForAdvertiserAsync(connection, null, a, 20, default)).Count);
                Assert.Empty(await CustomerBudgetStatements.ForAdvertiserAsync(connection, null, b, 20, default));
            }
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

    private static (int, string?) Pair(CustomerBudgetLinks.Result r) => (r.Status, r.Error);

    [Fact]
    public void Event_ids_are_deterministic_per_staff_subject_and_key()
    {
        Assert.Equal(CustomerBudgetLinks.EventId("s", "key-00001"), CustomerBudgetLinks.EventId("s", "key-00001"));
        Assert.NotEqual(CustomerBudgetLinks.EventId("s", "key-00001"), CustomerBudgetLinks.EventId("t", "key-00001"));
        Assert.NotEqual(CustomerBudgetLinks.EventId("s", "key-00001"), CustomerBudgetLinks.EventId("s", "key-00002"));
        Assert.Equal(51, CustomerBudgetLinks.TargetKey(Guid.NewGuid()).Length);   // fits the 64-character request id column
    }

    [Fact]
    public void Staff_budget_link_routes_are_exact_and_staff_only()
    {
        const string root = "/api/internal/customer-budget-links";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(root)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(root), staffCreativePreparationEnabled: true));
        foreach (var path in new[] { root, root + "/unlink" })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
        }
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(root + "/unlink"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(root + "/other"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("DELETE", new PathString(root), staffCreativePreparationEnabled: true));
    }
}
