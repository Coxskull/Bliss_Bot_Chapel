using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bliss.Api.Operations;

// Factory research leads (#481, alpha.research-leads/v1, commercial-desk.mjs researchLeadsView) matched
// against existing verified Bliss creator inventory. Research leads are never consented demand: no outreach,
// offer, quote or placement authority follows. Market-only candidate discovery is not a commercial match,
// and industry fit is never inferred (Bliss creators carry no industry data).
public static class ResearchLeadMatching
{
    public const string Schema = "alpha.research-leads/v1";
    // v2 (Factory migration 063): each lead names its canonical business (duplicate_of, 062's representative rule)
    // and the summary carries distinctBusinesses. Both versions are accepted; each is parsed exactly.
    public const string SchemaV2 = "alpha.research-leads/v2";
    public const int MaxLeads = 20;
    public const int MaxCandidates = 5;
    // Producer reads at most 500 rows (MAX_PROSPECTS); grouped totals are exact up to that and null only above it.
    public const int ProducerMaxRows = 500;
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);
    public static readonly IReadOnlySet<string> Markets = new HashSet<string>(StringComparer.Ordinal) { "PH", "RO", "ID", "MY", "CO", "PA", "DO" };
    public static readonly IReadOnlySet<string> Industries = new HashSet<string>(StringComparer.Ordinal)
        { "HOTEL", "RESTAURANT_CAFE", "BEAUTY_SPA", "FITNESS", "EDUCATION", "AUTO", "SOFTWARE", "MALL", "RETAIL", "OTHER" };
    public static readonly IReadOnlySet<string> Stages = new HashSet<string>(StringComparer.Ordinal)
        { "REPLIED", "DELIVERED", "SENT_DELIVERY_UNKNOWN", "BOUNCED", "NOT_CONTACTED" };
    private static readonly string[] TopKeys = ["consent", "generatedAt", "leads", "market", "outreachAuthorized", "schema", "summary"];
    // Production Factory (068, createProductionResearchLeadsReader) adds one top-level block naming how rows were
    // admitted by discovery source. It is accepted only on v2 and only in this exact shape.
    private static readonly string[] TopKeysProduction = ["classification", "consent", "generatedAt", "leads", "market", "outreachAuthorized", "schema", "summary"];
    private static readonly string[] ClassificationKeys = ["admitted", "basis", "excludedBySource", "historicalRecordsRetained", "mode", "sourceListTruncated"];
    public static readonly IReadOnlySet<string> DiscoverySources = new HashSet<string>(StringComparer.Ordinal)
        { "dataforseo_google_maps", "dataforseo_google_organic" };
    private static readonly string[] SummaryKeys = ["byIndustry", "byMarket", "listed", "matched", "truncated"];
    private static readonly string[] SummaryKeysV2 = ["byIndustry", "byMarket", "distinctBusinesses", "listed", "matched", "truncated"];
    private static readonly string[] RowKeys = ["classification", "contact_data", "contact_stage", "discovery_id", "industry", "market",
        "observed_at_utc", "review_id", "verification"];
    private static readonly string[] RowKeysV2 = ["classification", "contact_data", "contact_stage", "discovery_id", "duplicate_of", "industry", "market",
        "observed_at_utc", "review_id", "verification"];

    public sealed record Lead(Guid DiscoveryId, Guid ReviewId, string Market, string Industry, string ContactStage,
        string ContactData, DateTimeOffset ObservedAtUtc, Guid? DuplicateOf = null);
    // DistinctBusinesses: null for v1 (identity not provided) or when the producer could not count every row.
    public sealed record Snapshot(string Market, DateTimeOffset GeneratedAt, int Matched, bool Truncated, IReadOnlyList<Lead> Leads,
        JsonNode? ByMarket, JsonNode? ByIndustry, bool CanonicalIdentity = false, int? DistinctBusinesses = null,
        IReadOnlyList<string>? AdmittedSources = null);
    public sealed record CreatorSupply(Guid CreatorId, string Name, string? PrimaryLanguage, int AvailableSlots);
    // Complete = every eligible creator in the market was read (no more than MaxCandidates exist).
    public sealed record Supply(IReadOnlyList<CreatorSupply> Candidates, bool Complete);

    private static string? S(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Keys(JsonElement e, string[] expected) => e.ValueKind == JsonValueKind.Object
        && e.EnumerateObject().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(expected);
    private static bool Utc(string? value, out DateTimeOffset at)
    {
        at = default;
        return value is not null && value.EndsWith('Z') && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);
    }
    private static bool Count(JsonElement e, out int n) { n = 0; return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out n) && n >= 0; }
    // Grouped totals over every matched row: exact (an object summing to matched) while matched <= 500,
    // and null (unknown, not partial) only when matched > 500, exactly as the producer computes them.
    private static bool Tally(JsonElement e, IReadOnlySet<string> allowed, int matched)
    {
        if (e.ValueKind == JsonValueKind.Null) return matched > ProducerMaxRows;
        if (matched > ProducerMaxRows || e.ValueKind != JsonValueKind.Object) return false;
        var sum = 0;
        foreach (var p in e.EnumerateObject())
        {
            if (!allowed.Contains(p.Name) || !Count(p.Value, out var n) || n == 0) return false;
            sum += n;
        }
        return sum == matched;
    }

    private static bool SameTally(JsonElement e, IEnumerable<IGrouping<string, Lead>> groups)
    {
        var expected = groups.ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var actual = e.EnumerateObject().ToArray();
        return actual.Length == expected.Count && actual.All(p => expected.TryGetValue(p.Name, out var n) && p.Value.GetInt32() == n);
    }

    // The production classification block: mode PRODUCTION, basis discovery_source, distinct admitted sources,
    // positive per-source exclusion counts, history retained. A truncated source list is refused: the producer's
    // counts then cover only the rows it read, so they would not be exact.
    private static bool ProductionClassification(JsonElement c, out List<string> admitted)
    {
        admitted = [];
        if (!Keys(c, ClassificationKeys) || S(c, "mode") != "PRODUCTION" || S(c, "basis") != "discovery_source"
            || c.GetProperty("sourceListTruncated").ValueKind != JsonValueKind.False
            || c.GetProperty("historicalRecordsRetained").ValueKind != JsonValueKind.True) return false;
        var a = c.GetProperty("admitted");
        if (a.ValueKind != JsonValueKind.Array) return false;
        foreach (var x in a.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.String || x.GetString() is not { } src || !DiscoverySources.Contains(src) || admitted.Contains(src)) return false;
            admitted.Add(src);
        }
        var ex = c.GetProperty("excludedBySource");
        if (ex.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in ex.EnumerateObject())
            if (!seen.Add(p.Name) || !DiscoverySources.Contains(p.Name) || admitted.Contains(p.Name) || !Count(p.Value, out var n) || n == 0) return false;
        return true;
    }

    // Exact contract: any deviation refuses the whole snapshot (returns null); nothing is silently truncated.
    public static Snapshot? Parse(JsonElement data, string market, DateTimeOffset nowUtc)
    {
        var v2 = S(data, "schema") == SchemaV2;
        List<string>? admitted = null;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("classification", out var cls))
        {
            if (!v2 || !Keys(data, TopKeysProduction) || !ProductionClassification(cls, out var a)) return null;
            admitted = a;
        }
        if (!Markets.Contains(market) || (admitted is null && !Keys(data, TopKeys)) || (S(data, "schema") != Schema && !v2) || S(data, "market") != market
            || S(data, "consent") != "NONE_RESEARCH_LEADS_ONLY" || data.GetProperty("outreachAuthorized").ValueKind != JsonValueKind.False
            || !Utc(S(data, "generatedAt"), out var generated) || generated > nowUtc.AddMinutes(1) || nowUtc - generated > MaxAge) return null;
        var rows = data.GetProperty("leads");
        var summary = data.GetProperty("summary");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaxLeads || !Keys(summary, v2 ? SummaryKeysV2 : SummaryKeys)
            || !Count(summary.GetProperty("matched"), out var matched) || !Count(summary.GetProperty("listed"), out var listed)
            || listed != rows.GetArrayLength() || matched < listed
            || summary.GetProperty("truncated").ValueKind != (matched > MaxLeads ? JsonValueKind.True : JsonValueKind.False)
            || (matched > MaxLeads ? listed != MaxLeads : listed != matched)) return null;
        // Production rows are only those from admitted sources: with none admitted, nothing can match.
        if (admitted is { Count: 0 } && matched != 0) return null;
        var truncated = matched > MaxLeads;
        var byMarket = summary.GetProperty("byMarket");
        if (!Tally(byMarket, Markets, matched) || !Tally(summary.GetProperty("byIndustry"), Industries, matched)) return null;
        // One-market read: the market tally is exactly {market: matched} (or {} when nothing matched).
        if (byMarket.ValueKind == JsonValueKind.Object && (matched == 0 ? byMarket.EnumerateObject().Any()
            : byMarket.EnumerateObject().Count() != 1 || !byMarket.TryGetProperty(market, out var own) || own.GetInt32() != matched)) return null;
        var leads = new List<Lead>();
        foreach (var row in rows.EnumerateArray())
        {
            Guid? duplicateOf = null;
            if (v2)
            {
                var d = row.ValueKind == JsonValueKind.Object && row.TryGetProperty("duplicate_of", out var dv) ? dv : default;
                if (d.ValueKind == JsonValueKind.String && Guid.TryParseExact(d.GetString(), "D", out var canonical) && canonical != Guid.Empty) duplicateOf = canonical;
                else if (d.ValueKind != JsonValueKind.Null) return null;
            }
            if (!Keys(row, v2 ? RowKeysV2 : RowKeys) || !Guid.TryParseExact(S(row, "discovery_id"), "D", out var discovery) || discovery == Guid.Empty
                || duplicateOf == discovery
                || !Guid.TryParseExact(S(row, "review_id"), "D", out var review) || review == Guid.Empty
                || S(row, "market") != market || S(row, "verification") != "VERIFIED" || S(row, "classification") != "RESEARCH_LEAD"
                || S(row, "contact_data") is not ("COMPLETE" or "INCOMPLETE" or "NONE")
                || S(row, "contact_stage") is not { } stage || !Stages.Contains(stage)
                || S(row, "industry") is not { } industry || !Industries.Contains(industry)
                || !Utc(S(row, "observed_at_utc"), out var observed) || observed > generated) return null;
            leads.Add(new(discovery, review, market, industry, stage, S(row, "contact_data")!, observed, duplicateOf));
        }
        if (leads.Select(x => x.DiscoveryId).Distinct().Count() != leads.Count) return null;
        int? distinct = null;
        if (v2)
        {
            // A listed representative is itself canonical (no chains); exact counts only when every row was read.
            var byId = leads.ToDictionary(l => l.DiscoveryId);
            if (leads.Any(l => l.DuplicateOf is Guid rep && byId.TryGetValue(rep, out var listedLead) && listedLead.DuplicateOf is not null)) return null;
            var dist = summary.GetProperty("distinctBusinesses");
            if (dist.ValueKind == JsonValueKind.Null)
            {
                if (matched <= ProducerMaxRows) return null;
            }
            else
            {
                if (matched > ProducerMaxRows || !Count(dist, out var n) || n > matched || (matched > 0 && n == 0)) return null;
                // Untruncated: every lead was listed, so the count and every representative are checkable here.
                if (!truncated && (n != leads.Count(l => l.DuplicateOf is null)
                    || leads.Any(l => l.DuplicateOf is Guid target && !byId.ContainsKey(target)))) return null;
                distinct = n;
            }
        }
        // Untruncated: grouped totals must equal the listed rows exactly, key by key.
        if (!truncated && (!SameTally(summary.GetProperty("byMarket"), leads.GroupBy(l => l.Market))
            || !SameTally(summary.GetProperty("byIndustry"), leads.GroupBy(l => l.Industry)))) return null;
        return new(market, generated, matched, matched > MaxLeads, leads,
            JsonNode.Parse(summary.GetProperty("byMarket").GetRawText()), JsonNode.Parse(summary.GetProperty("byIndustry").GetRawText()), v2, distinct, admitted);
    }

    // Per lead: an industry shortlist of verified same-market creators with available inventory AND active
    // reviewed industry evidence for the lead's industry (ranked in the database before the cap), plus the
    // market-only fallback, clearly labelled. Null supply = read failed or schema absent (unknown, not none).
    // Nothing here is a commercial match, consent, quote or placement.
    public static IReadOnlyList<object> Match(Snapshot snapshot, Supply? market, IReadOnlyDictionary<string, Supply?>? industry = null) =>
        snapshot.Leads.Select(l =>
        {
            Supply? evidenced = null;
            var fit = l.Industry == "OTHER" ? "NOT_APPLICABLE_OTHER"
                : industry is null || !industry.TryGetValue(l.Industry, out evidenced) || evidenced is null ? "UNAVAILABLE"
                : evidenced.Candidates.Count > 0 ? "EVIDENCED" : "NOT_EVIDENCED";
            return (object)new
            {
                discoveryId = l.DiscoveryId, reviewId = l.ReviewId, market = l.Market, industry = l.Industry,
                contactStage = l.ContactStage, contactData = l.ContactData, observedAtUtc = l.ObservedAtUtc,
                classification = "RESEARCH_LEAD", consent = "NONE",
                // v2 only: the lead's canonical business; null when it is its own representative or identity is unknown (v1).
                duplicateOf = l.DuplicateOf,
                industryFit = fit,
                industryCandidates = fit == "EVIDENCED" ? Shortlist(evidenced!) : null,
                industryCandidateBasis = fit != "EVIDENCED" ? null : evidenced!.Complete
                    ? "MARKET_AND_EVIDENCED_INDUSTRY_ALL_AVAILABLE" : "MARKET_AND_EVIDENCED_INDUSTRY_TOP_" + MaxCandidates + "_BY_AVAILABLE_SLOTS",
                candidateCreators = market is null ? null : Shortlist(market),
                candidateBasis = market is null ? "CREATOR_SUPPLY_UNAVAILABLE"
                    : market.Candidates.Count == 0 ? "NO_VERIFIED_AVAILABLE_INVENTORY_IN_MARKET"
                    : market.Complete ? "MARKET_ONLY_ALL_VERIFIED_AVAILABLE_INVENTORY" : "MARKET_ONLY_TOP_" + MaxCandidates + "_BY_AVAILABLE_SLOTS",
                commercialMatch = false
            };
        }).ToArray();

    private static object[] Shortlist(Supply supply) => supply.Candidates.Select(c => (object)new { creatorId = c.CreatorId, name = c.Name,
        language = c.PrimaryLanguage, availableSlots = c.AvailableSlots }).ToArray();
}
