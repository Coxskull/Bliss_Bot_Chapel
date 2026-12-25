using System.Net;
using System.Net.Http.Json;
using Bliss.Api.Contracts;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

// P0 bounded end-to-end acceptance mission, part A (Fleet prospect -> Chapel): one chain over the real HTTP pipeline and one
// database, synthetic data only, no provider, payment or outreach. Each step reads back what the previous step persisted:
// ingest a NEW creator -> form a match for THAT creator with rule evaluation -> human review when the evaluation requires it
// -> reload from a fresh client and a fresh database scope. Replays must not duplicate anything.
public sealed class EndToEndChapelAcceptanceMissionTests : IClassFixture<BlissApiFactory>
{
    private readonly BlissApiFactory _factory;
    public EndToEndChapelAcceptanceMissionTests(BlissApiFactory factory) => _factory = factory;

    [Fact]
    public async Task New_prospect_flows_from_ingestion_through_match_evaluation_and_review_with_persisted_readbacks()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            await new Phase1DataSeeder(db).SeedAsync();
            await new Phase2DataSeeder(db).SeedAsync();
        }
        var mission = Guid.NewGuid().ToString("N");
        var client = _factory.CreateClient();

        // 1. Fleet prospect ingestion (a creator that does not exist yet).
        var ingestion = new CreatorIngestionRequest("E2EMission", $"e2e-ingest-{mission}", "YouTube", $"e2e-channel-{mission}",
            $"E2E Mission Creator {mission[..8]}", $"https://example.test/e2e/{mission}", "PH", "English", 100_000, 100_000,
            null, null, null, "Metro Manila", "STRONG", $"https://example.test/e2e/{mission}/source", "MEDIUM", null);
        var ingested = await client.PostAsJsonAsync("/api/creator-ingestions", ingestion);
        Assert.Equal(HttpStatusCode.Created, ingested.StatusCode);
        var run = (await ingested.Content.ReadFromJsonAsync<CreatorIngestionResultDto>())!;
        Assert.False(run.IsReplay);
        var ingestReplay = (await (await client.PostAsJsonAsync("/api/creator-ingestions", ingestion)).Content.ReadFromJsonAsync<CreatorIngestionResultDto>())!;
        Assert.True(ingestReplay.IsReplay);
        Assert.Equal(run.CreatorId, ingestReplay.CreatorId);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/creators/{run.CreatorId}")).StatusCode);
        Assert.Contains("inputSnapshot", await client.GetStringAsync($"/api/creator-ingestions/{run.RunId}"));

        // 2. Chapel match formation for THAT creator, evaluated on create against an existing opportunity and rule version.
        var formation = new MatchFormationRequest("E2EMission", $"e2e-match-{mission}", run.CreatorId,
            Phase2DataSeeder.OpportunityPhId, Phase2DataSeeder.RuleVersion2Id, true);
        var formed = await client.PostAsJsonAsync("/api/bliss/matches", formation);
        Assert.Equal(HttpStatusCode.Created, formed.StatusCode);
        var match = (await formed.Content.ReadFromJsonAsync<MatchFormationResultDto>())!;
        Assert.Equal(run.CreatorId, match.CreatorId);
        Assert.NotEqual("CREATED", match.MatchStatus);   // evaluation ran
        var matchReplay = (await (await client.PostAsJsonAsync("/api/bliss/matches", formation)).Content.ReadFromJsonAsync<MatchFormationResultDto>())!;
        Assert.True(matchReplay.IsReplay);
        Assert.Equal(match.BlissMatchId, matchReplay.BlissMatchId);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/bliss/matches/{match.BlissMatchId}")).StatusCode);
        Assert.Contains(match.RunId.ToString(), await client.GetStringAsync("/api/match-formation-runs"));
        var evaluations = await client.GetStringAsync($"/api/bliss/matches/{match.BlissMatchId}/evaluation-runs");
        Assert.Contains(match.BlissMatchId.ToString(), evaluations);

        // 3. Human review: required evaluations are decided by an operator; any other status cannot be approved.
        var review = new MatchReviewRequest("E2EMission", $"e2e-review-{mission}", match.BlissMatchId, "E2E_OPERATOR", "APPROVE",
            "End-to-end acceptance mission review (synthetic).");
        var reviewed = await client.PostAsJsonAsync("/api/match-review-decisions", review);
        string expectedStatus;
        if (match.MatchStatus == "REVIEW_REQUIRED")
        {
            Assert.Equal(HttpStatusCode.Created, reviewed.StatusCode);
            var decision = (await reviewed.Content.ReadFromJsonAsync<MatchReviewResultDto>())!;
            Assert.Equal("APPROVED", decision.ResultingMatchStatus);
            Assert.True((await (await client.PostAsJsonAsync("/api/match-review-decisions", review)).Content.ReadFromJsonAsync<MatchReviewResultDto>())!.IsReplay);
            Assert.Contains(decision.DecisionId.ToString(), await client.GetStringAsync($"/api/bliss/matches/{match.BlissMatchId}/review-decisions"));
            Assert.DoesNotContain(match.BlissMatchId.ToString(), await client.GetStringAsync("/api/match-reviews/queue"));
            expectedStatus = "APPROVED";
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, reviewed.StatusCode);
            expectedStatus = match.MatchStatus;
        }

        // 4. Reload: a new client and a fresh database scope see exactly one creator, one formation and the final status.
        var reload = _factory.CreateClient();
        Assert.Contains(run.CreatorId.ToString(), await reload.GetStringAsync($"/api/bliss/matches/{match.BlissMatchId}"));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            var stored = await db.BlissMatches.AsNoTracking().SingleAsync(x => x.Id == match.BlissMatchId);
            Assert.Equal(expectedStatus, stored.Status);
            Assert.Equal(run.CreatorId, stored.CreatorId);
            Assert.Equal(1, await db.BlissMatches.AsNoTracking().CountAsync(x => x.CreatorId == run.CreatorId
                && x.AdvertiserOpportunityId == Phase2DataSeeder.OpportunityPhId));
            Assert.Equal(1, await db.Creators.AsNoTracking().CountAsync(x => x.Id == run.CreatorId));
        }
    }
}
