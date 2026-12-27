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

    // Production Factory (createProductionResearchLeadsReader): v2 plus a top-level classification block.
    private static GeminiFactoryInspectionReads.Observation ProductionSource(object? classification = null, string schema = "alpha.research-leads/v2")
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            schema, generatedAt = "2026-12-05T03:59:00Z", market = "PH",
            leads = new[] { new { discovery_id = Discovery, review_id = Review, market = "PH", industry = "HOTEL",
                contact_stage = "NOT_CONTACTED", contact_data = "COMPLETE", verification = "VERIFIED",
                classification = "RESEARCH_LEAD", observed_at_utc = "2026-12-05T03:00:00Z", duplicate_of = (string?)null } },
            summary = new { matched = 1, listed = 1, truncated = false, byMarket = new { PH = 1 }, byIndustry = new { HOTEL = 1 }, distinctBusinesses = 1 },
            consent = "NONE_RESEARCH_LEADS_ONLY", outreachAuthorized = false,
            classification = classification ?? Production()
        });
        return new("factory", "research_leads/PH", Now, "OK", null, data, "factory://research-leads", new string('a', 64));
    }

    private static object Production(string mode = "PRODUCTION", string[]? admitted = null, object? excluded = null, bool truncated = false, bool retained = true) =>
        new { mode, basis = "discovery_source", admitted = admitted ?? new[] { "dataforseo_google_maps" },
            excludedBySource = excluded ?? new { dataforseo_google_organic = 3 }, sourceListTruncated = truncated, historicalRecordsRetained = retained };

    [Fact]
    public void Production_classified_snapshot_is_accepted_and_names_admitted_sources()
    {
        var observation = GeminiInspectionTools.SummarizeResearch(ProductionSource(), "PH", Now);
        Assert.Equal("OK", observation.Status);
        Assert.Equal(1, observation.Data!["verified_research_leads"]!.GetValue<int>());
        Assert.Equal(1, observation.Data["distinct_businesses"]!.GetValue<int>());
        Assert.Equal("dataforseo_google_maps", Assert.Single(observation.Data["admitted_sources"]!.AsArray())!.GetValue<string>());
        Assert.Null(GeminiInspectionTools.SummarizeResearch(Source(), "PH", Now).Data!["admitted_sources"]);
        var empty = GeminiInspectionTools.SummarizeResearch(EmptyProductionSource(), "PH", Now);
        Assert.Equal("OK", empty.Status);
        Assert.Equal(0, empty.Data!["verified_research_leads"]!.GetValue<int>());
        Assert.Empty(empty.Data["admitted_sources"]!.AsArray());
    }

    // No admitted source: the producer lists no rows, so the only consistent snapshot is empty.
    private static GeminiFactoryInspectionReads.Observation EmptyProductionSource()
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            schema = "alpha.research-leads/v2", generatedAt = "2026-12-05T03:59:00Z", market = "PH",
            leads = Array.Empty<object>(),
            summary = new { matched = 0, listed = 0, truncated = false, byMarket = new { }, byIndustry = new { }, distinctBusinesses = 0 },
            consent = "NONE_RESEARCH_LEADS_ONLY", outreachAuthorized = false,
            classification = Production(admitted: [], excluded: new { dataforseo_google_maps = 2 })
        });
        return new("factory", "research_leads/PH", Now, "OK", null, data, "factory://research-leads", new string('a', 64));
    }

    [Fact]
    public void Production_classification_inconsistencies_are_refused()
    {
        // Nothing admitted but a lead matched: the producer cannot emit this.
        Assert.Equal("ERROR", GeminiInspectionTools.SummarizeResearch(
            ProductionSource(Production(admitted: [], excluded: new { })), "PH", Now).Status);
        // A repeated excluded-source key (raw JSON, since anonymous types cannot repeat a name).
        var good = ProductionSource().Data!.Value.GetRawText();
        var repeated = good.Replace("\"excludedBySource\":{\"dataforseo_google_organic\":3}",
            "\"excludedBySource\":{\"dataforseo_google_organic\":3,\"dataforseo_google_organic\":1}");
        Assert.NotEqual(good, repeated);
        var data = JsonDocument.Parse(repeated).RootElement.Clone();
        Assert.Equal("ERROR", GeminiInspectionTools.SummarizeResearch(ProductionSource() with { Data = data }, "PH", Now).Status);
    }

    [Fact]
    public void Production_classification_deviations_are_refused()
    {
        string Status(object c, string schema = "alpha.research-leads/v2") =>
            GeminiInspectionTools.SummarizeResearch(ProductionSource(c, schema), "PH", Now).Status;
        Assert.Equal("ERROR", Status(Production(), "alpha.research-leads/v1"));
        Assert.Equal("ERROR", Status(Production(mode: "STAGING")));
        Assert.Equal("ERROR", Status(Production(truncated: true)));
        Assert.Equal("ERROR", Status(Production(retained: false)));
        Assert.Equal("ERROR", Status(Production(admitted: ["overture_maps"])));
        Assert.Equal("ERROR", Status(Production(admitted: ["dataforseo_google_maps", "dataforseo_google_maps"])));
        Assert.Equal("ERROR", Status(Production(excluded: new { dataforseo_google_maps = 1 })));
        Assert.Equal("ERROR", Status(Production(excluded: new { dataforseo_google_organic = 0 })));
        Assert.Equal("ERROR", Status(new { mode = "PRODUCTION", basis = "discovery_source", admitted = new string[0],
            excludedBySource = new { }, sourceListTruncated = false, historicalRecordsRetained = true, extra = 1 }));
        Assert.Equal("ERROR", Status("PRODUCTION"));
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
