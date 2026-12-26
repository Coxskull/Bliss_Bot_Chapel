using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bliss.Api.Contracts;
using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Bliss.Domain.Common;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

// Chapel TEST acceptance (#575 8088156027): a NEW SYNTHETIC_FIXTURE ACTIVE opportunity makes matching testable without
// touching any existing (draft) opportunity, and the result is never verifiable or sendable.
public sealed class SyntheticOpportunityFixtureTests : IClassFixture<BlissApiFactory>
{
    private const string Route = "/api/advertiser-opportunities/synthetic-fixtures";
    private readonly BlissApiFactory _factory;
    public SyntheticOpportunityFixtureTests(BlissApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Creates_one_synthetic_active_opportunity_then_a_match_forms_against_it_without_touching_drafts()
    {
        int draftsBefore;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            await new Phase1DataSeeder(db).SeedAsync();
            await new Phase2DataSeeder(db).SeedAsync();
            draftsBefore = await db.AdvertiserOpportunities.CountAsync(x => x.Status == EntityStatuses.Draft);
        }
        var client = _factory.CreateClient();
        var key = Guid.NewGuid();
        var request = new SyntheticOpportunityFixtureRequest(key, Phase2DataSeeder.Advertiser2Id, "TEST Madrid cafe opportunity",
            "Food and beverage", "PH", "English");

        var created = await client.PostAsJsonAsync(Route, request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(key, body.GetProperty("opportunityId").GetGuid());
        Assert.Equal("ACTIVE", body.GetProperty("status").GetString());
        Assert.Equal("SYNTHETIC_FIXTURE", body.GetProperty("authorityStatus").GetString());
        Assert.False(body.GetProperty("isReplay").GetBoolean());
        Assert.False(body.GetProperty("verifiable").GetBoolean());
        Assert.Equal("NOT_SENT", body.GetProperty("delivery").GetString());

        // Replay is idempotent; the same key with a different name conflicts; a non-TEST name or unknown advertiser is refused.
        var replay = JsonDocument.Parse(await (await client.PostAsJsonAsync(Route, request)).Content.ReadAsStringAsync()).RootElement;
        Assert.True(replay.GetProperty("isReplay").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Route, request with { Name = "TEST another" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Route, request with { RequestKey = Guid.NewGuid(), Name = "Real cafe" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Route, request with { RequestKey = Guid.NewGuid(), MarketCountryCode = "ph" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Route, request with { RequestKey = Guid.NewGuid(), AdvertiserId = Guid.NewGuid() })).StatusCode);

        // The staff console lists it as ACTIVE, so the Chapel selector can offer it.
        Assert.Contains(key.ToString(), await client.GetStringAsync("/api/advertiser-opportunities"));

        // A match forms and is evaluated against it; the opportunity-status check passes.
        var formation = new MatchFormationRequest("SyntheticFixture", $"fixture-match-{key:N}", Phase2DataSeeder.BrazilCreatorId,
            key, Phase2DataSeeder.RuleVersion2Id, true);
        var formed = await client.PostAsJsonAsync("/api/bliss/matches", formation);
        Assert.Equal(HttpStatusCode.Created, formed.StatusCode);
        var match = (await formed.Content.ReadFromJsonAsync<MatchFormationResultDto>())!;
        Assert.NotEqual("CREATED", match.MatchStatus);
        Assert.DoesNotContain("OPPORTUNITY_INACTIVE", await client.GetStringAsync($"/api/bliss/matches/{match.BlissMatchId}/evaluation-runs"));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            Assert.Equal(draftsBefore, await db.AdvertiserOpportunities.CountAsync(x => x.Status == EntityStatuses.Draft));
            var stored = await db.AdvertiserOpportunities.AsNoTracking().Include(x => x.AdvertiserProgram).SingleAsync(x => x.Id == key);
            Assert.Equal(RecordAuthorityStatuses.SyntheticFixture, stored.AuthorityStatus);
            Assert.Equal(SyntheticOpportunityFixturesController.ProgramMarker, stored.AdvertiserProgram.ExternalProgramId);
            Assert.Equal("alpha-test-" + key.ToString("N"), stored.ExternalOpportunityId);
            Assert.Equal(1, await db.AdvertiserOpportunities.CountAsync(x => x.Id == key));
        }
    }

    [Fact]
    public void Gate_lists_the_fixture_route_only_as_an_exact_staff_console_write()
    {
        Assert.True(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", Route));
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("GET", Route));
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", Route + "/x"));
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", Route.ToUpperInvariant()));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(Route)));
    }
}
