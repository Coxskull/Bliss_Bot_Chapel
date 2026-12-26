using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bliss.Api.Contracts;
using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Bliss.Domain.Common;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

// Chapel TEST acceptance (#575 8088156027, review 8088470877): a NEW SYNTHETIC_FIXTURE ACTIVE opportunity, only under an
// owner-designated synthetic advertiser, makes matching testable without touching any existing (draft) opportunity.
public sealed class SyntheticOpportunityFixtureTests : IClassFixture<BlissApiFactory>
{
    private const string Route = "/api/advertiser-opportunities/synthetic-fixtures";
    private readonly BlissApiFactory _factory;
    public SyntheticOpportunityFixtureTests(BlissApiFactory factory) => _factory = factory;

    private WebApplicationFactory<Program> Designated(params Guid[] advertisers) => _factory.WithWebHostBuilder(builder =>
    {
        for (var i = 0; i < advertisers.Length; i++)
            builder.UseSetting(SyntheticOpportunityFixturesController.AdvertiserIdsKey + ":" + i, advertisers[i].ToString());
    });

    private static async Task Seed(WebApplicationFactory<Program> app)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
        await new Phase1DataSeeder(db).SeedAsync();
        await new Phase2DataSeeder(db).SeedAsync();
    }

    [Fact]
    public async Task Creates_one_synthetic_active_opportunity_then_a_match_forms_against_it_without_touching_drafts()
    {
        await using var app = Designated(Phase2DataSeeder.Advertiser2Id);
        await Seed(app);
        int draftsBefore, verifiedBefore;
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            draftsBefore = await db.AdvertiserOpportunities.CountAsync(x => x.Status == EntityStatuses.Draft);
            verifiedBefore = await db.AdvertiserOpportunities.CountAsync(x => x.AuthorityStatus != RecordAuthorityStatuses.SyntheticFixture);
        }
        var client = app.CreateClient();
        var kpisBefore = Kpis(await client.GetStringAsync("/api/operations/metrics"));
        Assert.DoesNotContain("absent", kpisBefore);
        var key = Guid.NewGuid();
        var request = new SyntheticOpportunityFixtureRequest(key, Phase2DataSeeder.Advertiser2Id, "TEST Manila cafe opportunity",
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
        Assert.Equal("NONE", body.GetProperty("payment").GetString());

        // Replay is idempotent on every normalized input; any differing input on the same key conflicts.
        var replay = JsonDocument.Parse(await (await client.PostAsJsonAsync(Route, request with { Name = "  TEST Manila cafe opportunity " }))
            .Content.ReadAsStringAsync()).RootElement;
        Assert.True(replay.GetProperty("isReplay").GetBoolean());
        foreach (var changed in new[] { request with { Name = "TEST another" }, request with { Category = "Retail" },
                     request with { MarketCountryCode = "BR" }, request with { Language = "Tagalog" }, request with { Category = null } })
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Route, changed)).StatusCode);

        // A match forms and is evaluated against it; the opportunity-status check passes.
        var formation = new MatchFormationRequest("SyntheticFixture", $"fixture-match-{key:N}", Phase2DataSeeder.BrazilCreatorId,
            key, Phase2DataSeeder.RuleVersion2Id, true);
        var formed = await client.PostAsJsonAsync("/api/bliss/matches", formation);
        Assert.Equal(HttpStatusCode.Created, formed.StatusCode);
        var match = (await formed.Content.ReadFromJsonAsync<MatchFormationResultDto>())!;
        Assert.NotEqual("CREATED", match.MatchStatus);
        Assert.DoesNotContain(EligibilityReasonCodes.OpportunityInactive, await client.GetStringAsync($"/api/bliss/matches/{match.BlissMatchId}/evaluation-runs"));

        // Human review on the synthetic match follows the normal rules: a REVIEW_REQUIRED match is approved by an operator,
        // any other status cannot be approved. Nothing is sent or charged either way.
        var review = new MatchReviewRequest("SyntheticFixture", $"fixture-review-{key:N}", match.BlissMatchId, "FIXTURE_OPERATOR", "APPROVE",
            "Synthetic TEST fixture review.");
        var reviewed = await client.PostAsJsonAsync("/api/match-review-decisions", review);
        if (match.MatchStatus == "REVIEW_REQUIRED")
        {
            Assert.Equal(HttpStatusCode.Created, reviewed.StatusCode);
            Assert.Equal("APPROVED", (await reviewed.Content.ReadFromJsonAsync<MatchReviewResultDto>())!.ResultingMatchStatus);
        }
        else Assert.Equal(HttpStatusCode.BadRequest, reviewed.StatusCode);

        // Marketplace KPIs (advertisers, creators, slots, revenue rows) are unchanged by the fixture, its match and its review.
        Assert.Equal(kpisBefore, Kpis(await client.GetStringAsync("/api/operations/metrics")));

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            Assert.Equal(draftsBefore, await db.AdvertiserOpportunities.CountAsync(x => x.Status == EntityStatuses.Draft));
            Assert.Equal(verifiedBefore, await db.AdvertiserOpportunities.CountAsync(x => x.AuthorityStatus != RecordAuthorityStatuses.SyntheticFixture));
            var stored = await db.AdvertiserOpportunities.AsNoTracking().Include(x => x.AdvertiserProgram).SingleAsync(x => x.Id == key);
            Assert.Equal(RecordAuthorityStatuses.SyntheticFixture, stored.AuthorityStatus);
            Assert.Equal(SyntheticOpportunityFixturesController.ProgramMarker, stored.AdvertiserProgram.ExternalProgramId);
            Assert.Equal("alpha-test-" + key.ToString("N"), stored.ExternalOpportunityId);
            Assert.Equal(1, await db.AdvertiserOpportunities.CountAsync(x => x.Id == key));
        }
    }

    private static string Kpis(string metrics)
    {
        var root = JsonDocument.Parse(metrics).RootElement;
        return string.Join('|', new[] { "advertiserCount", "creatorCount", "slotCount", "revenueRowCount" }
            .Select(name => root.TryGetProperty(name, out var v) ? v.ToString() : "absent"));
    }

    [Fact]
    public async Task Real_or_undesignated_advertisers_and_cross_advertiser_key_reuse_are_refused()
    {
        // Nothing designated (the default): every request is refused, even for an existing advertiser.
        await using (var none = Designated())
        {
            await Seed(none);
            var c = none.CreateClient();
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync(Route, new SyntheticOpportunityFixtureRequest(Guid.NewGuid(),
                Phase2DataSeeder.Advertiser2Id, "TEST cafe", null, null, null))).StatusCode);
        }

        await using var app = Designated(Phase2DataSeeder.Advertiser2Id);
        await Seed(app);
        var client = app.CreateClient();
        Guid realAdvertiser;
        using (var scope = app.Services.CreateScope())
            realAdvertiser = await scope.ServiceProvider.GetRequiredService<BlissDbContext>().Advertisers
                .Where(x => x.Id != Phase2DataSeeder.Advertiser2Id).Select(x => x.Id).FirstAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Route, new SyntheticOpportunityFixtureRequest(Guid.NewGuid(),
            realAdvertiser, "TEST cafe", null, null, null))).StatusCode);
        // The key of an existing (real seeded) opportunity is never reused, under any advertiser.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Route, new SyntheticOpportunityFixtureRequest(
            Phase2DataSeeder.OpportunityPhId, Phase2DataSeeder.Advertiser2Id, "TEST cafe", null, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Route, new SyntheticOpportunityFixtureRequest(Guid.NewGuid(),
            Phase2DataSeeder.Advertiser2Id, "Real cafe", null, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Route, new SyntheticOpportunityFixtureRequest(Guid.NewGuid(),
            Phase2DataSeeder.Advertiser2Id, "TEST cafe", null, "ph", null))).StatusCode);
    }

    [Fact]
    public async Task With_authentication_on_unapproved_identities_are_refused()
    {
        await using var baseFactory = new OidcSecurityApiFactory();
        await using var app = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Authentication:SupabaseEnabled", "true");
            builder.UseSetting("Authentication:StaffCreativeReadinessRequested", "true");
            builder.UseSetting(SyntheticOpportunityFixturesController.AdvertiserIdsKey + ":0", Phase2DataSeeder.Advertiser2Id.ToString());
        });
        HttpClient Client(string? role, string name, Guid? advertiserScope = null)
        {
            var c = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://app.alphacreativecontent.com"), HandleCookies = true });
            if (role is not null)
            {
                c.DefaultRequestHeaders.Add("X-Test-Name", name);
                if (role.Length > 0) c.DefaultRequestHeaders.Add("X-Test-Roles", role);
                if (advertiserScope is Guid id) c.DefaultRequestHeaders.Add("X-Test-Advertiser-Id", id.ToString());
            }
            return c;
        }
        async Task<HttpStatusCode> Post(HttpClient c)
        {
            var csrf = (await c.GetFromJsonAsync<SessionResponse>("/api/auth/session"))?.CsrfToken;
            using var message = new HttpRequestMessage(HttpMethod.Post, Route)
            {
                Content = JsonContent.Create(new SyntheticOpportunityFixtureRequest(Guid.NewGuid(), Phase2DataSeeder.Advertiser2Id, "TEST cafe", null, null, null))
            };
            if (csrf is not null) message.Headers.Add("X-CSRF-TOKEN", csrf);
            return (await c.SendAsync(message)).StatusCode;
        }
        using var anonymous = Client(null, "");
        Assert.True(await Post(anonymous) is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
        // Without approved, issuer-bound staff subjects (StaffCreativeReadinessController.IsStaff) nobody passes, including a
        // plain operator role: the identity check fails closed before any advertiser or database read.
        foreach (var refused in new[] { Client("", "Signed-in user"), Client("bliss.viewer", "Viewer"), Client("bliss.reviewer", "Reviewer"),
                     Client("bliss.advertiser", "Customer", Guid.NewGuid()), Client("bliss.operator", "Scoped operator", Guid.NewGuid()),
                     Client("bliss.operator", "Operator") })
            Assert.Equal(HttpStatusCode.Forbidden, await Post(refused));
    }

    [Fact]
    public void Gate_lists_the_fixture_route_only_as_an_exact_staff_console_write()
    {
        Assert.True(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", Route));
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("GET", Route));
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", Route + "/x"));
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", Route.ToUpperInvariant()));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(Route)));
        var empty = new ConfigurationBuilder().Build();
        Assert.Empty(SyntheticOpportunityFixturesController.DesignatedAdvertisers(empty));
    }
}
