using System.Text;
using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-019 Task 3: the Factory alpha.market-intelligence/v1 contract, read through the existing signed
// engineering-inspection envelope. The fixtures are byte-exact output of the Factory's own
// createEngineeringInspection + inspectMarketIntelligence (railway-factory-staging @ 1a7dca6).
public sealed class CreatorMarketMapTests
{
    private const string FactoryPh = """{"schema":"alpha.engineering-inspection/v1","tool":"market_intelligence","source":"factory","resource":{"market":"PH"},"observed_at_utc":"2026-12-06T10:00:00.000Z","status":"OK","reason":null,"data":{"schema":"alpha.market-intelligence/v1","market":"PH","basis":"HELD_LISTING_FIELDS_ONLY","verification":"HEURISTIC_NOT_VERIFIED","outreachAuthorized":false,"complete":true,"listings_total":5,"markets_total":1,"markets_truncated":false,"markets":[{"market":"Manila, Philippines","country_code":"PH","listings":5,"verified":2,"unreviewed":3,"phones":4,"phone_native":3,"phone_foreign":1,"phone_unknown":0,"websites":2,"own_websites":2,"website_native":0,"multi_location_listings":2}],"big_fish_candidates_total":1,"big_fish_candidates_truncated":false,"big_fish_candidates":[{"listings":3,"markets":2,"cross_market":true,"complete":true,"country_codes":["ID","PH"],"listings_in_scope":2,"verified_in_scope":1,"discovery_ids":["00000000-0000-4000-8000-000000000004","00000000-0000-4000-8000-000000000005"],"discovery_ids_truncated":false}]},"evidence_reference":"factory://market-intelligence","evidence_sha256":"30af956fba5ad4071708edbe85edcf4ea010e41d114ed689ee45dd9bcb8f017b"}""";
    private const string FactoryRo = """{"schema":"alpha.engineering-inspection/v1","tool":"market_intelligence","source":"factory","resource":{"market":"RO"},"observed_at_utc":"2026-12-06T10:00:00.000Z","status":"OK","reason":null,"data":{"schema":"alpha.market-intelligence/v1","market":"RO","basis":"HELD_LISTING_FIELDS_ONLY","verification":"HEURISTIC_NOT_VERIFIED","outreachAuthorized":false,"complete":true,"listings_total":0,"markets_total":0,"markets_truncated":false,"markets":[],"big_fish_candidates_total":0,"big_fish_candidates_truncated":false,"big_fish_candidates":[]},"evidence_reference":"factory://market-intelligence","evidence_sha256":"b1f7625bf93716e8332888c52844503a5f1904d9536a0a4b254586888dfd5053"}""";

    private static GeminiFactoryInspectionReads.Observation Read(string envelope, string market) =>
        GeminiFactoryInspectionReads.Parse(Encoding.UTF8.GetBytes(envelope), "market_intelligence", "factory",
            new Dictionary<string, string> { { "market", market } });
    private static JsonElement Data(string envelope) => JsonDocument.Parse(envelope).RootElement.GetProperty("data").Clone();
    private static JsonElement Mutate(string envelope, string from, string to)
    {
        var raw = Data(envelope).GetRawText();
        Assert.Contains(from, raw);
        return JsonDocument.Parse(raw.Replace(from, to)).RootElement.Clone();
    }

    [Fact]
    public void Factory_envelope_verifies_and_parses_to_aggregates_without_identifiers()
    {
        var read = Read(FactoryPh, "PH");
        Assert.Equal("OK", read.Status);
        Assert.Equal("30af956fba5ad4071708edbe85edcf4ea010e41d114ed689ee45dd9bcb8f017b", read.EvidenceSha256);
        var d = CreatorMarketMap.ParseDemand(read.Data!.Value, "PH")!;
        Assert.Equal((5, 2, 3, 3, 1, 0, 2, 0, 2, 1), (d.Listings, d.Verified, d.Unreviewed, d.PhoneNative, d.PhoneForeign, d.PhoneUnknown,
            d.OwnWebsites, d.WebsiteNative, d.MultiLocationListings, d.CityMarkets));
        Assert.True(d.MarketsComplete); Assert.True(d.Complete);
        Assert.Equal((1, 1, false), (d.BigFishCandidates, d.BigFishCrossMarketListed, d.BigFishTruncated));
        // The demand record carries no discovery identifiers.
        Assert.DoesNotContain("00000000-0000-4000-8000", JsonSerializer.Serialize(d));

        var ro = CreatorMarketMap.ParseDemand(Read(FactoryRo, "RO").Data!.Value, "RO")!;
        Assert.Equal((0, 0, 0, 0), (ro.Listings, ro.Verified, ro.CityMarkets, ro.BigFishCandidates ?? -1));
        Assert.True(ro.MarketsComplete);
        // Tampered bytes or a different market binding never verify.
        Assert.Equal("ERROR", Read(FactoryPh.Replace("\"listings\":5", "\"listings\":6"), "PH").Status);
        Assert.Equal("ERROR", Read(FactoryPh, "RO").Status);
    }

    [Fact]
    public void Malformed_or_inconsistent_market_intelligence_is_refused_not_partially_reported()
    {
        Assert.Null(CreatorMarketMap.ParseDemand(Data(FactoryPh), "RO"));
        Assert.Null(CreatorMarketMap.ParseDemand(Data(FactoryPh), "ES"));   // not a Bliss market
        foreach (var (from, to) in new[]
        {
            ("\"schema\":\"alpha.market-intelligence/v1\"", "\"schema\":\"alpha.market-intelligence/v2\""),
            ("\"verification\":\"HEURISTIC_NOT_VERIFIED\"", "\"verification\":\"VERIFIED\""),
            ("\"basis\":\"HELD_LISTING_FIELDS_ONLY\"", "\"basis\":\"OTHER\""),
            ("\"outreachAuthorized\":false", "\"outreachAuthorized\":true"),
            ("\"country_code\":\"PH\"", "\"country_code\":\"ID\""),
            ("\"phone_unknown\":0", "\"phone_unknown\":1"),
            ("\"listings_total\":5", "\"listings_total\":6"),
            ("\"markets_total\":1", "\"markets_total\":2"),
            ("\"listings_total\":5", "\"listings_total\":null"),
            ("\"big_fish_candidates_total\":1", "\"big_fish_candidates_total\":2"),
            ("\"big_fish_candidates_total\":1", "\"big_fish_candidates_total\":null"),
            ("\"cross_market\":true", "\"cross_market\":false"),
            ("\"verified\":2", "\"verified\":4"),
            ("\"own_websites\":2", "\"own_websites\":3"),
            ("\"complete\":true,\"listings_total\"", "\"complete\":true,\"extra\":1,\"listings_total\""),
        })
            Assert.Null(CreatorMarketMap.ParseDemand(Mutate(FactoryPh, from, to), "PH"));
        // An incomplete observation is reported incomplete: unknown Big Fish total, never stated as complete.
        var incomplete = Mutate(FactoryPh, "\"complete\":true,\"listings_total\"", "\"complete\":false,\"listings_total\"").GetRawText()
            .Replace("\"big_fish_candidates_total\":1,\"big_fish_candidates_truncated\":false",
                "\"big_fish_candidates_total\":null,\"big_fish_candidates_truncated\":true");
        var partial = CreatorMarketMap.ParseDemand(JsonDocument.Parse(incomplete).RootElement, "PH")!;
        Assert.False(partial.Complete); Assert.Null(partial.BigFishCandidates); Assert.True(partial.BigFishTruncated);
        // Markets beyond the Factory bound: observed sums are a lower bound, not exact.
        var capped = CreatorMarketMap.ParseDemand(Mutate(FactoryPh, "\"markets_truncated\":false", "\"markets_truncated\":true"), "PH")!;
        Assert.False(capped.MarketsComplete); Assert.False(capped.Complete);
    }

    [Fact]
    public void Declared_language_is_labelled_never_inferred_and_coverage_keeps_unknown()
    {
        Assert.Equal("UNKNOWN", CreatorMarketMap.NormalizeLanguage(null));
        Assert.Equal("UNKNOWN", CreatorMarketMap.NormalizeLanguage("  "));
        Assert.Equal("fil-ph", CreatorMarketMap.NormalizeLanguage(" FIL-PH "));
        Assert.Null(CreatorMarketMap.IsMarketLanguage("PH", "UNKNOWN"));
        Assert.True(CreatorMarketMap.IsMarketLanguage("PH", "fil-ph"));
        Assert.True(CreatorMarketMap.IsMarketLanguage("CO", "es-419"));
        Assert.False(CreatorMarketMap.IsMarketLanguage("RO", "es"));
        Assert.False(CreatorMarketMap.IsMarketLanguage("ID", "en"));

        var d = CreatorMarketMap.ParseDemand(Data(FactoryPh), "PH")!;
        var none = CreatorMarketMap.ParseDemand(Data(FactoryRo), "RO")!;
        CreatorMarketMap.Supply S(int creators, bool truncated = false) => new(creators, creators,
            creators == 0 ? [] : [new("fil", creators, creators, true), new("UNKNOWN", 0, 0, null)], truncated);
        Assert.Equal("UNKNOWN", CreatorMarketMap.Coverage(null, S(1)));
        Assert.Equal("UNKNOWN", CreatorMarketMap.Coverage(d, null));
        Assert.Equal("VERIFIED_RESEARCH_DEMAND_AND_DECLARED_SUPPLY", CreatorMarketMap.Coverage(d, S(2)));
        Assert.Equal("VERIFIED_RESEARCH_DEMAND_WITHOUT_DECLARED_SUPPLY", CreatorMarketMap.Coverage(d, S(0)));
        Assert.Equal("DECLARED_SUPPLY_WITHOUT_VERIFIED_RESEARCH_DEMAND", CreatorMarketMap.Coverage(none, S(1)));
        Assert.Equal("NO_OBSERVED_SIGNAL", CreatorMarketMap.Coverage(none, S(0)));
        // No verified demand observed in a capped read is unknown, not absent.
        Assert.Equal("UNKNOWN", CreatorMarketMap.Coverage(none with { MarketsComplete = false }, S(1)));
        Assert.Equal(2, CreatorMarketMap.LocalLanguageCreators(S(2)));
        Assert.Null(CreatorMarketMap.LocalLanguageCreators(S(2, truncated: true)));
    }

    [Fact]
    public void Creator_market_map_route_is_exact_staff_get_only()
    {
        const string path = "/api/internal/commercial-opportunities/creator-market-map";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path + "/x"), staffCreativePreparationEnabled: true));
    }
}
