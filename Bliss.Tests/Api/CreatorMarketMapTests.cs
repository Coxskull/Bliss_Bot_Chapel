using System.Text;
using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.Entities;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-019 Task 3: the Factory alpha.market-intelligence v1 (059) and v2 (064) contracts, read through the existing signed
// engineering-inspection envelope. Every fixture is byte-exact output of the Factory's own createEngineeringInspection +
// inspectMarketIntelligence: v1 at railway-factory-staging 1a7dca6 (byte-identical at Devin's #504 ba056cb), v2 at ba056cb,
// including an empty v2 answer and the historical (supported, not approved) RO market.
public sealed class CreatorMarketMapTests
{
    private const string V1Ph = """{"schema":"alpha.engineering-inspection/v1","tool":"market_intelligence","source":"factory","resource":{"market":"PH"},"observed_at_utc":"2026-12-06T10:00:00.000Z","status":"OK","reason":null,"data":{"schema":"alpha.market-intelligence/v1","market":"PH","basis":"HELD_LISTING_FIELDS_ONLY","verification":"HEURISTIC_NOT_VERIFIED","outreachAuthorized":false,"complete":true,"listings_total":5,"markets_total":1,"markets_truncated":false,"markets":[{"market":"Manila, Philippines","country_code":"PH","listings":5,"verified":2,"unreviewed":3,"phones":4,"phone_native":3,"phone_foreign":1,"phone_unknown":0,"websites":2,"own_websites":2,"website_native":0,"multi_location_listings":2}],"big_fish_candidates_total":1,"big_fish_candidates_truncated":false,"big_fish_candidates":[{"listings":3,"markets":2,"cross_market":true,"complete":true,"country_codes":["ID","PH"],"listings_in_scope":2,"verified_in_scope":1,"discovery_ids":["00000000-0000-4000-8000-000000000004","00000000-0000-4000-8000-000000000005"],"discovery_ids_truncated":false}]},"evidence_reference":"factory://market-intelligence","evidence_sha256":"30af956fba5ad4071708edbe85edcf4ea010e41d114ed689ee45dd9bcb8f017b"}""";
    private const string V1Ro = """{"schema":"alpha.engineering-inspection/v1","tool":"market_intelligence","source":"factory","resource":{"market":"RO"},"observed_at_utc":"2026-12-06T10:00:00.000Z","status":"OK","reason":null,"data":{"schema":"alpha.market-intelligence/v1","market":"RO","basis":"HELD_LISTING_FIELDS_ONLY","verification":"HEURISTIC_NOT_VERIFIED","outreachAuthorized":false,"complete":true,"listings_total":0,"markets_total":0,"markets_truncated":false,"markets":[],"big_fish_candidates_total":0,"big_fish_candidates_truncated":false,"big_fish_candidates":[]},"evidence_reference":"factory://market-intelligence","evidence_sha256":"b1f7625bf93716e8332888c52844503a5f1904d9536a0a4b254586888dfd5053"}""";
    private const string V2Ph = """{"schema":"alpha.engineering-inspection/v1","tool":"market_intelligence","source":"factory","resource":{"market":"PH"},"observed_at_utc":"2026-12-06T10:00:00.000Z","status":"OK","reason":null,"data":{"schema":"alpha.market-intelligence/v2","market":"PH","basis":"HELD_LISTING_FIELDS_ONLY","verification":"HEURISTIC_NOT_VERIFIED","outreachAuthorized":false,"language_evidence":"UNKNOWN","source_provenance":"STORED_RUN_LINEAGE_NOT_VERIFICATION","complete":true,"listings_total":5,"markets_total":1,"markets_truncated":false,"markets":[{"market":"Manila, Philippines","country_code":"PH","listings":5,"verified":2,"unreviewed":3,"phones":4,"phone_native":3,"phone_foreign":1,"phone_unknown":0,"websites":2,"own_websites":2,"website_native":0,"multi_location_listings":2,"heuristic_supported":true,"operationally_approved":true,"addresses":5,"address_city":3,"address_city_local":1,"address_country":2,"address_unattributed":1,"source_linked":3,"source_mismatched":1,"source_unlinked":1,"source_location_codes":1,"evidence_digests":4,"evidence_digest_invalid":1}],"big_fish_candidates_total":1,"big_fish_candidates_truncated":false,"big_fish_candidates":[{"listings":3,"markets":1,"cross_market":false,"complete":true,"phone_identities":2,"listings_without_phone":1,"grouping":"UNKNOWN","country_codes":["PH"],"listings_in_scope":3,"verified_in_scope":0,"discovery_ids":["00000000-0000-4000-8000-000000000004","00000000-0000-4000-8000-000000000005","00000000-0000-4000-8000-000000000006"],"discovery_ids_truncated":false}]},"evidence_reference":"factory://market-intelligence","evidence_sha256":"2665919fe8c27f73e8cfdb8ae46ac982f1520b3321e49d80ccee7c4522286946"}""";
    private const string V2Ro = """{"schema":"alpha.engineering-inspection/v1","tool":"market_intelligence","source":"factory","resource":{"market":"RO"},"observed_at_utc":"2026-12-06T10:00:00.000Z","status":"OK","reason":null,"data":{"schema":"alpha.market-intelligence/v2","market":"RO","basis":"HELD_LISTING_FIELDS_ONLY","verification":"HEURISTIC_NOT_VERIFIED","outreachAuthorized":false,"language_evidence":"UNKNOWN","source_provenance":"STORED_RUN_LINEAGE_NOT_VERIFICATION","complete":true,"listings_total":1,"markets_total":1,"markets_truncated":false,"markets":[{"market":"Bucharest, Romania","country_code":"RO","listings":1,"verified":0,"unreviewed":1,"phones":0,"phone_native":0,"phone_foreign":0,"phone_unknown":0,"websites":0,"own_websites":0,"website_native":0,"multi_location_listings":0,"heuristic_supported":true,"operationally_approved":false,"addresses":0,"address_city":0,"address_city_local":0,"address_country":0,"address_unattributed":0,"source_linked":1,"source_mismatched":0,"source_unlinked":0,"source_location_codes":1,"evidence_digests":1,"evidence_digest_invalid":0}],"big_fish_candidates_total":0,"big_fish_candidates_truncated":false,"big_fish_candidates":[]},"evidence_reference":"factory://market-intelligence","evidence_sha256":"66e481efd0a28a6c99b9b09c2bb09cef8571c844f847786eecf442109e104bd5"}""";
    private const string V2EmptyCo = """{"schema":"alpha.engineering-inspection/v1","tool":"market_intelligence","source":"factory","resource":{"market":"CO"},"observed_at_utc":"2026-12-06T10:00:00.000Z","status":"OK","reason":null,"data":{"schema":"alpha.market-intelligence/v2","market":"CO","basis":"HELD_LISTING_FIELDS_ONLY","verification":"HEURISTIC_NOT_VERIFIED","outreachAuthorized":false,"language_evidence":"UNKNOWN","source_provenance":"STORED_RUN_LINEAGE_NOT_VERIFICATION","complete":true,"listings_total":0,"markets_total":0,"markets_truncated":false,"markets":[],"big_fish_candidates_total":0,"big_fish_candidates_truncated":false,"big_fish_candidates":[]},"evidence_reference":"factory://market-intelligence","evidence_sha256":"17ea3654ac7e03183a742d3c255b3235233312d2f242347cdc5ec344fedbbc4d"}""";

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

    // AGM-015 T06: each Big Fish group is checked against the producer's exact contract; one inconsistent group refuses the read.
    [Fact]
    public void Big_fish_groups_must_match_the_producer_contract_and_cross_country_is_counted_apart_from_cross_city()
    {
        Assert.Equal(1, CreatorMarketMap.ParseDemand(Data(V1Ph), "PH")!.BigFishCrossCountryListed);   // ["ID","PH"]
        Assert.Equal(0, CreatorMarketMap.ParseDemand(Data(V2Ph), "PH")!.BigFishCrossCountryListed);   // ["PH"] only
        Assert.Equal("SHARED_WEBSITE_LISTING_CLUSTER_NOT_ENTERPRISE_OR_PURCHASING_INTENT", CreatorMarketMap.BigFishBasis);
        foreach (var (from, to) in new[]
        {
            ("\"listings_in_scope\":3", "\"listings_in_scope\":4"),                         // more in scope than in the group
            ("\"listings_in_scope\":3", "\"listings_in_scope\":0"),                         // a listed group has nothing in scope
            ("\"verified_in_scope\":0", "\"verified_in_scope\":4"),                         // more verified than in scope
            ("\"country_codes\":[\"PH\"]", "\"country_codes\":[\"RO\"]"),               // the requested market is absent
            ("\"country_codes\":[\"PH\"]", "\"country_codes\":[\"PH\",\"PH\"]"),     // duplicate country
            ("\"country_codes\":[\"PH\"]", "\"country_codes\":[\"ph\"]"),               // not a code
            ("\"country_codes\":[\"PH\"]", "\"country_codes\":null"),                     // complete group without codes
            ("\"discovery_ids_truncated\":false", "\"discovery_ids_truncated\":true"),     // every in-scope id is listed
            ("00000000-0000-4000-8000-000000000006", "00000000-0000-4000-8000-000000000005"), // duplicate id
            ("00000000-0000-4000-8000-000000000006", "not-a-uuid"),
            ("\"complete\":true,\"phone_identities\"", "\"complete\":false,\"phone_identities\""), // incomplete group in a complete read
        })
            Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V2Ph, from, to), "PH"));
        // v1: the cross-country group must name the requested market among sorted codes.
        Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V1Ph, "\"country_codes\":[\"ID\",\"PH\"]", "\"country_codes\":[\"PH\",\"ID\"]"), "PH"));
        Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V1Ph, "\"listings_in_scope\":2", "\"listings_in_scope\":1"), "PH")); // 2 ids listed, 1 in scope
    }

    [Fact]
    public void Unclassified_market_is_not_a_country_and_does_not_discard_valid_listing_evidence()
    {
        var unknown = CreatorMarketMap.ParseDemand(Mutate(V1Ph, "\"country_codes\":[\"ID\",\"PH\"]", "\"country_codes\":[\"PH\",\"UNCLASSIFIED\"]"), "PH");
        Assert.NotNull(unknown);
        Assert.Null(unknown!.BigFishCrossCountryListed);
        Assert.Equal(1, unknown.BigFishCrossMarketListed);
        Assert.Equal(1, unknown.BigFishCandidates);

        var raw = Data(V1Ph).GetRawText().Replace("\"listings\":3,\"markets\":2", "\"listings\":4,\"markets\":3")
            .Replace("\"country_codes\":[\"ID\",\"PH\"]", "\"country_codes\":[\"ID\",\"PH\",\"UNCLASSIFIED\"]");
        var known = CreatorMarketMap.ParseDemand(JsonDocument.Parse(raw).RootElement, "PH");
        Assert.NotNull(known);
        Assert.Equal(1, known!.BigFishCrossCountryListed);
        Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V1Ph, "\"country_codes\":[\"ID\",\"PH\"]", "\"country_codes\":[\"PH\",\"unclassified\"]"), "PH"));

        var rawV2 = Data(V2Ph).GetRawText().Replace("\"listings\":3,\"markets\":1,\"cross_market\":false", "\"listings\":4,\"markets\":2,\"cross_market\":true")
            .Replace("\"country_codes\":[\"PH\"]", "\"country_codes\":[\"PH\",\"UNCLASSIFIED\"]");
        var v2 = CreatorMarketMap.ParseDemand(JsonDocument.Parse(rawV2).RootElement, "PH");
        Assert.NotNull(v2);
        Assert.Null(v2!.BigFishCrossCountryListed);
        Assert.Equal(1, v2.BigFishCrossMarketListed);
    }

    [Fact]
    public void Discovery_uuid_uses_the_producers_canonical_lowercase_shape_including_zero()
    {
        const string original = "00000000-0000-4000-8000-000000000004";
        Assert.NotNull(CreatorMarketMap.ParseDemand(Mutate(V1Ph, original, "00000000-0000-0000-0000-000000000000"), "PH"));
        Assert.NotNull(CreatorMarketMap.ParseDemand(Mutate(V1Ph, original, "a0000000-0000-4000-8000-000000000004"), "PH"));
        Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V1Ph, original, "A0000000-0000-4000-8000-000000000004"), "PH"));
    }

    [Fact]
    public void Factory_v1_envelope_verifies_and_parses_to_aggregates_without_identifiers()
    {
        var read = Read(V1Ph, "PH");
        Assert.Equal("OK", read.Status);
        Assert.Equal("30af956fba5ad4071708edbe85edcf4ea010e41d114ed689ee45dd9bcb8f017b", read.EvidenceSha256);
        var d = CreatorMarketMap.ParseDemand(read.Data!.Value, "PH")!;
        Assert.Equal("v1", d.Version);
        Assert.Equal((5, 2, 3, 3, 1, 0, 2, 0, 2, 1), (d.Listings, d.Verified, d.Unreviewed, d.PhoneNative, d.PhoneForeign, d.PhoneUnknown,
            d.OwnWebsites, d.WebsiteNative, d.MultiLocationListings, d.CityMarkets));
        Assert.True(d.MarketsComplete); Assert.True(d.Complete);
        Assert.Equal((1, 1, false), (d.BigFishCandidates, d.BigFishCrossMarketListed, d.BigFishTruncated));
        // v1 provides no lineage, eligibility or phone-identity grouping: null (not provided), never zero.
        Assert.Null(d.Lineage); Assert.Null(d.OperationallyApproved); Assert.Null(d.BigFishMultiplePhoneIdentitiesListed);
        Assert.DoesNotContain("00000000-0000-4000-8000", JsonSerializer.Serialize(d));

        var ro = CreatorMarketMap.ParseDemand(Read(V1Ro, "RO").Data!.Value, "RO")!;
        Assert.Equal((0, 0, 0, 0), (ro.Listings, ro.Verified, ro.CityMarkets, ro.BigFishCandidates ?? -1));
        Assert.Equal("ERROR", Read(V1Ph.Replace("\"listings\":5", "\"listings\":6"), "PH").Status);
        Assert.Equal("ERROR", Read(V1Ph, "RO").Status);
    }

    [Fact]
    public void Factory_v2_envelopes_verify_and_carry_lineage_eligibility_unknown_language_and_phone_identity()
    {
        var read = Read(V2Ph, "PH");
        Assert.Equal(("OK", "2665919fe8c27f73e8cfdb8ae46ac982f1520b3321e49d80ccee7c4522286946"), (read.Status, read.EvidenceSha256));
        var d = CreatorMarketMap.ParseDemand(read.Data!.Value, "PH")!;
        Assert.Equal("v2", d.Version);
        Assert.Equal((5, 2, 3, 3, 1, 0), (d.Listings, d.Verified, d.Unreviewed, d.PhoneNative, d.PhoneForeign, d.PhoneUnknown));
        Assert.True(d.OperationallyApproved);
        Assert.Equal(new CreatorMarketMap.Lineage(5, 3, 2, 1, 3, 1, 1, 1), d.Lineage);
        // A same-site group with a phoneless listing is UNKNOWN grouping, not a multi-branch business.
        Assert.Equal((1, 0, 0, 1), (d.BigFishCandidates, d.BigFishCrossMarketListed, d.BigFishMultiplePhoneIdentitiesListed, d.BigFishUnknownGroupingListed));
        Assert.DoesNotContain("00000000-0000-4000-8000", JsonSerializer.Serialize(d));

        // Historical RO: supported by the signal table, not an approved mission market.
        var ro = CreatorMarketMap.ParseDemand(Read(V2Ro, "RO").Data!.Value, "RO")!;
        Assert.Equal(("v2", (bool?)false, 1, 0), (ro.Version, ro.OperationallyApproved, ro.Listings, ro.Verified));
        Assert.Equal(new CreatorMarketMap.Lineage(0, 0, 0, 0, 1, 0, 0, 0), ro.Lineage);

        // An empty 064 answer is still v2: eligibility unknown (no row), lineage all zero, no candidates.
        var empty = CreatorMarketMap.ParseDemand(Read(V2EmptyCo, "CO").Data!.Value, "CO")!;
        Assert.Equal(("v2", (bool?)null, 0, 0, (int?)0), (empty.Version, empty.OperationallyApproved, empty.Listings, empty.CityMarkets, empty.BigFishCandidates));
        Assert.True(empty.MarketsComplete);
        Assert.Equal("NO_OBSERVED_SIGNAL", CreatorMarketMap.Coverage(empty, new(0, 0, 0, 0, 0, [], false)));
    }

    [Fact]
    public void Versions_never_cross_and_malformed_data_is_refused_not_partially_reported()
    {
        Assert.Null(CreatorMarketMap.ParseDemand(Data(V1Ph), "RO"));
        Assert.Null(CreatorMarketMap.ParseDemand(Data(V1Ph), "ES"));   // not a Bliss market
        foreach (var json in new[] { "null", "[]", "\"x\"", "1" })
            Assert.Null(CreatorMarketMap.ParseDemand(JsonDocument.Parse(json).RootElement, "PH"));
        // Counts that are individually valid but overflow when summed are refused, not a 500.
        var huge = Data(V1Ph).GetRawText();
        var hugeRow = huge[(huge.IndexOf("\"markets\":[", StringComparison.Ordinal) + 11)..huge.IndexOf("],\"big_fish", StringComparison.Ordinal)];
        string Big(string name) => hugeRow.Replace("Manila, Philippines", name).Replace("\"listings\":5", "\"listings\":2000000000")
            .Replace("\"unreviewed\":3", "\"unreviewed\":1999999998");
        Assert.Null(CreatorMarketMap.ParseDemand(JsonDocument.Parse(huge.Replace(hugeRow, Big("A, Philippines") + "," + Big("B, Philippines"))
            .Replace("\"listings_total\":5", "\"listings_total\":null").Replace("\"markets_truncated\":false", "\"markets_truncated\":true")).RootElement, "PH"));
        // v1 data labelled v2, and v2 data labelled v1, are refused (exact key sets per version).
        Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V1Ph, "alpha.market-intelligence/v1", "alpha.market-intelligence/v2"), "PH"));
        Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V2Ph, "alpha.market-intelligence/v2", "alpha.market-intelligence/v1"), "PH"));
        Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V2EmptyCo, "alpha.market-intelligence/v2", "alpha.market-intelligence/v1"), "CO"));
        foreach (var (from, to) in new[]
        {
            ("\"schema\":\"alpha.market-intelligence/v1\"", "\"schema\":\"alpha.market-intelligence/v3\""),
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
            Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V1Ph, from, to), "PH"));
        foreach (var (from, to) in new[]
        {
            ("\"language_evidence\":\"UNKNOWN\"", "\"language_evidence\":\"tl\""),
            ("\"source_provenance\":\"STORED_RUN_LINEAGE_NOT_VERIFICATION\"", "\"source_provenance\":\"VERIFIED\""),
            ("\"heuristic_supported\":true", "\"heuristic_supported\":false"),
            ("\"operationally_approved\":true", "\"operationally_approved\":null"),
            ("\"address_city\":3", "\"address_city\":1"),                   // located 4 > city 1 + country 2
            ("\"address_unattributed\":1", "\"address_unattributed\":6"),
            ("\"source_unlinked\":1", "\"source_unlinked\":2"),
            ("\"evidence_digest_invalid\":1", "\"evidence_digest_invalid\":0"),
            ("\"source_location_codes\":1", "\"source_location_codes\":0"),
            ("\"address_city_local\":1", "\"address_city_local\":4"),
            ("\"grouping\":\"UNKNOWN\"", "\"grouping\":\"MULTIPLE_PHONE_IDENTITIES\""),
            ("\"listings_without_phone\":1", "\"listings_without_phone\":2"),
            ("\"phone_identities\":2,", ""),
        })
            Assert.Null(CreatorMarketMap.ParseDemand(Mutate(V2Ph, from, to), "PH"));
        // Mixed eligibility across rows of one country is refused; v2 bounds (8 markets / 4 groups) are enforced.
        var raw = Data(V2Ph).GetRawText();
        var row = raw[(raw.IndexOf("\"markets\":[", StringComparison.Ordinal) + 11)..raw.IndexOf("],\"big_fish", StringComparison.Ordinal)];
        string Two(string other) => raw.Replace(row, row + "," + other).Replace("\"listings_total\":5", "\"listings_total\":10")
            .Replace("\"markets_total\":1", "\"markets_total\":2");
        var same = row.Replace("Manila, Philippines", "Cebu, Philippines");
        Assert.Equal((10, 2), CreatorMarketMap.ParseDemand(JsonDocument.Parse(Two(same)).RootElement, "PH") is { } two ? (two.Listings, two.CityMarkets) : (0, 0));
        var second = same.Replace("\"operationally_approved\":true", "\"operationally_approved\":false");
        Assert.Null(CreatorMarketMap.ParseDemand(JsonDocument.Parse(Two(second)).RootElement, "PH"));
        var group = raw[(raw.IndexOf("\"big_fish_candidates\":[", StringComparison.Ordinal) + 23)..raw.LastIndexOf("]}", StringComparison.Ordinal)];
        Assert.Null(CreatorMarketMap.ParseDemand(JsonDocument.Parse(raw.Replace(group, string.Join(",", Enumerable.Repeat(group, 5)))
            .Replace("\"big_fish_candidates_total\":1", "\"big_fish_candidates_total\":5")).RootElement, "PH"));

        // An incomplete observation is reported incomplete: unknown Big Fish total, never stated as complete.
        var incomplete = Mutate(V1Ph, "\"complete\":true,\"listings_total\"", "\"complete\":false,\"listings_total\"").GetRawText()
            .Replace("\"big_fish_candidates_total\":1,\"big_fish_candidates_truncated\":false",
                "\"big_fish_candidates_total\":null,\"big_fish_candidates_truncated\":true");
        var partial = CreatorMarketMap.ParseDemand(JsonDocument.Parse(incomplete).RootElement, "PH")!;
        Assert.False(partial.Complete); Assert.Null(partial.BigFishCandidates); Assert.True(partial.BigFishTruncated);
        var capped = CreatorMarketMap.ParseDemand(Mutate(V1Ph, "\"markets_truncated\":false", "\"markets_truncated\":true"), "PH")!;
        Assert.False(capped.MarketsComplete); Assert.False(capped.Complete);
    }

    private static readonly DateTime Now = new(2026, 12, 6, 2, 0, 0, DateTimeKind.Utc);
    private static WeddingPlannerAuditEvent Hold(Guid slot, int generation, DateTime expires, string? detail = null)
    {
        var h = new CommercialPlacementOffer.Hold(CommercialPlacementOffer.HoldSchema, Guid.NewGuid(), slot, generation, expires.AddHours(-72), expires);
        return new()
        {
            Id = CommercialPlacementOffer.HoldId(slot, generation), Action = CommercialPlacementOffer.HoldAction, Outcome = "HELD",
            ActorType = "SYSTEM", ActorLabel = "staff", AdvertiserId = Guid.Parse("12121212-1212-4212-8212-121212121212"),
            WorkspaceId = Guid.Parse("13131313-1313-4313-8313-131313131313"), OccurredAt = h.HeldAtUtc,
            RequestId = slot.ToString("N"), Detail = detail ?? CommercialPlacementOffer.HoldDetail(h)
        };
    }

    [Fact]
    public void Effective_availability_follows_the_hold_ledger_and_fails_closed()
    {
        var s = Guid.NewGuid();
        Assert.True(CreatorMarketMap.HoldFree(s, [], Now));
        Assert.False(CreatorMarketMap.HoldFree(s, [Hold(s, 0, Now.AddHours(1))], Now));                       // active hold
        Assert.True(CreatorMarketMap.HoldFree(s, [Hold(s, 0, Now.AddHours(-1))], Now));                       // expired
        // An older generation still active beside a newer one cannot arise from PlaceHold: the canonical ledger fails closed.
        Assert.False(CreatorMarketMap.HoldFree(s, [Hold(s, 0, Now.AddHours(1)), Hold(s, 1, Now.AddHours(-1))], Now));
        Assert.Equal(CreatorMarketMap.SlotLedger.Invalid, CreatorMarketMap.HoldState(s, [Hold(s, 0, Now.AddHours(1)), Hold(s, 1, Now.AddHours(-1))], Now));
        Assert.True(CreatorMarketMap.HoldFree(s, [Hold(s, 0, Now.AddHours(-80)), Hold(s, 1, Now.AddHours(-1))], Now));
        Assert.False(CreatorMarketMap.HoldFree(s, [Hold(s, 0, Now.AddHours(-80)), Hold(s, 1, Now.AddHours(1))], Now));
        Assert.False(CreatorMarketMap.HoldFree(s, [Hold(s, 1, Now.AddHours(-1))], Now));                      // generation gap
        Assert.False(CreatorMarketMap.HoldFree(s, [Hold(s, 0, Now.AddHours(-1), detail: "{}")], Now));        // unreadable record
        Assert.False(CreatorMarketMap.HoldFree(s, Enumerable.Range(0, CommercialPlacementOffer.MaxHoldGenerations + 1)
            .Select(g => Hold(s, g, Now.AddHours(-1))).ToArray(), Now));                                      // over the cap
        // Exactly the cap, all expired: PlaceHold refuses generation 50, so the slot is exhausted, not placeable.
        // Chronological generations (each starts 1 h after the previous expired), the last one expired an hour ago.
        var full = Enumerable.Range(0, CommercialPlacementOffer.MaxHoldGenerations)
            .Select(g => Hold(s, g, Now.AddHours(-1 - 73 * (CommercialPlacementOffer.MaxHoldGenerations - 1 - g)))).ToArray();
        Assert.Equal(CreatorMarketMap.SlotLedger.Exhausted, CreatorMarketMap.HoldState(s, full, Now));
        Assert.False(CreatorMarketMap.HoldFree(s, full, Now));
        // One below the cap, all expired: still placeable. At the cap with the newest active: held (not exhausted).
        Assert.Equal(CreatorMarketMap.SlotLedger.Free, CreatorMarketMap.HoldState(s, full[..^1], Now));
        Assert.Equal(CreatorMarketMap.SlotLedger.Held, CreatorMarketMap.HoldState(s, [.. full[..^1].Select((_, g) => Hold(s, g, Now.AddHours(-74 - 73 * (48 - g)))),
            Hold(s, 49, Now.AddHours(1))], Now));
        Assert.Equal(CreatorMarketMap.SlotLedger.Invalid, CreatorMarketMap.HoldState(s, [Hold(s, 1, Now.AddHours(-1))], Now));
    }

    [Fact]
    public void Supply_snapshot_counts_effective_inventory_declared_language_and_unattributed_creators()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), x = Guid.NewGuid();
        Guid a1 = Guid.NewGuid(), a2 = Guid.NewGuid(), b1 = Guid.NewGuid(), c1 = Guid.NewGuid(), x1 = Guid.NewGuid();
        Guid y = Guid.NewGuid(), z = Guid.NewGuid(), w = Guid.NewGuid(), y1 = Guid.NewGuid(), z1 = Guid.NewGuid(), w1 = Guid.NewGuid();
        var slots = new (Guid, Guid, string?, string?)[] { (a1, a, "PH", "fil"), (a2, a, "PH", "fil"), (b1, b, " ph ", null), (c1, c, "PH", "en"), (x1, x, null, "fil"),
            // Malformed two-character country: unattributed. Valid other market: out of scope (neither supply nor unattributed).
            (y1, y, "P1", "fil"), (z1, z, "RO", "ro"),
            // Legacy free-text language: unrecognized, never mapped to a language or labelled local.
            (w1, w, "PH", "English / Tagalog") };
        var holds = new[] { Hold(c1, 0, Now.AddHours(10)), Hold(a2, 0, Now.AddHours(-1)) }.ToLookup(r => r.RequestId!, StringComparer.Ordinal);
        var snap = CreatorMarketMap.Compose("PH", slots, holds, Now);
        Assert.Equal("READ", snap.Status);
        var s = snap.Market!;
        // c's only slot is held: c is not counted. a2's hold expired: counted.
        Assert.Equal((3, 4, 1, 0, 0), (s.Creators, s.AvailableSlots, s.HeldSlots, s.ExhaustedSlots, s.LedgerInvalidSlots));
        Assert.Equal(new[] { ("UNKNOWN", 1, 1, (bool?)null), ("UNRECOGNIZED_DECLARATION", 1, 1, (bool?)null), ("fil", 1, 2, (bool?)true) }
            .OrderBy(t => t.Item1, StringComparer.Ordinal),
            s.ByLanguage.Select(l => (l.Language, l.Creators, l.AvailableSlots, l.MarketLanguage)).OrderBy(t => t.Item1, StringComparer.Ordinal));
        Assert.Equal(1, CreatorMarketMap.LocalLanguageCreators(s));
        Assert.Equal(2, snap.UnattributedCreators);   // x (no country) and y ("P1")
    }

    [Fact]
    public void Declared_language_is_labelled_never_inferred_and_coverage_keeps_unknown()
    {
        Assert.Equal("UNKNOWN", CreatorMarketMap.NormalizeLanguage(null));
        Assert.Equal("UNKNOWN", CreatorMarketMap.NormalizeLanguage("  "));
        Assert.Equal("fil-ph", CreatorMarketMap.NormalizeLanguage(" FIL-PH "));
        foreach (var bad in new[] { "fil-!!!", "English", "English / Tagalog", "Spanish", "f", "fil--ph", "fil-", "-fil", "e1", "fil-abcdefghi", new string('a', 2) + new string('-', 1) + new string('b', 40) })
            Assert.Equal("UNRECOGNIZED_DECLARATION", CreatorMarketMap.NormalizeLanguage(bad));
        Assert.Null(CreatorMarketMap.IsMarketLanguage("PH", "UNRECOGNIZED_DECLARATION"));
        Assert.Equal("PH", CreatorMarketMap.CanonicalCountry(" ph "));
        foreach (var bad in new[] { null, "", "P1", "PHL", "P", "Ph1", "\u00C9S" }) Assert.Null(CreatorMarketMap.CanonicalCountry(bad));
        Assert.Null(CreatorMarketMap.IsMarketLanguage("PH", "UNKNOWN"));
        Assert.True(CreatorMarketMap.IsMarketLanguage("PH", "fil-ph"));
        Assert.True(CreatorMarketMap.IsMarketLanguage("CO", "es-419"));
        // AGM-015 T05: three-letter (ISO 639-2/3) forms of a market language are the same language, not "non-local".
        foreach (var (market, tag) in new[] { ("PH", "eng"), ("PH", "tgl"), ("CO", "spa-419"), ("PA", "spa"), ("DO", "spa"), ("ID", "ind"), ("ID", "in"),
            ("MY", "zsm"), ("MY", "msa"), ("MY", "may"), ("RO", "ron"), ("RO", "rum") })
            Assert.True(CreatorMarketMap.IsMarketLanguage(market, tag), market + " " + tag);
        // A different language stays non-local; an alias never crosses markets.
        Assert.False(CreatorMarketMap.IsMarketLanguage("PH", "deu"));
        Assert.False(CreatorMarketMap.IsMarketLanguage("RO", "spa"));
        Assert.False(CreatorMarketMap.IsMarketLanguage("ID", "eng"));
        Assert.False(CreatorMarketMap.IsMarketLanguage("RO", "es"));
        Assert.False(CreatorMarketMap.IsMarketLanguage("ID", "en"));

        var d = CreatorMarketMap.ParseDemand(Data(V1Ph), "PH")!;
        var none = CreatorMarketMap.ParseDemand(Data(V1Ro), "RO")!;
        CreatorMarketMap.Supply S(int creators, bool truncated = false) => new(creators, creators, 0, 0, 0,
            creators == 0 ? [] : [new("fil", creators, creators, true), new("UNKNOWN", 0, 0, null)], truncated);
        Assert.Equal("UNKNOWN", CreatorMarketMap.Coverage(null, S(1)));
        Assert.Equal("UNKNOWN", CreatorMarketMap.Coverage(d, null));
        Assert.Equal("VERIFIED_RESEARCH_DEMAND_AND_DECLARED_SUPPLY", CreatorMarketMap.Coverage(d, S(2)));
        Assert.Equal("VERIFIED_RESEARCH_DEMAND_WITHOUT_DECLARED_SUPPLY", CreatorMarketMap.Coverage(d, S(0)));
        Assert.Equal("DECLARED_SUPPLY_WITHOUT_VERIFIED_RESEARCH_DEMAND", CreatorMarketMap.Coverage(none, S(1)));
        Assert.Equal("NO_OBSERVED_SIGNAL", CreatorMarketMap.Coverage(none, S(0)));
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
