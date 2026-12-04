using System.Security.Claims;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// C06-B: what GET /api/internal/commercial-opportunities offers must be exactly
// what the sponsored and fleet proposal POSTs accept, on real PostgreSQL
// translation. Disposable schema only; no hosted database, payment or delivery.
public sealed class CommercialMatchmakingPostgresTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly BlissAuthenticationOptions Auth = new()
    {
        Enabled = true, SupabaseEnabled = true, Authority = "https://issuer.example",
        StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
        ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
    };

    private sealed class Fixture
    {
        public DateTime Now = DateTime.UtcNow.AddHours(-1);
        public readonly List<object> Rows = [];
        public Guid Advertiser = Guid.NewGuid(), Program = Guid.NewGuid(), Opportunity = Guid.NewGuid(), Rule = Guid.NewGuid(),
            PricingModel = Guid.NewGuid(), PricingRule = Guid.NewGuid(), Market = Guid.NewGuid(), Workspace = Guid.NewGuid();
        private int key;
        public string Key() => "c06b-" + (++key);

        public Fixture()
        {
            Rows.Add(new Advertiser { Id = Advertiser, Name = "C06B Advertiser", CountryCode = "PH", CreatedAt = Now });
            Rows.Add(new AdvertiserProgram { Id = Program, AdvertiserId = Advertiser, Name = "C06B Program", Status = "ACTIVE" });
            Rows.Add(new AdvertiserOpportunity { Id = Opportunity, AdvertiserProgramId = Program, Name = "C06B Opportunity",
                MarketCountryCode = "PH", Language = "en", Status = "ACTIVE", AuthorityStatus = "VERIFIED" });
            Rows.Add(new RuleVersion { Id = Rule, Version = "c06b-" + Rule.ToString("N"), Name = "C06B rules", IsActive = true, CreatedAt = Now });
            Rows.Add(new PricingModel { Id = PricingModel, Code = "C06B-" + PricingModel.ToString("N")[..12], Name = "Fixed placement", IsActive = true });
            Rows.Add(new PricingRuleVersion { Id = PricingRule, Version = "c06b-" + PricingRule.ToString("N"), Name = "C06B pricing",
                DocumentJson = "{}", IsActive = true, CreatedAt = Now });
            Rows.Add(new GeographicMarket { Id = Market, CountryCode = "PH", CityName = "Manila", MarketCode = "C06B-" + Market.ToString("N"),
                CurrencyCode = "USD", IsActive = true, CreatedAt = Now });
            Rows.Add(new WeddingPlannerWorkspace { Id = Workspace, AdvertiserId = Advertiser, IsPrimary = true, Status = "ACTIVE",
                SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now, UpdatedAt = Now });
        }

        public sealed record Member(Guid Id, Guid Match, Guid Content, Guid Slot, Guid OtherContent);

        public Member AddCreator(string name, string reviewDecision = "APPROVE")
        {
            var creator = Guid.NewGuid(); var match = Guid.NewGuid(); var content = Guid.NewGuid(); var other = Guid.NewGuid();
            var slot = Guid.NewGuid(); var evaluation = Guid.NewGuid();
            var approved = reviewDecision == "APPROVE";
            Rows.Add(new Bliss.Domain.Entities.Creator { Id = creator, Name = name, CountryCode = "PH", PrimaryLanguage = "en",
                AuthorityStatus = "VERIFIED", CreatedAt = Now, UpdatedAt = Now });
            Rows.Add(new ContentItem { Id = content, CreatorId = creator, ContentType = "VIDEO", Title = name + " episode", CreatedAt = Now });
            Rows.Add(new ContentItem { Id = other, CreatorId = creator, ContentType = "VIDEO", Title = name + " other", CreatedAt = Now });
            Rows.Add(new AdInventorySlot { Id = slot, ContentItemId = content, SlotType = "MID_ROLL", DurationSeconds = 30, IsAvailable = true });
            Rows.Add(new BlissMatch { Id = match, CreatorId = creator, AdvertiserOpportunityId = Opportunity, RuleVersionId = Rule,
                Status = approved ? "APPROVED" : "REJECTED", OverallScore = 90, ConfidenceScore = 80, CreatedAt = Now });
            Rows.Add(new MatchEvaluationRun { Id = evaluation, BlissMatchId = match, CreatorId = creator, RuleVersionId = Rule,
                AlgorithmVersion = "c06b", StartedAt = Now, CompletedAt = Now.AddMinutes(1), Status = "COMPLETED", MatchStatus = "APPROVED" });
            Rows.Add(new MatchReviewDecision { Id = Guid.NewGuid(), BlissMatchId = match, CreatorId = creator, MatchEvaluationRunId = evaluation,
                SourceSystem = "C06B_TEST", IdempotencyKey = Key(), ReviewerLabel = "staff", Decision = reviewDecision,
                ResultingMatchStatus = approved ? "APPROVED" : "REJECTED", Rationale = "fixture", Status = "COMPLETED",
                StartedAt = Now.AddMinutes(2), CompletedAt = Now.AddMinutes(3), InputSnapshot = "{}" });
            return new(creator, match, content, slot, other);
        }

        public Guid Rate(Member c, Guid? contentItem = null, Guid? slot = null)
        {
            var id = Guid.NewGuid();
            Rows.Add(new RateRecommendation { Id = id, CreatorId = c.Id, ContentItemId = contentItem ?? c.Content, AdInventorySlotId = slot ?? c.Slot,
                AdvertiserOpportunityId = Opportunity, BlissMatchId = c.Match, GeographicMarketId = Market, PricingModelId = PricingModel,
                PricingRuleVersionId = PricingRule, CurrencyCode = "USD", RangeLow = 100, RangeTarget = 149, RangeHigh = 200,
                ConfidenceLevel = "MEDIUM", InputSnapshotJson = "{}", SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now });
            return id;
        }

        // Builds an APPROVED quote. versions: amount per line for each version;
        // approvals: (version index, decision) in chronological order.
        public (Guid Quote, Guid[] Versions) Quote(Guid[] rates, decimal[] lineAmounts, decimal? total = null, int versionCount = 1,
            (int Version, string Decision)[]? approvals = null)
        {
            var quote = Guid.NewGuid(); var versions = new Guid[versionCount];
            Rows.Add(new Quote { Id = quote, AdvertiserOpportunityId = Opportunity, CurrencyCode = "USD", Status = "APPROVED",
                CurrentVersionNumber = versionCount, RequestedBy = "staff", SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now, UpdatedAt = Now });
            for (var n = 0; n < versionCount; n++)
            {
                versions[n] = Guid.NewGuid();
                var sum = total ?? lineAmounts.Sum();
                Rows.Add(new QuoteVersion { Id = versions[n], QuoteId = quote, ParentVersionId = n == 0 ? null : versions[n - 1], VersionNumber = n + 1,
                    CurrencyCode = "USD", SubtotalAmount = sum, TotalAmount = sum, RevisionReason = "fixture", CreatedBy = "staff",
                    SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now.AddMinutes(10 + n) });
                for (var i = 0; i < rates.Length; i++)
                    Rows.Add(new QuoteLineItem { Id = Guid.NewGuid(), QuoteVersionId = versions[n], RateRecommendationId = rates[i], SortOrder = i,
                        Description = "Placement", Quantity = 1, UnitAmount = lineAmounts[i], LineAmount = lineAmounts[i], CurrencyCode = "USD",
                        RecommendationLow = 100, RecommendationTarget = 149, RecommendationHigh = 200 });
            }
            var minute = 30;
            foreach (var (version, decision) in approvals ?? new[] { (0, "APPROVED") })
                Rows.Add(new QuoteApprovalDecision { Id = Guid.NewGuid(), QuoteId = quote, QuoteVersionId = versions[version], Decision = decision,
                    ReviewerLabel = "staff", Rationale = "fixture", SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now.AddMinutes(minute++) });
            return (quote, versions);
        }
    }

    private static T Staff<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
                new Claim("roles", "bliss.operator", ClaimValueTypes.String, Auth.Authority, Auth.Authority) }, "test", "name", "roles"))
        }};
        return controller;
    }

    private static JsonElement Body(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    private static HashSet<Guid> Ids(JsonElement body, string property) =>
        body.GetProperty(property).EnumerateArray().Select(x => x.GetProperty("quoteId").GetGuid()).ToHashSet();

    [CampaignAuthorityPostgresFact]
    public async Task Offered_quotes_are_exactly_the_quotes_the_proposal_posts_accept()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "c06b_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var f = new Fixture();
            var a = f.AddCreator("Creator A"); var b = f.AddCreator("Creator B"); var c = f.AddCreator("Creator C");
            var rejected = f.AddCreator("Creator R", "REJECT");
            var rateA = f.Rate(a); var rateB = f.Rate(b); var rateC = f.Rate(c); var rateR = f.Rate(rejected);
            var rateAWrongContent = f.Rate(a, contentItem: a.OtherContent);
            // Second slot for creator A to build a duplicate-creator package.
            var slotA2 = Guid.NewGuid();
            f.Rows.Add(new AdInventorySlot { Id = slotA2, ContentItemId = a.Content, SlotType = "POST_ROLL", DurationSeconds = 15, IsAvailable = true });
            var rateA2 = f.Rate(a, slot: slotA2);

            var valid = f.Quote([rateA], [149m]);
            var obsolete = f.Quote([rateA], [149m], versionCount: 2);                                 // v2 current, only v1 approved
            var latestRejected = f.Quote([rateA], [149m], approvals: [(0, "APPROVED"), (0, "REJECTED")]);
            var wrongContent = f.Quote([rateAWrongContent], [149m]);
            var fleet = f.Quote([rateA, rateB], [149m, 149m]);
            var fleetThree = f.Quote([rateA, rateB, rateC], [149m, 149m, 149m]);
            var fleetDuplicateCreator = f.Quote([rateA, rateA2], [149m, 149m]);
            var fleetUnreconciled = f.Quote([rateA, rateB], [149m, 149m], total: 300m);
            var fleetRejectedPlacement = f.Quote([rateA, rateR], [149m, 149m]);
            var fleetStaleApproval = f.Quote([rateA, rateB], [149m, 149m], approvals: [(0, "APPROVED"), (0, "REJECTED")]);

            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(f.Rows);
                await db.SaveChangesAsync();
            }

            JsonElement read;
            await using (var db = new BlissDbContext(options))
                read = Body(await Staff(new StaffCommercialOpportunityController(db, Auth)).Read(null, a.Match, 1, default));
            Assert.Equal(f.Workspace, read.GetProperty("workspaceId").GetGuid());
            Assert.True(Ids(read, "quoteOptions").SetEquals(new[] { valid.Quote }));
            Assert.True(Ids(read, "fleetQuoteOptions").SetEquals(new[] { fleet.Quote, fleetThree.Quote }));
            var models = read.GetProperty("items")[0].GetProperty("models");
            Assert.Equal("PROPOSAL_RESEARCH_CANDIDATE", models[1].GetProperty("status").GetString());
            Assert.Equal("EVIDENCE_REQUIRED", models[4].GetProperty("status").GetString());

            async Task<IActionResult> Sponsored(Guid quote)
            {
                await using var db = new BlissDbContext(options);
                return await Staff(new StaffCommercialProposalController(db, Auth)).Prepare(new(a.Match, quote, f.Workspace,
                    "SPONSORED_PARTNERSHIP", "One mid-roll placement in Manila", Hash, true), default);
            }
            async Task<IActionResult> Fleet((Guid Quote, Guid[] Versions) quote, string scope = "Two-creator Manila package")
            {
                await using var db = new BlissDbContext(options);
                return await Staff(new StaffFleetProposalController(db, Auth)).Prepare(new(a.Match, quote.Quote, quote.Versions[^1],
                    f.Workspace, scope, Hash, Hash, true), default);
            }

            // Every offered quote produces a held proposal on the same fixture.
            var sponsored = Body(await Sponsored(valid.Quote));
            Assert.Equal("DRAFT_HELD", sponsored.GetProperty("status").GetString());
            Assert.False(sponsored.GetProperty("paymentAuthorized").GetBoolean());
            Assert.Equal("NOT_SENT", sponsored.GetProperty("delivery").GetString());
            Assert.True(Body(await Sponsored(valid.Quote)).GetProperty("replay").GetBoolean());
            var fleetDraft = Body(await Fleet(fleet));
            Assert.Equal("DRAFT_HELD", fleetDraft.GetProperty("status").GetString());

            // Every excluded quote is refused by its POST, so nothing offered is a dead end
            // and nothing refused was offered.
            foreach (var excluded in new[] { fleetDuplicateCreator, fleetUnreconciled, fleetRejectedPlacement, fleetStaleApproval })
                Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeActionResult>(await Fleet(excluded)).StatusCode);
            foreach (var excluded in new[] { obsolete.Quote, latestRejected.Quote, wrongContent.Quote })
                Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeActionResult>(await Sponsored(excluded)).StatusCode);

            // An oversized fleet draft is refused explicitly, not as a database length failure.
            // Three placements with a full 500-character scope serialize past 2000 characters.
            var tooLong = Assert.IsType<ConflictObjectResult>(await Fleet(fleetThree, new string('x', 500)));
            Assert.Contains("FLEET_DRAFT_EXCEEDS_AUDIT_RECORD_LIMIT", JsonSerializer.Serialize(tooLong.Value, Web),
                StringComparison.Ordinal);

            await using (var verify = new BlissDbContext(options))
            {
                var held = await verify.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.WorkspaceId == f.Workspace).ToListAsync();
                Assert.Equal(2, held.Count);
                Assert.All(held, x => Assert.Equal("DRAFT_HELD", x.Outcome));
                Assert.Contains(held, x => x.Action == CommercialProposalDraft.Action);
                Assert.Contains(held, x => x.Action == FleetProposalDraft.Action);
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
