using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bliss.Api.Operations;

// AGM-019 Task 7: Bliss consumer of Factory `research_leads_revision` (alpha.research-leads-revision/v1, Factory #509),
// read through the existing Bliss channel (GeminiFactoryInspectionReads). A digest is a change token over the Factory's
// full verified research-lead set for one market: a change means only "re-read research_leads and reconsider". It is a
// research signal, never demand, consent, a match or permission to contact.
//
// Fail closed: a gap, non-OK envelope, any contract deviation, an incomplete snapshot (complete:false / null digest) or
// an observation older than MaxAge (or from the future) is UNKNOWN, and UNKNOWN is never reported as UNCHANGED.
// Digests are compared only for the same market and leadsSchema; a schema switch is a change by construction.
public static class ResearchLeadsRevision
{
    public const string Schema = "alpha.research-leads-revision/v1";
    public const string Consent = "NONE_RESEARCH_LEADS_ONLY";
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10), MaxClockSkew = TimeSpan.FromMinutes(1);
    private static readonly string[] Keys = ["schema", "generatedAt", "market", "leadsSchema", "matched", "complete", "revisionSha256",
        "latestObservedAt", "consent", "outreachAuthorized"];

    public sealed record Reading(string Market, string Status, string? Reason, string? LeadsSchema, int? Matched, string? RevisionSha256,
        DateTimeOffset ObservedAtUtc, string? EvidenceSha256)
    {
        public bool Known => Status == "KNOWN";
    }

    public static Reading Interpret(GeminiFactoryInspectionReads.Observation o, string market, DateTimeOffset nowUtc)
    {
        Reading Unknown(string reason) => new(market, "UNKNOWN", reason, null, null, null, o.ObservedAtUtc, o.EvidenceSha256);
        if (!ResearchLeadMatching.Markets.Contains(market)) return Unknown("MARKET_NOT_ALLOWED");
        if (o.Status != "OK" || o.Data is not JsonElement d) return Unknown(o.Reason ?? o.Status);
        if (o.ObservedAtUtc > nowUtc + MaxClockSkew) return Unknown("OBSERVATION_FROM_FUTURE");
        if (nowUtc - o.ObservedAtUtc > MaxAge) return Unknown("STALE");
        try
        {
            if (d.ValueKind != JsonValueKind.Object || !d.EnumerateObject().Select(p => p.Name).SequenceEqual(Keys)) return Unknown("CONTRACT_INVALID");
            string? S(string k) => d.GetProperty(k).ValueKind == JsonValueKind.String ? d.GetProperty(k).GetString() : null;
            var leadsSchema = S("leadsSchema");
            if (S("schema") != Schema || S("market") != market || leadsSchema is not ("alpha.research-leads/v1" or "alpha.research-leads/v2")
                || S("consent") != Consent || d.GetProperty("outreachAuthorized").ValueKind != JsonValueKind.False
                || !DateTimeOffset.TryParse(S("generatedAt"), CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                || d.GetProperty("matched").ValueKind != JsonValueKind.Number || !d.GetProperty("matched").TryGetInt32(out var matched) || matched < 0
                || d.GetProperty("complete").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Unknown("CONTRACT_INVALID");
            var latest = d.GetProperty("latestObservedAt");
            if (latest.ValueKind != JsonValueKind.Null
                && (latest.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(latest.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
                return Unknown("CONTRACT_INVALID");
            var digest = d.GetProperty("revisionSha256");
            if (d.GetProperty("complete").ValueKind == JsonValueKind.False)
                return digest.ValueKind == JsonValueKind.Null ? Unknown("INCOMPLETE_SNAPSHOT") : Unknown("CONTRACT_INVALID");
            if (digest.ValueKind != JsonValueKind.String || !Regex.IsMatch(digest.GetString()!, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant)
                || matched > 500) return Unknown("CONTRACT_INVALID");
            return new(market, "KNOWN", null, leadsSchema, matched, digest.GetString(), o.ObservedAtUtc, o.EvidenceSha256);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { return Unknown("CONTRACT_INVALID"); }
    }

    // BASELINE: first known reading (nothing to compare). CHANGED: different digest or leadsSchema. UNCHANGED: same market,
    // schema, digest and count. UNKNOWN: current reading unknown, or an equal digest with a different count (impossible
    // for a complete snapshot, so the pair is not trusted).
    public static string Compare(Reading? previousKnown, Reading current)
    {
        if (!current.Known) return "UNKNOWN";
        if (previousKnown is null || !previousKnown.Known) return "BASELINE";
        if (previousKnown.Market != current.Market || previousKnown.LeadsSchema != current.LeadsSchema
            || previousKnown.RevisionSha256 != current.RevisionSha256) return "CHANGED";
        return previousKnown.Matched == current.Matched ? "UNCHANGED" : "UNKNOWN";
    }
}

// Per-market last known digest and last observation, for this process only (a restart re-baselines, which at most
// causes one extra idempotent reconsideration pass). Bounded: one entry per allowed market.
public sealed class ResearchLeadsRevisionTracker
{
    public sealed record MarketState(ResearchLeadsRevision.Reading Last, string Change, ResearchLeadsRevision.Reading? LastKnown);
    private readonly ConcurrentDictionary<string, MarketState> markets = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, MarketState> Snapshot => new Dictionary<string, MarketState>(markets);

    public string Observe(ResearchLeadsRevision.Reading reading)
    {
        if (!ResearchLeadMatching.Markets.Contains(reading.Market)) return "UNKNOWN";
        var previous = markets.TryGetValue(reading.Market, out var s) ? s.LastKnown : null;
        var change = ResearchLeadsRevision.Compare(previous, reading);
        // An untrusted pair (UNKNOWN on a known reading) does not replace the stored baseline.
        var known = reading.Known && change != "UNKNOWN" ? reading : previous;
        markets[reading.Market] = new(reading, change, known);
        return change;
    }

    // Reads every allowed market once (bounded: 7 reads through the existing channel), returns the markets that changed.
    public async Task<IReadOnlyList<string>> PollAsync(GeminiFactoryInspectionReads reads, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var changed = new List<string>();
        foreach (var market in ResearchLeadMatching.Markets.OrderBy(x => x, StringComparer.Ordinal))
        {
            var reading = ResearchLeadsRevision.Interpret(await reads.ResearchLeadsRevisionAsync(market, ct), market, nowUtc);
            if (Observe(reading) == "CHANGED") changed.Add(market);
        }
        return changed;
    }
}
