using System.Net;
using System.Net.Http.Json;
using Bliss.Api.Contracts;
using Bliss.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

public sealed class Phase7CampaignPlacementApiTests : IClassFixture<BlissApiFactory>
{
    private static readonly Guid BrazilSlotId =
        Guid.Parse("99999999-9999-9999-9999-999999999997");
    private readonly BlissApiFactory _factory;

    public Phase7CampaignPlacementApiTests(BlissApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Post_then_replay_exposes_one_planned_binding()
    {
        await SeedAsync();
        var client = _factory.CreateClient();
        var request = Request($"api-binding-{Guid.NewGuid():N}");

        var queue = await client.GetStringAsync("/api/campaign-bindings/queue");
        Assert.Contains(Phase2DataSeeder.MatchBrazilApprovedId.ToString(), queue);

        var created = await client.PostAsJsonAsync("/api/campaign-placements", request);
        var first = await created.Content.ReadFromJsonAsync<CampaignPlacementResultDto>();
        var replayed = await client.PostAsJsonAsync("/api/campaign-placements", request);
        var replay = await replayed.Content.ReadFromJsonAsync<CampaignPlacementResultDto>();

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        Assert.NotNull(first);
        Assert.NotNull(replay);
        Assert.False(first!.IsReplay);
        Assert.True(replay!.IsReplay);
        Assert.Equal(first.RunId, replay.RunId);
        Assert.Equal(first.CampaignPlacementId, replay.CampaignPlacementId);
        Assert.Equal("PLANNED", first.Outcome);

        var detail = await client.GetAsync($"/api/campaign-placement-runs/{first.RunId}");
        var campaign = await client.GetStringAsync($"/api/campaigns/{Phase2DataSeeder.Campaign2Id}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Contains(first.BlissMatchId.ToString(), campaign);
        Assert.Contains("\"inputSnapshot\"", await detail.Content.ReadAsStringAsync());

        var after = await client.GetStringAsync("/api/campaign-bindings/queue");
        Assert.DoesNotContain(Phase2DataSeeder.MatchBrazilApprovedId.ToString(), after);
    }

    [Fact]
    public async Task A_conflicting_replay_returns_409_and_preserves_the_original()
    {
        await SeedAsync();
        var client = _factory.CreateClient();
        var request = Request($"api-conflict-{Guid.NewGuid():N}");
        var created = await client.PostAsJsonAsync("/api/campaign-placements", request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var first = await created.Content.ReadFromJsonAsync<CampaignPlacementResultDto>();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
        var runs = db.CampaignPlacementRuns.Count();
        var placements = db.CampaignPlacements.Count();

        var conflict = await client.PostAsJsonAsync("/api/campaign-placements", request with { CampaignId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("\"inventoryReserved\":false", await conflict.Content.ReadAsStringAsync());
        var replayed = await client.PostAsJsonAsync("/api/campaign-placements", request);
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        var replay = await replayed.Content.ReadFromJsonAsync<CampaignPlacementResultDto>();
        Assert.Equal(first!.RunId, replay!.RunId);
        Assert.True(replay.IsReplay);
        Assert.Equal(runs, db.CampaignPlacementRuns.Count());
        Assert.Equal(placements, db.CampaignPlacements.Count());
    }

    [Fact]
    public async Task Nonapproved_match_returns_bad_request()
    {
        await SeedAsync();
        var client = _factory.CreateClient();
        var request = Request($"api-invalid-{Guid.NewGuid():N}") with
        {
            BlissMatchId = Phase1DataSeeder.MatchAId
        };

        var response = await client.PostAsJsonAsync("/api/campaign-placements", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("APPROVED", await response.Content.ReadAsStringAsync());
    }

    // AGM-015 T04: a slot planned for one campaign answers 409 to another campaign; nothing is written.
    [Fact]
    public async Task A_second_campaign_on_a_planned_slot_gets_409_and_nothing_is_written()
    {
        await SeedAsync();
        var client = _factory.CreateClient();
        var first = await client.PostAsJsonAsync("/api/campaign-placements", Request($"api-first-{Guid.NewGuid():N}"));
        Assert.True(first.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK);
        Guid other;
        int runs;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            other = Guid.NewGuid();
            db.Campaigns.Add(new Bliss.Domain.Entities.Campaign { Id = other, AdvertiserOpportunityId = Phase2DataSeeder.OpportunityBrId,
                Name = "Synthetic other campaign", Status = "DRAFT", AuthorityStatus = "SYNTHETIC_FIXTURE", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            runs = db.CampaignPlacementRuns.Count();
        }
        var second = await client.PostAsJsonAsync("/api/campaign-placements", Request($"api-second-{Guid.NewGuid():N}") with { CampaignId = other });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("another campaign", await second.Content.ReadAsStringAsync());
        using (var scope = _factory.Services.CreateScope())
            Assert.Equal(runs, scope.ServiceProvider.GetRequiredService<BlissDbContext>().CampaignPlacementRuns.Count());
    }

    // AGM-015 T04: every production placement writer gets the hold-ledger guard from DI (the API controller and creative
    // handoff both resolve CampaignPlacementService from the container); it cannot be omitted by configuration.
    [Fact]
    public void Production_dependency_injection_always_wires_the_inventory_guard()
    {
        using var scope = _factory.Services.CreateScope();
        Assert.True(scope.ServiceProvider.GetRequiredService<CampaignPlacementService>().InventoryGuarded);
        Assert.IsType<Bliss.Api.Operations.PlacementInventoryGuard>(scope.ServiceProvider.GetRequiredService<IPlacementInventoryGuard>());
        var handoff = File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Bliss.Api", "Operations", "CreativeHandoffService.cs"));
        Assert.Contains("CampaignPlacementService placements", handoff);
        Assert.DoesNotContain("new CampaignPlacementService(", handoff);
    }

    private async Task SeedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
        await new Phase1DataSeeder(db).SeedAsync();
        await new Phase2DataSeeder(db).SeedAsync();
    }

    private static CampaignPlacementRequest Request(string key) => new(
        SourceSystem: "DashboardFixture",
        IdempotencyKey: key,
        OperatorLabel: "TEST_OPERATOR",
        BlissMatchId: Phase2DataSeeder.MatchBrazilApprovedId,
        CampaignId: Phase2DataSeeder.Campaign2Id,
        ContentItemId: Phase2DataSeeder.BrazilContentId,
        AdInventorySlotId: BrazilSlotId);
}
