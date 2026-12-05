using System.Security.Claims;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Pumpkin Principle on real PostgreSQL: retained unmatched demand -> reconsideration candidate -> exact staff
// formation (evaluated by the active rule) -> staff review -> eligible for the existing quote/proposal path.
public sealed class LatentDemandFormationPostgresTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly BlissAuthenticationOptions Auth = new()
    {
        Enabled = true, SupabaseEnabled = true, Authority = "https://issuer.example",
        StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
        ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
    };
    private static T Staff<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
                new Claim("roles", "bliss.operator", ClaimValueTypes.String, Auth.Authority, Auth.Authority) }, "test", "name", "roles")) } };
        return controller;
    }
    private static JsonElement Body(IActionResult r) => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, Web);
    private static int Status(IActionResult r) => Assert.IsAssignableFrom<IStatusCodeActionResult>(r).StatusCode ?? 200;

    [Fact]
    public void Gate_allows_exact_staff_posts_only()
    {
        foreach (var path in new[] { "/api/internal/commercial-opportunities/reconsideration/form", "/api/internal/commercial-opportunities/match-review" })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        }
    }

    [CampaignAuthorityPostgresFact]
    public async Task Latent_candidate_is_formed_reviewed_and_becomes_a_current_approved_match()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "latent_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var on = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [StaffLatentDemandController.EnabledKey] = "true" }).Build();
            var off = new ConfigurationBuilder().Build();
            var now = DateTime.UtcNow.AddHours(-1);
            Guid advertiser = Guid.NewGuid(), program = Guid.NewGuid(), opportunity = Guid.NewGuid(), rule = Guid.NewGuid(),
                creator = Guid.NewGuid(), content = Guid.NewGuid(), slot = Guid.NewGuid(), unrelatedMatch = Guid.NewGuid();
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(
                    new Advertiser { Id = advertiser, Name = "Latent Advertiser", CountryCode = "PH", CreatedAt = now },
                    new AdvertiserProgram { Id = program, AdvertiserId = advertiser, Name = "Latent Program", Status = "ACTIVE" },
                    new AdvertiserOpportunity { Id = opportunity, AdvertiserProgramId = program, Name = "Latent Opportunity", MarketCountryCode = "PH",
                        Language = "en", Status = "ACTIVE", AuthorityStatus = "VERIFIED" },
                    new RuleVersion { Id = rule, Version = "latent-" + rule.ToString("N"), Name = "Latent rules", IsActive = true, CreatedAt = now,
                        DocumentJson = """{"minAudienceSize":1000,"requireOpportunityMarketCountry":true,"requireLanguageOverlap":true,"prohibitedCategories":["tobacco"]}""" },
                    // Unknown audience: the rule must keep this REVIEW_REQUIRED, never a pass.
                    new Creator { Id = creator, Name = "Latent Creator", CountryCode = "PH", PrimaryLanguage = "en", AudienceSize = null,
                        AuthorityStatus = "VERIFIED", CreatedAt = now, UpdatedAt = now },
                    new ContentItem { Id = content, CreatorId = creator, ContentType = "VIDEO", Title = "Episode", CreatedAt = now },
                    new AdInventorySlot { Id = slot, ContentItemId = content, SlotType = "MID_ROLL", DurationSeconds = 30, IsAvailable = true });
                await db.SaveChangesAsync();
            }
            async Task<JsonElement> Reconsider()
            {
                await using var db = new BlissDbContext(options);
                return Body(await Staff(new StaffCommercialOpportunityController(db, Auth)).Reconsider(default));
            }
            async Task<IActionResult> Form(Microsoft.Extensions.Configuration.IConfiguration config, string sha, Guid? forCreator = null)
            {
                await using var db = new BlissDbContext(options);
                var evaluator = new MatchRuleEvaluationService(db);
                return await Staff(new StaffLatentDemandController(db, Auth, config, new MatchFormationService(db, evaluator), new MatchReviewService(db)))
                    .Form(new(opportunity, forCreator ?? creator, rule, sha), default);
            }
            async Task<IActionResult> Review(Guid match, Guid evaluation, string decision, string rationale, bool reviewed = true)
            {
                await using var db = new BlissDbContext(options);
                var evaluator = new MatchRuleEvaluationService(db);
                return await Staff(new StaffLatentDemandController(db, Auth, on, new MatchFormationService(db, evaluator), new MatchReviewService(db)))
                    .Review(new(match, evaluation, decision, rationale, reviewed), default);
            }
            async Task SetSlot(bool available)
            {
                await using var db = new BlissDbContext(options);
                (await db.AdInventorySlots.SingleAsync(x => x.Id == slot)).IsAvailable = available; await db.SaveChangesAsync();
            }

            var candidate = Assert.Single((await Reconsider()).GetProperty("candidates").EnumerateArray());
            Assert.Equal("REVIEW_REQUIRED", candidate.GetProperty("matchStatus").GetString());
            var sha = candidate.GetProperty("evidenceSha256").GetString()!;

            Assert.Equal(403, Status(await Form(off, sha)));
            Assert.Equal(409, Status(await Form(on, new string('b', 64))));
            // Stale evidence: inventory disappears between reconsideration and formation -> refused, nothing formed.
            await SetSlot(false);
            Assert.Equal(409, Status(await Form(on, sha)));
            await SetSlot(true);

            // Concurrent formation of the same reviewed evidence: exactly one match and one formation run.
            var forms = await Task.WhenAll(Form(on, sha), Form(on, sha), Form(on, sha));
            Assert.Contains(forms, r => Status(r) == 200);
            Assert.All(forms, r => Assert.Contains(Status(r), new[] { 200, 409, 503 }));
            await using (var db = new BlissDbContext(options))
            {
                Assert.Equal(1, await db.BlissMatches.CountAsync());
                var run = await db.MatchFormationRuns.SingleAsync();
                Assert.Equal(StaffLatentDemandController.FormationKey(sha), run.IdempotencyKey);
            }
            var formed = Body(await Form(on, sha));
            Assert.True(formed.GetProperty("replay").GetBoolean());
            Assert.Equal(sha, formed.GetProperty("evidenceSha256").GetString());
            Assert.Equal("REVIEW_REQUIRED", formed.GetProperty("matchStatus").GetString());
            Assert.False(formed.GetProperty("quoted").GetBoolean());
            var match = formed.GetProperty("matchId").GetGuid();
            var evaluation = formed.GetProperty("evaluationId").GetGuid();
            // Replay is bound to the hash: the pair cannot be re-formed under any other evidence.
            Assert.Equal(409, Status(await Form(on, new string('c', 64))));
            var after = await Reconsider();
            Assert.Empty(after.GetProperty("candidates").EnumerateArray());
            Assert.Equal(1, after.GetProperty("alreadyPaired").GetInt32());

            const string why = "Audience verified from channel analytics export.";
            Assert.Equal(400, Status(await Review(match, evaluation, "APPROVE", "too short")));
            Assert.Equal(400, Status(await Review(match, evaluation, "APPROVE", why, reviewed: false)));
            Assert.Equal(404, Status(await Review(unrelatedMatch, evaluation, "APPROVE", why)));
            Assert.Equal(409, Status(await Review(match, Guid.NewGuid(), "APPROVE", why)));

            // Competing terminal decisions: exactly one of APPROVE / REJECT can succeed.
            var decisions = await Task.WhenAll(Review(match, evaluation, "APPROVE", why), Review(match, evaluation, "REJECT", why + " Rejected."));
            Assert.Single(decisions, r => Status(r) == 200);
            Assert.All(decisions, r => Assert.Contains(Status(r), new[] { 200, 409, 503 }));
            string winner, status;
            await using (var db = new BlissDbContext(options))
            {
                var terminal = await db.MatchReviewDecisions.AsNoTracking().Where(x => x.Decision == "APPROVE" || x.Decision == "REJECT").ToListAsync();
                winner = Assert.Single(terminal).Decision;
                status = (await db.BlissMatches.AsNoTracking().SingleAsync(x => x.Id == match)).Status;
                Assert.Equal(winner == "APPROVE" ? "APPROVED" : "INELIGIBLE", status);
            }
            var winnerWhy = winner == "APPROVE" ? why : why + " Rejected.";
            Assert.True(Body(await Review(match, evaluation, winner, winnerWhy)).GetProperty("replay").GetBoolean());
            // A reused key with a changed rationale is not a replay.
            Assert.Equal(409, Status(await Review(match, evaluation, winner, winnerWhy + " Edited.")));

            // Integration (deterministic, on newly arrived supply): a creator who becomes available later is
            // reconsidered, formed, approved, and then seen by the existing Commercial Opportunities read as a
            // current approved match, the precondition for the Economics quote and proposal steps.
            var creator2 = Guid.NewGuid(); var content2 = Guid.NewGuid();
            await using (var db = new BlissDbContext(options))
            {
                db.AddRange(new Creator { Id = creator2, Name = "Later Creator", CountryCode = "PH", PrimaryLanguage = "en", AudienceSize = null,
                        AuthorityStatus = "VERIFIED", CreatedAt = now, UpdatedAt = now },
                    new ContentItem { Id = content2, CreatorId = creator2, ContentType = "VIDEO", Title = "Episode 2", CreatedAt = now },
                    new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = content2, SlotType = "MID_ROLL", DurationSeconds = 30, IsAvailable = true });
                await db.SaveChangesAsync();
            }
            Guid approvedMatch;
            var candidates = (await Reconsider()).GetProperty("candidates").EnumerateArray().ToArray();
            if (winner == "APPROVE")
            {
                // An approved match removes the opportunity from latent demand entirely.
                Assert.Empty(candidates);
                approvedMatch = match;
            }
            else
            {
                // Rejected pair stays paired; the newly available creator is the only fresh candidate.
                var later = Assert.Single(candidates);
                Assert.Equal(creator2, later.GetProperty("creatorId").GetGuid());
                var formed2 = Body(await Form(on, later.GetProperty("evidenceSha256").GetString()!, creator2));
                approvedMatch = formed2.GetProperty("matchId").GetGuid();
                Assert.Equal("APPROVED", Body(await Review(approvedMatch, formed2.GetProperty("evaluationId").GetGuid(), "APPROVE", why))
                    .GetProperty("resultingMatchStatus").GetString());
            }
            await using (var db = new BlissDbContext(options))
            {
                var read = Body(await Staff(new StaffCommercialOpportunityController(db, Auth)).Read(null, approvedMatch, 1, default));
                var item = Assert.Single(read.GetProperty("items").EnumerateArray());
                Assert.True(item.GetProperty("currentApproval").GetBoolean());
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
