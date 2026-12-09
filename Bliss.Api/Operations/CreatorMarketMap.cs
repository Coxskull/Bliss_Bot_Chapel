using System.Data;
using System.Text.RegularExpressions;
using System.Text.Json;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-019 Task 3: localized creator opportunity map for one market. Demand side is the Factory's existing
// alpha.market-intelligence/v1 (059) or /v2 (064), read through the existing #768 channel, aggregates only:
// no discovery identifiers, names or contacts. Supply side is Bliss's verified creators holding effectively
// available inventory (available and not held by the commercial hold ledger), counted only, from one
// consistent read-only snapshot. Creator country and language are self-declared at registration: channel
// verification proves channel control, not where the creator or audience is, so neither is ever labelled
// verified and an absent language stays UNKNOWN. No ledger, consent, outreach, quote or match is created.
public static class CreatorMarketMap
{
    public const string Schema = "alpha.creator-market-map/v1";
    public const string FactorySchemaV1 = "alpha.market-intelligence/v1";
    public const string FactorySchemaV2 = "alpha.market-intelligence/v2";
    public const string GeographyBasis = "SELF_DECLARED_AT_REGISTRATION";
    public const string LanguageBasis = "SELF_DECLARED_OPTIONAL_ABSENT_IS_UNKNOWN";
    public const string Unknown = "UNKNOWN";
    public const string Unrecognized = "UNRECOGNIZED_DECLARATION";
    public const int MaxLanguages = 20;
    public const int MaxSupplySlots = 5000;
    public const int MaxHoldRows = 20000;

    // Heuristic only: languages commonly used for local commerce in each market (BCP-47 primary subtag).
    // Used to label a declared language as market-local; it never infers a missing language or a location.
    public static readonly IReadOnlyDictionary<string, string[]> MarketLanguages = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["PH"] = ["fil", "tl", "en"], ["MY"] = ["ms", "en"], ["ID"] = ["id"],
        ["CO"] = ["es"], ["DO"] = ["es"], ["PA"] = ["es"], ["RO"] = ["ro"]
    };

    // v2-only fields are null under v1 (not provided, never zero).
    public sealed record Lineage(int Addresses, int AddressCity, int AddressCountry, int AddressUnattributed,
        int SourceLinked, int SourceMismatched, int SourceUnlinked, int EvidenceDigestInvalid);
    public sealed record Demand(string Version, int Listings, int Verified, int Unreviewed, int PhoneNative, int PhoneForeign, int PhoneUnknown,
        int OwnWebsites, int WebsiteNative, int MultiLocationListings, int CityMarkets, bool MarketsComplete,
        int? BigFishCandidates, int BigFishCrossMarketListed, bool BigFishTruncated, bool Complete,
        bool? OperationallyApproved, Lineage? Lineage, int? BigFishMultiplePhoneIdentitiesListed, int? BigFishUnknownGroupingListed,
        int? BigFishCrossCountryListed = null);
    // AGM-015 T06: what a Factory "Big Fish" group is. Listings that share one website, grouped by the Factory; never an
    // enterprise identity, a decision-maker, a budget or purchasing intent. Cross-market means several CITY markets;
    // cross-country is counted separately from known country codes (unknown when an incomplete or unclassified group is ambiguous).
    public const string BigFishBasis = "SHARED_WEBSITE_LISTING_CLUSTER_NOT_ENTERPRISE_OR_PURCHASING_INTENT";
    public sealed record LanguageSupply(string Language, int Creators, int AvailableSlots, bool? MarketLanguage);
    // Slots on available inventory that the hold ledger makes unplaceable: an active hold, an exhausted ledger (PlaceHold
    // refuses generation >= MaxHoldGenerations), or an unreadable/inconsistent ledger (fail closed).
    // AGM-015 T04: BookedSlots are slots already PLANNED for a campaign. Each slot is counted in exactly one bucket:
    // booked first, then the ledger state (held, exhausted, invalid) or available.
    public sealed record Supply(int Creators, int AvailableSlots, int HeldSlots, int ExhaustedSlots, int LedgerInvalidSlots,
        IReadOnlyList<LanguageSupply> ByLanguage, bool LanguagesTruncated, int BookedSlots = 0);
    public enum SlotLedger { Free, Held, Exhausted, Invalid, Booked }
    public sealed record SupplySnapshot(Supply? Market, int? UnattributedCreators, string Status);

    private static readonly string[] TopV1 = ["basis", "big_fish_candidates", "big_fish_candidates_total", "big_fish_candidates_truncated",
        "complete", "listings_total", "market", "markets", "markets_total", "markets_truncated", "outreachAuthorized", "schema", "verification"];
    private static readonly string[] TopV2 = [.. TopV1.Concat(["language_evidence", "source_provenance"]).Order(StringComparer.Ordinal)];
    private static readonly string[] MarketV1 = ["country_code", "listings", "market", "multi_location_listings", "own_websites", "phone_foreign",
        "phone_native", "phone_unknown", "phones", "unreviewed", "verified", "website_native", "websites"];
    private static readonly string[] MarketV2 = [.. MarketV1.Concat(["address_city", "address_city_local", "address_country", "address_unattributed",
        "addresses", "evidence_digest_invalid", "evidence_digests", "heuristic_supported", "operationally_approved", "source_linked",
        "source_location_codes", "source_mismatched", "source_unlinked"]).Order(StringComparer.Ordinal)];
    private static readonly string[] GroupV1 = ["complete", "country_codes", "cross_market", "discovery_ids", "discovery_ids_truncated",
        "listings", "listings_in_scope", "markets", "verified_in_scope"];
    private static readonly string[] GroupV2 = [.. GroupV1.Concat(["grouping", "listings_without_phone", "phone_identities"]).Order(StringComparer.Ordinal)];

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

    // Strict: the exact v1 or v2 shape for the requested market, internally consistent; anything else is refused
    // (null), never partially reported. The version is taken from the schema and every key set must match it exactly.
    public static Demand? ParseDemand(JsonElement data, string market)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;
        try { return ParseObject(data, market); }
        catch (Exception e) when (e is OverflowException or InvalidOperationException) { return null; }
    }

    private static Demand? ParseObject(JsonElement data, string market)
    {
        var version = S(data, "schema");
        var v2 = version == FactorySchemaV2;
        if (!MarketLanguages.ContainsKey(market) || (version != FactorySchemaV1 && !v2) || !Keys(data, v2 ? TopV2 : TopV1)
            || S(data, "market") != market
            || S(data, "basis") != "HELD_LISTING_FIELDS_ONLY" || S(data, "verification") != "HEURISTIC_NOT_VERIFIED"
            || (v2 && (S(data, "language_evidence") != Unknown || S(data, "source_provenance") != "STORED_RUN_LINEAGE_NOT_VERIFICATION"))
            || B(data, "outreachAuthorized") != false || B(data, "complete") is not bool complete
            || B(data, "markets_truncated") is not bool marketsTruncated || B(data, "big_fish_candidates_truncated") is not bool fishTruncated
            || !NullableN(data, "listings_total", out var listingsTotal) || !NullableN(data, "markets_total", out var marketsTotal)
            || !NullableN(data, "big_fish_candidates_total", out var fishTotal)
            || !data.TryGetProperty("markets", out var markets) || markets.ValueKind != JsonValueKind.Array
            || !data.TryGetProperty("big_fish_candidates", out var fish) || fish.ValueKind != JsonValueKind.Array
            // Producer list bounds: v1 12 markets / 8 groups; v2 8 / 4.
            || markets.GetArrayLength() > (v2 ? 8 : 12) || fish.GetArrayLength() > (v2 ? 4 : 8))
            return null;
        int listings = 0, verified = 0, unreviewed = 0, native = 0, foreign = 0, unknown = 0, own = 0, webNative = 0, multi = 0, rows = 0;
        int addresses = 0, city = 0, country = 0, unattributed = 0, linked = 0, mismatched = 0, unlinked = 0, digestInvalid = 0;
        bool? approved = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in markets.EnumerateArray())
        {
            if (!Keys(m, v2 ? MarketV2 : MarketV1) || S(m, "country_code") != market || S(m, "market") is not { Length: > 0 and <= 120 } name || !seen.Add(name)
                || !N(m, "listings", out var l) || !N(m, "verified", out var v) || !N(m, "unreviewed", out var u) || !N(m, "phones", out var p)
                || !N(m, "phone_native", out var pn) || !N(m, "phone_foreign", out var pf) || !N(m, "phone_unknown", out var pu)
                || !N(m, "websites", out var w) || !N(m, "own_websites", out var ow) || !N(m, "website_native", out var wn)
                || !N(m, "multi_location_listings", out var ml)
                || l < 1 || v + u > l || p > l || pn + pf + pu != p || w > l || ow > w || wn > ow || ml > ow)
                return null;
            if (v2)
            {
                // Every Bliss market is in the producer's signal table; eligibility is a separate, uniform per-country fact.
                if (B(m, "heuristic_supported") != true || B(m, "operationally_approved") is not bool ok || (approved is bool prior && prior != ok)
                    || !N(m, "addresses", out var a) || !N(m, "address_city", out var ac) || !N(m, "address_city_local", out var acl)
                    || !N(m, "address_country", out var aco) || !N(m, "address_unattributed", out var au)
                    || !N(m, "source_linked", out var sl) || !N(m, "source_mismatched", out var sm) || !N(m, "source_unlinked", out var su)
                    || !N(m, "source_location_codes", out var sc) || !N(m, "evidence_digests", out var ed) || !N(m, "evidence_digest_invalid", out var ei))
                    return null;
                var located = a - au;
                if (a > l || au > a || ac > located || acl > ac || aco > located || located > ac + aco
                    || sl + sm + su != l || sc > sl || (sl > 0 && sc < 1) || ed + ei != l)
                    return null;
                approved = ok;
                checked { addresses += a; city += ac; country += aco; unattributed += au; linked += sl; mismatched += sm; unlinked += su; digestInvalid += ei; }
            }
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
        int cross = 0, multiple = 0, unknownGrouping = 0, crossCountry = 0;
        var crossCountryKnown = true;
        foreach (var g in fish.EnumerateArray())
        {
            if (!Keys(g, v2 ? GroupV2 : GroupV1) || B(g, "cross_market") is not bool isCross || B(g, "complete") is not bool groupComplete
                || B(g, "discovery_ids_truncated") is not bool idsTruncated || !N(g, "listings", out var gl) || gl < 2 || !N(g, "markets", out var gm) || gm < 1
                || isCross != gm > 1)
                return null;
            // AGM-015 T06: the producer's per-group contract (market-intelligence.mjs), checked exactly; anything else refuses
            // the whole read. A group is complete whenever the whole read is; then its in-scope counts and country codes are
            // stated and consistent; otherwise they are null (unknown) and the id list is marked truncated.
            if (complete && !groupComplete) return null;
            if (!g.TryGetProperty("discovery_ids", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() is < 1 or > 5
                || ids.GetArrayLength() > gl) return null;
            var idSet = new HashSet<Guid>();
            foreach (var id in ids.EnumerateArray())
                if (id.ValueKind != JsonValueKind.String || !Guid.TryParseExact(id.GetString(), "D", out var parsed)
                    || id.GetString() != parsed.ToString("D") || !idSet.Add(parsed))
                    return null;
            if (groupComplete)
            {
                if (!N(g, "listings_in_scope", out var inScope) || inScope < 1 || inScope > gl || !N(g, "verified_in_scope", out var verifiedInScope)
                    || verifiedInScope > inScope || ids.GetArrayLength() > inScope || idsTruncated != inScope > ids.GetArrayLength()
                    || !g.TryGetProperty("country_codes", out var codes) || codes.ValueKind != JsonValueKind.Array || codes.GetArrayLength() is < 1
                    || codes.GetArrayLength() > gm) return null;
                var list = new List<string>();
                foreach (var c in codes.EnumerateArray())
                    if (c.ValueKind != JsonValueKind.String || c.GetString() is not string code
                        || (code != "UNCLASSIFIED" && (code.Length != 2 || code.Any(ch => ch is < 'A' or > 'Z')))) return null;
                    else list.Add(code);
                if (!list.SequenceEqual(list.Distinct().Order(StringComparer.Ordinal)) || !list.Contains(market)) return null;
                // The producer explicitly emits UNCLASSIFIED for markets outside its country mapping.
                // It is not a country: two known codes prove the heuristic spans countries; otherwise unknown remains unknown.
                var knownCodes = list.Count(code => code != "UNCLASSIFIED");
                if (knownCodes > 1) crossCountry++;
                else if (list.Contains("UNCLASSIFIED")) crossCountryKnown = false;
            }
            else
            {
                if (!idsTruncated || !g.TryGetProperty("country_codes", out var codes) || codes.ValueKind != JsonValueKind.Null
                    || !g.TryGetProperty("listings_in_scope", out var s1) || s1.ValueKind != JsonValueKind.Null
                    || !g.TryGetProperty("verified_in_scope", out var s2) || s2.ValueKind != JsonValueKind.Null) return null;
                crossCountryKnown = false;
            }
            if (v2)
            {
                if (!N(g, "phone_identities", out var biz) || !N(g, "listings_without_phone", out var phoneless) || biz + phoneless > gl)
                    return null;
                var expected = phoneless > 0 || biz == 0 ? Unknown : biz == 1 ? "SINGLE_PHONE_IDENTITY" : "MULTIPLE_PHONE_IDENTITIES";
                if (S(g, "grouping") != expected) return null;
                if (expected == Unknown) unknownGrouping++; else if (biz > 1) multiple++;
            }
            if (isCross) cross++;
        }
        return new(v2 ? "v2" : "v1", listings, verified, unreviewed, native, foreign, unknown, own, webNative, multi, rows, marketsComplete,
            fishTotal, cross, fishTruncated, complete && marketsComplete,
            v2 ? approved : null,
            v2 ? new Lineage(addresses, city, country, unattributed, linked, mismatched, unlinked, digestInvalid) : null,
            v2 ? multiple : null, v2 ? unknownGrouping : null, crossCountryKnown ? crossCountry : null);
    }

    // Registration rule (CreatorRegistrationController): optional, <= 35 chars, ASCII letters/digits/hyphen. Legacy free text
    // ("English / Tagalog", "Spanish") is kept as UNRECOGNIZED_DECLARATION, never mapped to a language. Conservative tag shape:
    // a 2-3 letter primary subtag and 1-8 alphanumeric subtags; anything else is unrecognized as well.
    private static readonly Regex LanguageTag = new(@"\A[A-Za-z]{2,3}(?:-[A-Za-z0-9]{1,8})*\z", RegexOptions.CultureInvariant);
    public static string NormalizeLanguage(string? declared)
    {
        if (string.IsNullOrWhiteSpace(declared)) return Unknown;
        var t = declared.Trim();
        return t.Length <= 35 && LanguageTag.IsMatch(t) ? t.ToLowerInvariant() : Unrecognized;
    }

    // AGM-015 T05: ISO 639-2/3 (and the deprecated "in") forms of the market languages above. BCP-47 prefers the two-letter
    // code, but a declared "eng", "spa" or "ind" names the same language; without this it was labelled NOT market-local.
    public static readonly IReadOnlyDictionary<string, string> LanguageAliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["eng"] = "en", ["spa"] = "es", ["msa"] = "ms", ["may"] = "ms", ["zsm"] = "ms", ["ind"] = "id", ["in"] = "id",
        ["ron"] = "ro", ["rum"] = "ro", ["tgl"] = "tl"
    };

    // Only a recognized tag can be labelled market-local; absent or unrecognized stays null (unknown), never inferred.
    public static bool? IsMarketLanguage(string market, string language)
    {
        if (language is Unknown or Unrecognized) return null;
        var primary = language.Split('-')[0];
        primary = LanguageAliases.GetValueOrDefault(primary, primary);
        return MarketLanguages.TryGetValue(market, out var local) && local.Contains(primary, StringComparer.Ordinal);
    }

    // Registration rule: trimmed, upper-cased, exactly two ASCII A-Z letters. Null when absent or malformed.
    public static string? CanonicalCountry(string? declared)
    {
        var t = declared?.Trim().ToUpperInvariant();
        return t is { Length: 2 } && t.All(c => c is >= 'A' and <= 'Z') ? t : null;
    }

    // The commercial hold ledger's effective availability (InventoryHoldLedger, the one canonical reading), evaluated over
    // hold and release rows already read in the same snapshot.
    public static SlotLedger HoldState(Guid slotId, IReadOnlyCollection<WeddingPlannerAuditEvent> rows, DateTime now)
    {
        var reading = InventoryHoldLedger.Evaluate(slotId, rows.Where(x => x.Action == CommercialPlacementOffer.HoldAction).ToArray(),
            rows.Where(x => x.Action == InventoryHoldLedger.ReleaseAction).ToArray(), now);
        return reading.State switch
        {
            InventoryHoldLedger.State.Free => SlotLedger.Free,
            InventoryHoldLedger.State.Held => SlotLedger.Held,
            InventoryHoldLedger.State.Exhausted => SlotLedger.Exhausted,
            _ => SlotLedger.Invalid
        };
    }
    public static bool HoldFree(Guid slotId, IReadOnlyCollection<WeddingPlannerAuditEvent> rows, DateTime now) =>
        HoldState(slotId, rows, now) == SlotLedger.Free;

    private sealed record SlotRow(Guid SlotId, Guid CreatorId, string? Country, string? Language, bool Booked);

    // One REPEATABLE READ, READ ONLY snapshot: candidate slots (VERIFIED creator, IsAvailable, declared market or no usable
    // country) and their hold ledger rows are read together, so supply, language groups and the unattributed count agree.
    // Over the bound, supply is unknown, never a partial count.
    public static async Task<SupplySnapshot> ReadSupplyAsync(BlissDbContext db, string market, DateTime now, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var slots = await db.AdInventorySlots.AsNoTracking()
            .Where(s => s.IsAvailable && s.ContentItem.Creator.AuthorityStatus == "VERIFIED"
                // Declared market, or a missing/malformed country (reported unattributed). Valid other markets are out of scope.
                && (s.ContentItem.Creator.CountryCode == null
                    || !Regex.IsMatch(s.ContentItem.Creator.CountryCode, @"^\s*[A-Za-z]{2}\s*$")
                    // Superset (whitespace handling differs between SQL and .NET); Compose classifies with the registration rule.
                    || s.ContentItem.Creator.CountryCode.ToUpper().Contains(market)))
            .OrderBy(s => s.Id)
            // AGM-015 T04: a slot already planned for a campaign is read as booked (reported, never counted as available).
            .Select(s => new SlotRow(s.Id, s.ContentItem.CreatorId, s.ContentItem.Creator.CountryCode, s.ContentItem.Creator.PrimaryLanguage,
                s.CampaignPlacements.Any(p => p.Status == "PLANNED")))
            .Take(MaxSupplySlots + 1).ToListAsync(ct);
        if (slots.Count > MaxSupplySlots) { await tx.RollbackAsync(ct); return new(null, null, "SUPPLY_BOUND_EXCEEDED"); }
        var keys = slots.Select(s => s.SlotId.ToString("N")).ToArray();
        var holdRows = keys.Length == 0 ? new List<WeddingPlannerAuditEvent>() : await db.WeddingPlannerAuditEvents.AsNoTracking()
            .Where(x => (x.Action == CommercialPlacementOffer.HoldAction || x.Action == InventoryHoldLedger.ReleaseAction)
                && x.RequestId != null && keys.Contains(x.RequestId))
            .OrderBy(x => x.Id).Take(MaxHoldRows + 1).ToListAsync(ct);
        await tx.CommitAsync(ct);
        if (holdRows.Count > MaxHoldRows) return new(null, null, "SUPPLY_BOUND_EXCEEDED");
        return Compose(market, slots.Select(s => (s.SlotId, s.CreatorId, s.Country, s.Language)).ToArray(),
            holdRows.ToLookup(x => x.RequestId!, StringComparer.Ordinal), now, slots.Where(s => s.Booked).Select(s => s.SlotId).ToHashSet());
    }

    // Pure composition over one snapshot (tested directly and through the real-PostgreSQL read).
    public static SupplySnapshot Compose(string market, IReadOnlyList<(Guid SlotId, Guid CreatorId, string? Country, string? Language)> slots,
        ILookup<string, WeddingPlannerAuditEvent> holds, DateTime now, IReadOnlySet<Guid>? booked = null)
    {
        var rows = slots.Select(s => (Slot: s, Country: CanonicalCountry(s.Country),
                State: booked?.Contains(s.SlotId) == true ? SlotLedger.Booked : HoldState(s.SlotId, holds[s.SlotId.ToString("N")].ToArray(), now)))
            .ToArray();
        var inMarket = rows.Where(r => r.Country == market).ToArray();
        var freeInMarket = inMarket.Where(r => r.State == SlotLedger.Free).Select(r => r.Slot).ToArray();
        var groups = freeInMarket.GroupBy(s => NormalizeLanguage(s.Language), StringComparer.Ordinal)
            .Select(g => new LanguageSupply(g.Key, g.Select(s => s.CreatorId).Distinct().Count(), g.Count(), IsMarketLanguage(market, g.Key)))
            .OrderByDescending(g => g.Creators).ThenBy(g => g.Language, StringComparer.Ordinal).ToArray();
        var supply = new Supply(freeInMarket.Select(s => s.CreatorId).Distinct().Count(), freeInMarket.Length,
            inMarket.Count(r => r.State == SlotLedger.Held), inMarket.Count(r => r.State == SlotLedger.Exhausted),
            inMarket.Count(r => r.State == SlotLedger.Invalid), groups.Take(MaxLanguages).ToArray(), groups.Length > MaxLanguages,
            inMarket.Count(r => r.State == SlotLedger.Booked));
        // Missing or malformed country only; a valid declaration of another market is out of scope, not unattributed.
        var unattributed = rows.Where(r => r.Country is null && r.State == SlotLedger.Free).Select(r => r.Slot.CreatorId).Distinct().Count();
        return new(supply, unattributed, "READ");
    }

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
