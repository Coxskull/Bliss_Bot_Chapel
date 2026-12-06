using System.Text.Json;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-019 Task 3: localized creator opportunity map for one market. Demand side is the Factory's existing
// alpha.market-intelligence/v1 (migration 059, read through the existing #768 channel, aggregates only:
// no discovery identifiers, names or contacts). Supply side is Bliss's verified creators holding available
// inventory, counted only. Creator country and language are self-declared at registration: channel
// verification proves channel control, not where the creator or audience is, so neither is ever labelled
// verified and an absent language stays UNKNOWN. No ledger, consent, outreach, quote or match is created.
public static class CreatorMarketMap
{
    public const string Schema = "alpha.creator-market-map/v1";
    public const string FactorySchema = "alpha.market-intelligence/v1";
    public const string GeographyBasis = "SELF_DECLARED_AT_REGISTRATION";
    public const string LanguageBasis = "SELF_DECLARED_OPTIONAL_ABSENT_IS_UNKNOWN";
    public const string Unknown = "UNKNOWN";
    public const int MaxLanguages = 20;

    // Heuristic only: languages commonly used for local commerce in each market (BCP-47 primary subtag).
    // Used to label a declared language as market-local; it never infers a missing language or a location.
    public static readonly IReadOnlyDictionary<string, string[]> MarketLanguages = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["PH"] = ["fil", "tl", "en"], ["MY"] = ["ms", "en"], ["ID"] = ["id"],
        ["CO"] = ["es"], ["DO"] = ["es"], ["PA"] = ["es"], ["RO"] = ["ro"]
    };

    public sealed record Demand(int Listings, int Verified, int Unreviewed, int PhoneNative, int PhoneForeign, int PhoneUnknown,
        int OwnWebsites, int WebsiteNative, int MultiLocationListings, int CityMarkets, bool MarketsComplete,
        int? BigFishCandidates, int BigFishCrossMarketListed, bool BigFishTruncated, bool Complete);
    public sealed record LanguageSupply(string Language, int Creators, int AvailableSlots, bool? MarketLanguage);
    public sealed record Supply(int Creators, int AvailableSlots, IReadOnlyList<LanguageSupply> ByLanguage, bool LanguagesTruncated);

    private static readonly string[] TopKeys = ["basis", "big_fish_candidates", "big_fish_candidates_total", "big_fish_candidates_truncated",
        "complete", "listings_total", "market", "markets", "markets_total", "markets_truncated", "outreachAuthorized", "schema", "verification"];
    private static readonly string[] MarketKeys = ["country_code", "listings", "market", "multi_location_listings", "own_websites", "phone_foreign",
        "phone_native", "phone_unknown", "phones", "unreviewed", "verified", "website_native", "websites"];
    private static readonly string[] GroupKeys = ["complete", "country_codes", "cross_market", "discovery_ids", "discovery_ids_truncated",
        "listings", "listings_in_scope", "markets", "verified_in_scope"];

    private static bool Keys(JsonElement e, string[] expected) => e.ValueKind == JsonValueKind.Object
        && e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(expected);
    private static bool N(JsonElement e, string key, out int n)
    { n = 0; return e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out n) && n >= 0; }
    private static bool? B(JsonElement e, string key) => e.TryGetProperty(key, out var v)
        ? v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null : null;
    private static string? S(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool NullableN(JsonElement e, string key, out int? n)
    {
        n = null;
        if (!e.TryGetProperty(key, out var v)) return false;
        if (v.ValueKind == JsonValueKind.Null) return true;
        if (!N(e, key, out var x)) return false;
        n = x; return true;
    }

    // Strict: the exact v1 shape for the requested market, internally consistent; anything else is refused (null),
    // never partially reported.
    public static Demand? ParseDemand(JsonElement data, string market)
    {
        if (!MarketLanguages.ContainsKey(market) || !Keys(data, TopKeys) || S(data, "schema") != FactorySchema || S(data, "market") != market
            || S(data, "basis") != "HELD_LISTING_FIELDS_ONLY" || S(data, "verification") != "HEURISTIC_NOT_VERIFIED"
            || B(data, "outreachAuthorized") != false || B(data, "complete") is not bool complete
            || B(data, "markets_truncated") is not bool marketsTruncated || B(data, "big_fish_candidates_truncated") is not bool fishTruncated
            || !NullableN(data, "listings_total", out var listingsTotal) || !NullableN(data, "markets_total", out var marketsTotal)
            || !NullableN(data, "big_fish_candidates_total", out var fishTotal)
            || !data.TryGetProperty("markets", out var markets) || markets.ValueKind != JsonValueKind.Array
            || !data.TryGetProperty("big_fish_candidates", out var fish) || fish.ValueKind != JsonValueKind.Array)
            return null;
        int listings = 0, verified = 0, unreviewed = 0, native = 0, foreign = 0, unknown = 0, own = 0, webNative = 0, multi = 0, rows = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in markets.EnumerateArray())
        {
            if (!Keys(m, MarketKeys) || S(m, "country_code") != market || S(m, "market") is not { Length: > 0 and <= 120 } name || !seen.Add(name)
                || !N(m, "listings", out var l) || !N(m, "verified", out var v) || !N(m, "unreviewed", out var u) || !N(m, "phones", out var p)
                || !N(m, "phone_native", out var pn) || !N(m, "phone_foreign", out var pf) || !N(m, "phone_unknown", out var pu)
                || !N(m, "websites", out var w) || !N(m, "own_websites", out var ow) || !N(m, "website_native", out var wn)
                || !N(m, "multi_location_listings", out var ml)
                || l < 1 || v + u > l || p > l || pn + pf + pu != p || w > l || ow > w || wn > ow || ml > ow)
                return null;
            checked { listings += l; verified += v; unreviewed += u; native += pn; foreign += pf; unknown += pu; own += ow; webNative += wn; multi += ml; }
            rows++;
        }
        // Exact totals only when every market row was observed, and then they must add up.
        var marketsComplete = !marketsTruncated && listingsTotal is not null && marketsTotal is not null;
        if (marketsComplete && (listingsTotal != listings || marketsTotal != rows)) return null;
        if (!marketsTruncated && (listingsTotal is null || marketsTotal is null)) return null;
        if (marketsTruncated && listingsTotal is int lt && (lt < listings || marketsTotal < rows)) return null;
        if (fishTotal is null && !fishTruncated) return null;
        if (fishTotal is null != !complete || (fishTotal is int t && (fish.GetArrayLength() > t || (!fishTruncated && fish.GetArrayLength() != t))))
            return null;
        var cross = 0;
        foreach (var g in fish.EnumerateArray())
        {
            if (!Keys(g, GroupKeys) || B(g, "cross_market") is not bool isCross || B(g, "complete") is null
                || B(g, "discovery_ids_truncated") is null || !N(g, "listings", out var gl) || gl < 2 || !N(g, "markets", out var gm) || gm < 1
                || isCross != gm > 1)
                return null;
            if (isCross) cross++;
        }
        return new(listings, verified, unreviewed, native, foreign, unknown, own, webNative, multi, rows, marketsComplete,
            fishTotal, cross, fishTruncated, complete && marketsComplete);
    }

    public static string NormalizeLanguage(string? declared) =>
        string.IsNullOrWhiteSpace(declared) ? Unknown : declared.Trim().ToLowerInvariant();

    public static bool? IsMarketLanguage(string market, string language) =>
        language == Unknown ? null : MarketLanguages.TryGetValue(market, out var local) && local.Contains(language.Split('-')[0], StringComparer.Ordinal);

    // Canonical eligibility (as research leads and reconsideration): VERIFIED creator, available slot, declared market.
    public static async Task<Supply> ReadSupplyAsync(BlissDbContext db, string market, CancellationToken ct)
    {
        var slots = db.AdInventorySlots.AsNoTracking().Where(s => s.IsAvailable && s.ContentItem.Creator.AuthorityStatus == "VERIFIED"
            && s.ContentItem.Creator.CountryCode != null && s.ContentItem.Creator.CountryCode.ToUpper() == market);
        var creators = await slots.Select(s => s.ContentItem.CreatorId).Distinct().CountAsync(ct);
        var available = await slots.CountAsync(ct);
        var grouped = await slots.GroupBy(s => s.ContentItem.Creator.PrimaryLanguage == null ? "" : s.ContentItem.Creator.PrimaryLanguage.Trim().ToLower())
            .Select(g => new { Language = g.Key, Creators = g.Select(s => s.ContentItem.CreatorId).Distinct().Count(), Slots = g.Count() })
            .OrderByDescending(g => g.Creators).ThenBy(g => g.Language).Take(MaxLanguages + 1).ToListAsync(ct);
        var rows = grouped.Take(MaxLanguages).Select(g =>
        {
            var language = NormalizeLanguage(g.Language);
            return new LanguageSupply(language, g.Creators, g.Slots, IsMarketLanguage(market, language));
        }).ToArray();
        return new(creators, available, rows, grouped.Count > MaxLanguages);
    }

    // Verified creators with available inventory whose declared country is missing or malformed: not attributed to any market.
    public static Task<int> UnattributedAsync(BlissDbContext db, CancellationToken ct) =>
        db.Creators.AsNoTracking().CountAsync(c => c.AuthorityStatus == "VERIFIED"
            && (c.CountryCode == null || c.CountryCode.Trim().Length != 2)
            && db.AdInventorySlots.Any(s => s.IsAvailable && s.ContentItem.CreatorId == c.Id), ct);

    // Coverage orders staff attention only. Unknown on either side, or an incomplete demand read with no
    // observed verified listings, stays UNKNOWN rather than being reported as an absence.
    public static string Coverage(Demand? demand, Supply? supply)
    {
        if (demand is null || supply is null) return Unknown;
        var hasDemand = demand.Verified > 0;
        if (!hasDemand && !demand.MarketsComplete) return Unknown;
        var hasSupply = supply.Creators > 0;
        return (hasDemand, hasSupply) switch
        {
            (true, true) => "VERIFIED_RESEARCH_DEMAND_AND_DECLARED_SUPPLY",
            (true, false) => "VERIFIED_RESEARCH_DEMAND_WITHOUT_DECLARED_SUPPLY",
            (false, true) => "DECLARED_SUPPLY_WITHOUT_VERIFIED_RESEARCH_DEMAND",
            _ => "NO_OBSERVED_SIGNAL"
        };
    }

    // Null when the language breakdown was capped (an exact local count cannot be stated).
    public static int? LocalLanguageCreators(Supply supply) =>
        supply.LanguagesTruncated ? null : supply.ByLanguage.Where(l => l.MarketLanguage == true).Sum(l => l.Creators);
}
