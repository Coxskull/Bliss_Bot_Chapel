using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class GeminiCommercialResearchTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T04:00:00Z");
    private const string Discovery = "11111111-1111-4111-8111-111111111111";
    private const string Review = "22222222-2222-4222-8222-222222222222";

    private static GeminiFactoryInspectionReads.Observation Source(string generated = "2026-12-05T03:59:00Z", bool outreach = false)
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            schema = "alpha.research-leads/v1", generatedAt = generated, market = "PH",
            leads = new[] { new { discovery_id = Discovery, review_id = Review, market = "PH", industry = "HOTEL",
                contact_stage = "NOT_CONTACTED", contact_data = "COMPLETE", verification = "VERIFIED",
                classification = "RESEARCH_LEAD", observed_at_utc = "2026-12-05T03:00:00Z" } },
            summary = new { matched = 1, listed = 1, truncated = false, byMarket = new { PH = 1 }, byIndustry = new { HOTEL = 1 } },
            consent = "NONE_RESEARCH_LEADS_ONLY", outreachAuthorized = outreach
        });
        return new("factory", "research_leads/PH", Now, "OK", null, data, "factory://research-leads", new string('a', 64));
    }

    [Fact]
    public void Summary_contains_only_aggregates_and_provenance()
    {
        var observation = GeminiInspectionTools.SummarizeResearch(Source(), "PH", Now);
        Assert.Equal("OK", observation.Status);
        Assert.Equal(1, observation.Data!["verified_research_leads"]!.GetValue<int>());
        Assert.Equal(1, observation.Data["by_industry"]!["HOTEL"]!.GetValue<int>());
        Assert.False(observation.Data["outreach_authorized"]!.GetValue<bool>());
        Assert.Equal(new string('a', 64), observation.Data["source_evidence_sha256"]!.GetValue<string>());
        Assert.DoesNotContain(Discovery, observation.Data.ToJsonString());
        Assert.DoesNotContain(Review, observation.Data.ToJsonString());
        Assert.NotEqual(new string('a', 64), observation.EvidenceSha256);
        Assert.Equal("ERROR", GeminiInspectionTools.SummarizeResearch(Source(outreach: true), "PH", Now).Status);
        Assert.Equal("ERROR", GeminiInspectionTools.SummarizeResearch(Source("2026-12-05T03:00:00Z"), "PH", Now).Status);
        Assert.Equal("ERROR", GeminiInspectionTools.SummarizeResearch(Source(), "RO", Now).Status);
        var gap = GeminiInspectionTools.SummarizeResearch(Source() with { Status = "UNAVAILABLE", Data = null }, "PH", Now);
        Assert.Equal("UNAVAILABLE", gap.Status);
        Assert.Null(gap.Data);
    }

    [Fact]
    public async Task Registry_restricts_market_and_exact_arguments()
    {
        var calls = 0;
        var tools = new GeminiInspectionTools
        {
            CommercialResearchStatus = (market, _) =>
            {
                calls++;
                return Task.FromResult(GeminiInspectionTools.SummarizeResearch(Source(), market, Now));
            }
        };
        var name = GeminiInspectionTools.CommercialResearch;
        Assert.Equal("FORBIDDEN", (await tools.CallAsync(name, new JsonObject { ["market"] = "US" }, default)).Status);
        Assert.Equal("FORBIDDEN", (await tools.CallAsync(name, new JsonObject { ["market"] = "PH", ["contact"] = true }, default)).Status);
        Assert.Equal(0, calls);
        Assert.Equal("OK", (await tools.CallAsync(name, new JsonObject { ["market"] = "PH" }, default)).Status);
        Assert.Equal(1, calls);
        Assert.Equal("UNAVAILABLE", (await new GeminiInspectionTools().CallAsync(name, new JsonObject { ["market"] = "PH" }, default)).Status);
    }
}
