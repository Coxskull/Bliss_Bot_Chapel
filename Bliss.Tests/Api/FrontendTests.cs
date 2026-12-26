using System.Net;

namespace Bliss.Tests.Api;

public sealed class FrontendTests : IClassFixture<BlissApiFactory>
{
    private readonly BlissApiFactory _factory;

    public FrontendTests(BlissApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Root_serves_the_public_bliss_chapel_experience()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("agm-cinematic agm-app-home", body);
        Assert.Contains("For Advertisers", body);
        Assert.Contains("For Creators", body);
        Assert.Contains("Brands Meet Creators.", body);
        Assert.Contains("Ask Alpha", body);
        Assert.Contains("Written offers before any payment", body);
        Assert.Contains("This guide does not issue quotes, take payments or launch campaigns.", body);
        Assert.DoesNotContain("Unlimited Revisions", body);
        Assert.Contains("data-ask-alpha-widget", body);
        Assert.Contains("This is a scripted guide, not a live AI model", body);
        Assert.Contains("id=\"ask-alpha-input\"", body);
        Assert.Contains("id=\"ask-alpha-thread\"", body);
        Assert.Contains("wedding-planner.css", body);
        Assert.Contains("wedding-planner.js", body);
        Assert.DoesNotContain("Operations audit", body);
        Assert.DoesNotContain("Advertiser workspace and session ledger", body);
    }

    [Fact]
    public async Task Operations_route_preserves_the_internal_console()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/operations");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Operations audit", body);
        Assert.Contains("Creator directory", body);
        Assert.Contains("Form match", body);
        Assert.Contains("Review work queue", body);
        Assert.Contains("Placement work queue", body);
        Assert.Contains("Continue with SSO", body);
        Assert.Contains("Workspace status", body);
        Assert.Contains("Deployment posture", body);
        Assert.Contains("Last verification", body);
        Assert.Contains("Recent verifications", body);
        Assert.Contains("Wedding Planner", body);
        Assert.Contains("Advertiser planning and rate-intelligence handshake", body);
        Assert.Contains("Economics reference data", body);
        Assert.Contains("Phase 7 stages public research before it can become durable economics evidence", body);
        Assert.Contains("Generate explainable range", body);
        Assert.Contains("Create explicit draft quote", body);
        Assert.Contains("Record human decision or advertiser response", body);
        Assert.Contains("Rate recommendations", body);
        Assert.Contains("Commercial quotes", body);
        Assert.Contains("Illustrate configurable participant allocations", body);
        Assert.Contains("Compensation illustrations", body);
        Assert.Contains("NOT SETTLEMENT", body);
        Assert.Contains("Queue bounded research", body);
        Assert.Contains("Ask Economics for a rate range", body);
        Assert.Contains("Wedding Planner never invents prices", body);
        Assert.Contains("Stage n8n / AI candidate", body);
        Assert.Contains("Review staged candidate", body);
        Assert.Contains("Append placement economics", body);
        Assert.Contains("Append campaign performance", body);
        Assert.Contains("Placement actuals", body);
        Assert.Contains("Campaign performance", body);
        Assert.Contains("no automatic pricing feedback", body);
        Assert.Contains("AI research is never silent truth", body);
        Assert.Contains("Audience snapshots", body);
        Assert.Contains("Performance snapshots", body);
        Assert.Contains("Market profiles", body);
        Assert.Contains("Industry profiles", body);
        Assert.Contains("Inventory benchmarks", body);
        Assert.Contains("FX observations", body);
        Assert.Contains("Export ledger", body);
        Assert.Contains("Verify pack", body);
        Assert.Contains("app.js", body);
        var script = await (await client.GetAsync("/operations/app.js")).Content.ReadAsStringAsync();
        Assert.Contains("Export case file", script);
        Assert.Contains("/api/audit/export/matches/", script);
        Assert.Contains("/api/audit/export/creators/", script);
        Assert.Contains("/api/audit/export/campaigns/", script);
        Assert.Contains("X-Content-SHA256", script);
        Assert.Contains("sha256:", script);
        Assert.Contains("/api/audit/verify", script);
        Assert.Contains("data-verify-pack", script);
        Assert.Contains("lastVerification", script);
        Assert.Contains("recentVerifications", script);
        Assert.Contains("bliss-verify-", script);
        Assert.Contains("event.detail", script);
        Assert.Contains("/api/wedding-planner/workspaces", script);
        Assert.Contains("/economics/recommendations", script);
        Assert.Contains("Economics recommendation ready—not a quote", script);
        Assert.Contains("/api/economics/markets", script);
        Assert.Contains("/api/economics/pricing-models", script);
        Assert.Contains("/api/economics/observations", script);
        Assert.Contains("/api/economics/audience-snapshots", script);
        Assert.Contains("/api/economics/performance-snapshots", script);
        Assert.Contains("/api/economics/market-profiles", script);
        Assert.Contains("/api/economics/industry-profiles", script);
        Assert.Contains("/api/economics/inventory-benchmarks", script);
        Assert.Contains("/api/economics/exchange-rates", script);
        Assert.Contains("/api/economics/pricing-rule-versions", script);
        Assert.Contains("/api/economics/recommendations", script);
        Assert.Contains("/api/economics/quotes", script);
        Assert.Contains("/approvals", script);
        Assert.Contains("/outcomes", script);
        Assert.Contains("/api/economics/compensation-rule-versions", script);
        Assert.Contains("/api/economics/compensation-illustrations", script);
        Assert.Contains("/api/economics/research-runs", script);
        Assert.Contains("/api/economics/research-candidates/", script);
        Assert.Contains("/api/economics/historical-placements", script);
        Assert.Contains("/api/economics/campaign-performance", script);
        Assert.Contains("supersedesHistoricalPlacementEconomicsId:null", script);
        Assert.Contains("supersedesCampaignPerformanceEconomicsId:null", script);
        Assert.Contains("The browser never becomes the authority", body);
        Assert.DoesNotContain("TEST ENVIRONMENT", body);
        Assert.DoesNotContain("TEST_OPERATOR", body);
    }

    [Theory]
    [InlineData("/operations/app.css", "text/css")]
    [InlineData("/operations/app.js", "text/javascript")]
    [InlineData("/wedding-planner.css", "text/css")]
    [InlineData("/wedding-planner.js", "text/javascript")]
    public async Task Frontend_assets_are_served(string path, string mediaType)
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Content.Headers.ContentLength > 100);
        if (path == "/wedding-planner.css")
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("@import url(\"/alpha-brand-system.css\")", body);
            var shared = await client.GetAsync("/alpha-brand-system.css");
            Assert.Equal(HttpStatusCode.OK, shared.StatusCode);
            Assert.Contains("body.agm-cinematic", await shared.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Client_routes_fall_back_to_the_dashboard()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/operations/matches");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Match certificates", body);
    }

    [Fact]
    public async Task Financial_review_directory_url_never_falls_back_to_the_mission_control_shell()
    {
        var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var bare = await client.GetAsync("/operations/financial-review");
        Assert.True(bare.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found, bare.StatusCode.ToString());
        Assert.Equal("/operations/financial-review/", bare.Headers.Location?.OriginalString);

        // The built review app is copied in by the Dockerfile; without it the canonical URL is 404, not the console shell.
        var canonical = await client.GetAsync("/operations/financial-review/");
        var body = await canonical.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Match certificates", body);
        Assert.True(canonical.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, canonical.StatusCode.ToString());

        // Other client routes still fall back to the dashboard.
        Assert.Contains("Match certificates", await (await client.GetAsync("/operations/matches")).Content.ReadAsStringAsync());
    }
}
