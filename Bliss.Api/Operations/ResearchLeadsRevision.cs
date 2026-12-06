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

// Per-market revision state for this process (a restart re-baselines: at most one extra idempotent reconsideration).
// Bounded: one entry per allowed market. Following the #509 contract, a CHANGED (or first, BASELINE) digest is only
// "consumed" after research_leads for that market has actually been re-read and parsed exactly and agrees with the
// revision (same leads schema and matched count). A failed or disagreeing re-read leaves the consumed baseline where it
// was, so the next poll sees the change again and retries. Every observation carries its own clock reading.
public sealed class ResearchLeadsRevisionTracker(Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    public sealed record Reread(string Status, string? Reason, DateTimeOffset AtUtc, int? Matched, int? Listed, string? EvidenceSha256);
    // Last: newest observation (may be UNKNOWN). Change: its comparison with Consumed. Consumed: last digest whose leads
    // were re-read successfully. LastReread: newest re-read attempt.
    public sealed record MarketState(ResearchLeadsRevision.Reading Last, string Change, ResearchLeadsRevision.Reading? Consumed, Reread? LastReread);
    // Read-time view: a KNOWN observation older than MaxAge (or from the future) is reported as UNKNOWN/STALE now; the
    // historical observation stays visible separately.
    public sealed record MarketView(string Market, string Status, string? Reason, string Change, ResearchLeadsRevision.Reading? Observation,
        ResearchLeadsRevision.Reading? Consumed, Reread? LastReread);

    private readonly ConcurrentDictionary<string, MarketState> markets = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, MarketState> Snapshot => new Dictionary<string, MarketState>(markets);

    public MarketView View(string market, DateTimeOffset nowUtc)
    {
        if (!markets.TryGetValue(market, out var s)) return new(market, "UNKNOWN", "NOT_OBSERVED", "UNKNOWN", null, null, null);
        var age = nowUtc - s.Last.ObservedAtUtc;
        if (s.Last.Known && (age > ResearchLeadsRevision.MaxAge || age < -ResearchLeadsRevision.MaxClockSkew))
            return new(market, "UNKNOWN", "STALE", "UNKNOWN", s.Last, s.Consumed, s.LastReread);
        return new(market, s.Last.Status, s.Last.Reason, s.Change, s.Last, s.Consumed, s.LastReread);
    }

    // Records one revision reading. Returns the change relative to the consumed baseline. A CHANGED/BASELINE result
    // still needs ConsumeAfterReread to advance the baseline.
    public string Observe(ResearchLeadsRevision.Reading reading)
    {
        if (!ResearchLeadMatching.Markets.Contains(reading.Market)) return "UNKNOWN";
        var previous = markets.TryGetValue(reading.Market, out var s) ? s : null;
        var change = ResearchLeadsRevision.Compare(previous?.Consumed, reading);
        markets[reading.Market] = new(reading, change, previous?.Consumed, previous?.LastReread);
        return change;
    }

    // Applies a research_leads re-read for the newest observation of `market`. Consumes the digest only when the
    // snapshot parsed exactly and agrees with the revision; otherwise the baseline is unchanged (retry next poll).
    public bool ConsumeAfterReread(string market, GeminiFactoryInspectionReads.Observation? leads, DateTimeOffset atUtc, string? failure = null)
    {
        if (!markets.TryGetValue(market, out var s) || !s.Last.Known || s.Change is not ("CHANGED" or "BASELINE")) return false;
        ResearchLeadMatching.Snapshot? snapshot = null;
        if (failure is null && leads is { Status: "OK", Data: JsonElement d }) snapshot = ResearchLeadMatching.Parse(d, market, atUtc);
        string? reason = failure ?? (leads is null ? "NOT_READ" : leads.Status != "OK" ? leads.Reason ?? leads.Status
            : snapshot is null ? "RESEARCH_LEADS_CONTRACT_INVALID" : null);
        var schema = snapshot is null ? null : snapshot.CanonicalIdentity ? "alpha.research-leads/v2" : "alpha.research-leads/v1";
        if (reason is null && (schema != s.Last.LeadsSchema || snapshot!.Matched != s.Last.Matched)) reason = "REREAD_DISAGREES_WITH_REVISION";
        var reread = new Reread(reason is null ? "OK" : "FAILED", reason, atUtc, snapshot?.Matched, snapshot?.Leads.Count, leads?.EvidenceSha256);
        markets[market] = s with { Consumed = reason is null ? s.Last : s.Consumed, LastReread = reread };
        return reason is null;
    }

    // One bounded poll: per allowed market (7), read the revision; on CHANGED/BASELINE re-read research_leads once.
    // Any failure is recorded for that market (UNKNOWN / FAILED) and never stops the other markets. Returns the
    // markets whose change was consumed (leads re-read), which is the signal to reconsider.
    public async Task<IReadOnlyList<string>> PollAsync(Func<string, CancellationToken, Task<GeminiFactoryInspectionReads.Observation>> revision,
        Func<string, CancellationToken, Task<GeminiFactoryInspectionReads.Observation>> leads, CancellationToken ct)
    {
        var consumed = new List<string>();
        foreach (var market in ResearchLeadMatching.Markets.OrderBy(x => x, StringComparer.Ordinal))
        {
            ResearchLeadsRevision.Reading reading;
            try { var o = await revision(market, ct); reading = ResearchLeadsRevision.Interpret(o, market, now()); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { reading = new(market, "UNKNOWN", "POLL_FAILED", null, null, null, now(), null); }
            if (Observe(reading) is not ("CHANGED" or "BASELINE")) continue;
            GeminiFactoryInspectionReads.Observation? read = null; string? failure = null;
            try { read = await leads(market, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { failure = "REREAD_FAILED"; }
            if (ConsumeAfterReread(market, read, now(), failure)) consumed.Add(market);
        }
        return consumed;
    }

    public Task<IReadOnlyList<string>> PollAsync(GeminiFactoryInspectionReads reads, CancellationToken ct) =>
        PollAsync(reads.ResearchLeadsRevisionAsync, reads.ResearchLeadsAsync, ct);
}
