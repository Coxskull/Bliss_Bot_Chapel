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
            async Task<IActionResult> Form(Microsoft.Extensions.Configuration.IConfiguration config, string sha)
            {
                await using var db = new BlissDbContext(options);
                var evaluator = new MatchRuleEvaluationService(db);
                return await Staff(new StaffLatentDemandController(db, Auth, config, new MatchFormationService(db, evaluator), new MatchReviewService(db)))
                    .Form(new(opportunity, creator, rule, sha), default);
            }
            async Task<IActionResult> Review(Guid match, string decision, string rationale, bool reviewed = true)
            {
                await using var db = new BlissDbContext(options);
                var evaluator = new MatchRuleEvaluationService(db);
                return await Staff(new StaffLatentDemandController(db, Auth, on, new MatchFormationService(db, evaluator), new MatchReviewService(db)))
                    .Review(new(match, decision, rationale, reviewed), default);
            }

            var candidate = Assert.Single((await Reconsider()).GetProperty("candidates").EnumerateArray());
            Assert.Equal("REVIEW_REQUIRED", candidate.GetProperty("matchStatus").GetString());
            var sha = candidate.GetProperty("evidenceSha256").GetString()!;

            Assert.Equal(403, Status(await Form(off, sha)));
            Assert.Equal(409, Status(await Form(on, new string('b', 64))));
            var formed = Body(await Form(on, sha));
            Assert.Equal("REVIEW_REQUIRED", formed.GetProperty("matchStatus").GetString());
            Assert.True(formed.GetProperty("reviewRequired").GetBoolean());
            Assert.False(formed.GetProperty("quoted").GetBoolean());
            var match = formed.GetProperty("matchId").GetGuid();
            Assert.True(Body(await Form(on, sha)).GetProperty("replay").GetBoolean());
            // The pair is no longer latent: reconsideration skips it as already paired.
            var after = await Reconsider();
            Assert.Empty(after.GetProperty("candidates").EnumerateArray());
            Assert.Equal(1, after.GetProperty("alreadyPaired").GetInt32());

            Assert.Equal(400, Status(await Review(match, "APPROVE", "too short")));
            Assert.Equal(400, Status(await Review(match, "APPROVE", "Audience verified from channel analytics export.", reviewed: false)));
            Assert.Equal(404, Status(await Review(unrelatedMatch, "APPROVE", "Audience verified from channel analytics export.")));
            var decided = Body(await Review(match, "APPROVE", "Audience verified from channel analytics export."));
            Assert.Equal("APPROVED", decided.GetProperty("resultingMatchStatus").GetString());
            Assert.True(Body(await Review(match, "APPROVE", "Audience verified from channel analytics export.")).GetProperty("replay").GetBoolean());

            // Integration: the existing Commercial Opportunities read now sees a current approved match,
            // which is the precondition for the existing Economics quote and proposal steps.
            await using (var db = new BlissDbContext(options))
            {
                var read = Body(await Staff(new StaffCommercialOpportunityController(db, Auth)).Read(null, match, 1, default));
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
