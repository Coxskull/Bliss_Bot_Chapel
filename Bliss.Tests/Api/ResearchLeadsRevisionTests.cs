using System.Text;
using System.Text.Json;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

// AGM-019 Task 7: Bliss consumer of Factory research_leads_revision (#509). Fixture: the exact hosted body read once by
// the owner-authorized call in bridge receipt 7453538376 (its evidence SHA-256 f6eb8906… verifies below).
public sealed class ResearchLeadsRevisionTests
{
    private const string Data = """{"schema":"alpha.research-leads-revision/v1","generatedAt":"2026-12-06T07:14:32.111Z","market":"PH","leadsSchema":"alpha.research-leads/v2","matched":4,"complete":true,"revisionSha256":"75b36684c13a154e807c63bfd01f500bfb4d8ad3def65dcdb82c6ce54bf2ffc2","latestObservedAt":"2026-11-30T06:07:30.432Z","consent":"NONE_RESEARCH_LEADS_ONLY","outreachAuthorized":false}""";
    private const string Digest = "75b36684c13a154e807c63bfd01f500bfb4d8ad3def65dcdb82c6ce54bf2ffc2";
    private static readonly DateTimeOffset Observed = DateTimeOffset.Parse("2026-12-06T07:14:32.112Z");
    private static readonly Dictionary<string, string> Ph = new() { { "market", "PH" } };

    private static byte[] Hosted() => Encoding.UTF8.GetBytes(
        """{"schema":"alpha.engineering-inspection/v1","tool":"research_leads_revision","source":"factory","resource":{"market":"PH"},"observed_at_utc":"2026-12-06T07:14:32.112Z","status":"OK","reason":null,"data":"""
        + Data + ""","evidence_reference":"factory://research-leads-revision","evidence_sha256":"f6eb8906318c349ff2a876c3056ca346dbab23c28ae20e74004bdb618d0f00c9"}""");

    private static GeminiFactoryInspectionReads.Observation Ok(string data, DateTimeOffset? observed = null) =>
        new("factory", "research_leads_revision/PH", observed ?? Observed, "OK", null, JsonDocument.Parse(data).RootElement.Clone(),
            "factory://research-leads-revision", new string('e', 64));

    [Fact]
    public void Exact_hosted_receipt_verifies_and_reads_as_a_known_revision()
    {
        var o = GeminiFactoryInspectionReads.Parse(Hosted(), "research_leads_revision", "factory", Ph);
        Assert.Equal(("OK", "f6eb8906318c349ff2a876c3056ca346dbab23c28ae20e74004bdb618d0f00c9"), (o.Status, o.EvidenceSha256));
        var r = ResearchLeadsRevision.Interpret(o, "PH", Observed.AddMinutes(1));
        Assert.True(r.Known);
        Assert.Equal(("alpha.research-leads/v2", (int?)4, Digest), (r.LeadsSchema, r.Matched, r.RevisionSha256));
        // One changed byte fails the existing evidence check before interpretation.
        var altered = Hosted(); altered[Array.IndexOf(altered, (byte)'4', 300)] = (byte)'5';
        Assert.Equal("FACTORY_EVIDENCE_INVALID", GeminiFactoryInspectionReads.Parse(altered, "research_leads_revision", "factory", Ph).Reason);
        // Another market's resource is refused by the envelope check.
        Assert.Equal("FACTORY_EVIDENCE_INVALID", GeminiFactoryInspectionReads.Parse(Hosted(), "research_leads_revision", "factory",
            new Dictionary<string, string> { { "market", "RO" } }).Reason);
    }

    [Fact]
    public void Freshness_gaps_and_contract_deviations_are_unknown_never_unchanged()
    {
        Assert.Equal("STALE", ResearchLeadsRevision.Interpret(Ok(Data), "PH", Observed.AddMinutes(11)).Reason);
        Assert.Equal("OBSERVATION_FROM_FUTURE", ResearchLeadsRevision.Interpret(Ok(Data), "PH", Observed.AddMinutes(-2)).Reason);
        var gap = new GeminiFactoryInspectionReads.Observation("factory", "research_leads_revision/PH", Observed, "ERROR", "FACTORY_TIMEOUT", null, null, null);
        Assert.Equal(("UNKNOWN", "FACTORY_TIMEOUT"), (ResearchLeadsRevision.Interpret(gap, "PH", Observed).Status, ResearchLeadsRevision.Interpret(gap, "PH", Observed).Reason));
        Assert.Equal("MARKET_NOT_ALLOWED", ResearchLeadsRevision.Interpret(Ok(Data), "US", Observed).Reason);
        Assert.Equal("CONTRACT_INVALID", ResearchLeadsRevision.Interpret(Ok(Data), "RO", Observed).Reason);
        var incomplete = Data.Replace("\"complete\":true", "\"complete\":false").Replace("\"" + Digest + "\"", "null");
        Assert.Equal("INCOMPLETE_SNAPSHOT", ResearchLeadsRevision.Interpret(Ok(incomplete), "PH", Observed).Reason);
        foreach (var bad in new[]
        {
            Data.Replace("\"" + Digest + "\"", "null"),                                   // complete without a digest
            Data.Replace("\"complete\":true", "\"complete\":false"),                       // incomplete with a digest
            Data.Replace(Digest, Digest.ToUpperInvariant()),
            Data.Replace("\"outreachAuthorized\":false", "\"outreachAuthorized\":true"),
            Data.Replace("NONE_RESEARCH_LEADS_ONLY", "CONSENTED"),
            Data.Replace("alpha.research-leads/v2", "alpha.research-leads/v3"),
            Data.Replace("\"matched\":4", "\"matched\":-1"),
            Data.Replace("\"matched\":4", "\"matched\":501"),
            Data.Replace("revision/v1", "revision/v2"),
            Data.Replace("}", ",\"leadIds\":[]}"),
            Data.Replace("\"latestObservedAt\":\"2026-11-30T06:07:30.432Z\"", "\"latestObservedAt\":\"yesterday\""),
        })
        {
            var r = ResearchLeadsRevision.Interpret(Ok(bad), "PH", Observed);
            Assert.False(r.Known);
            Assert.Equal("UNKNOWN", ResearchLeadsRevision.Compare(ResearchLeadsRevision.Interpret(Ok(Data), "PH", Observed), r));
        }
    }

    [Fact]
    public void Digests_compare_only_within_market_and_leads_schema()
    {
        var known = ResearchLeadsRevision.Interpret(Ok(Data), "PH", Observed);
        Assert.Equal("BASELINE", ResearchLeadsRevision.Compare(null, known));
        Assert.Equal("UNCHANGED", ResearchLeadsRevision.Compare(known, known));
        var other = ResearchLeadsRevision.Interpret(Ok(Data.Replace(Digest, new string('a', 64))), "PH", Observed);
        Assert.Equal("CHANGED", ResearchLeadsRevision.Compare(known, other));
        var v1 = ResearchLeadsRevision.Interpret(Ok(Data.Replace("alpha.research-leads/v2", "alpha.research-leads/v1")), "PH", Observed);
        Assert.Equal("CHANGED", ResearchLeadsRevision.Compare(known, v1));
        // Same digest, different count: impossible for a complete snapshot, so not trusted.
        var miscounted = ResearchLeadsRevision.Interpret(Ok(Data.Replace("\"matched\":4", "\"matched\":5")), "PH", Observed);
        Assert.Equal("UNKNOWN", ResearchLeadsRevision.Compare(known, miscounted));
    }

    // research_leads v2 for PH with `matched` rows (all listed), generated at `at`.
    private static GeminiFactoryInspectionReads.Observation Leads(DateTimeOffset at, int matched = 4)
    {
        var rows = string.Join(",", Enumerable.Range(0, matched).Select(i => "{\"discovery_id\":\"" + new Guid(i + 1, 0, 0, new byte[8]) + "\",\"review_id\":\""
            + new Guid(i + 100, 0, 0, new byte[8]) + "\",\"market\":\"PH\",\"industry\":\"HOTEL\",\"contact_stage\":\"NOT_CONTACTED\",\"verification\":\"VERIFIED\","
            + "\"contact_data\":\"COMPLETE\",\"classification\":\"RESEARCH_LEAD\",\"observed_at_utc\":\"2026-11-30T06:07:30.432Z\",\"duplicate_of\":null}"));
        var json = "{\"schema\":\"alpha.research-leads/v2\",\"generatedAt\":\"" + at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) + "\",\"market\":\"PH\",\"leads\":[" + rows
            + "],\"summary\":{\"matched\":" + matched + ",\"listed\":" + matched + ",\"truncated\":false,\"distinctBusinesses\":" + matched
            + ",\"byMarket\":{\"PH\":" + matched + "},\"byIndustry\":{\"HOTEL\":" + matched + "}},\"consent\":\"NONE_RESEARCH_LEADS_ONLY\",\"outreachAuthorized\":false}";
        return new("factory", "research_leads/PH", at, "OK", null, JsonDocument.Parse(json).RootElement.Clone(), "factory://research-leads", new string('d', 64));
    }

    private sealed class Factory
    {
        public DateTimeOffset Clock = Observed;
        public string Digest = ResearchLeadsRevisionTests.Digest;
        public bool RevisionThrows, LeadsThrows;
        public int LeadsMatched = 4, LeadsReads;
        public Task<GeminiFactoryInspectionReads.Observation> Revision(string market, CancellationToken ct) =>
            RevisionThrows ? throw new HttpRequestException("down")
            : Task.FromResult(market == "PH" ? Ok(Data.Replace(ResearchLeadsRevisionTests.Digest, Digest), Clock)
                : new GeminiFactoryInspectionReads.Observation("factory", "research_leads_revision/" + market, Clock, "UNAVAILABLE", "NO_FIXTURE", null, null, null));
        public Task<GeminiFactoryInspectionReads.Observation> Leads(string market, CancellationToken ct)
        {
            LeadsReads++;
            return LeadsThrows ? throw new HttpRequestException("down") : Task.FromResult(ResearchLeadsRevisionTests.Leads(Clock, LeadsMatched));
        }
    }

    [Fact]
    public async Task Changed_digest_is_consumed_only_after_an_exact_agreeing_reread_and_retried_after_failure()
    {
        var f = new Factory();
        var tracker = new ResearchLeadsRevisionTracker(() => f.Clock);
        // First digest: BASELINE, re-read once, consumed. Other markets: UNKNOWN (gap), never re-read.
        Assert.Equal(new[] { "PH" }, await tracker.PollAsync(f.Revision, f.Leads, default));
        Assert.Equal(1, f.LeadsReads);
        Assert.Equal((Digest, "OK"), (tracker.Snapshot["PH"].Consumed!.RevisionSha256, tracker.Snapshot["PH"].LastReread!.Status));
        Assert.Equal(("UNKNOWN", "NO_FIXTURE"), (tracker.Snapshot["RO"].Last.Status, tracker.Snapshot["RO"].Last.Reason));
        // Unchanged digest: no re-read, nothing to reconsider.
        f.Clock = f.Clock.AddMinutes(1);
        Assert.Empty(await tracker.PollAsync(f.Revision, f.Leads, default));
        Assert.Equal(1, f.LeadsReads);
        // Digest changed past the 20 listed rows: the re-read returns the same listed leads, and it is still consumed
        // (reconsideration is not skipped because the visible rows look identical).
        f.Clock = f.Clock.AddMinutes(1); f.Digest = new string('a', 64);
        Assert.Equal(new[] { "PH" }, await tracker.PollAsync(f.Revision, f.Leads, default));
        Assert.Equal(new string('a', 64), tracker.Snapshot["PH"].Consumed!.RevisionSha256);
        // Failed re-read: the change is not consumed and is retried on the next poll.
        f.Clock = f.Clock.AddMinutes(1); f.Digest = new string('b', 64); f.LeadsThrows = true;
        Assert.Empty(await tracker.PollAsync(f.Revision, f.Leads, default));
        Assert.Equal(new string('a', 64), tracker.Snapshot["PH"].Consumed!.RevisionSha256);
        Assert.Equal(("FAILED", "REREAD_FAILED"), (tracker.Snapshot["PH"].LastReread!.Status, tracker.Snapshot["PH"].LastReread!.Reason));
        Assert.Equal("CHANGED", tracker.Snapshot["PH"].Change);
        // A re-read that disagrees with the revision (different matched count) is not consumed either.
        f.Clock = f.Clock.AddMinutes(1); f.LeadsThrows = false; f.LeadsMatched = 3;
        Assert.Empty(await tracker.PollAsync(f.Revision, f.Leads, default));
        Assert.Equal("REREAD_DISAGREES_WITH_REVISION", tracker.Snapshot["PH"].LastReread!.Reason);
        Assert.Equal(new string('a', 64), tracker.Snapshot["PH"].Consumed!.RevisionSha256);
        // Retry succeeds: consumed now.
        f.Clock = f.Clock.AddMinutes(1); f.LeadsMatched = 4;
        Assert.Equal(new[] { "PH" }, await tracker.PollAsync(f.Revision, f.Leads, default));
        Assert.Equal(new string('b', 64), tracker.Snapshot["PH"].Consumed!.RevisionSha256);
        Assert.Equal(f.Clock, tracker.Snapshot["PH"].LastReread!.AtUtc);
    }

    [Fact]
    public async Task Poll_failures_and_expiry_read_as_unknown_with_history_kept_separately()
    {
        var f = new Factory();
        var tracker = new ResearchLeadsRevisionTracker(() => f.Clock);
        await tracker.PollAsync(f.Revision, f.Leads, default);
        Assert.Equal(("KNOWN", "BASELINE"), (tracker.View("PH", f.Clock).Status, tracker.View("PH", f.Clock).Change));
        // Expired on read: no new poll for 11 minutes -> UNKNOWN/STALE now; the old observation remains as history.
        var stale = tracker.View("PH", f.Clock.AddMinutes(11));
        Assert.Equal(("UNKNOWN", "STALE", "UNKNOWN"), (stale.Status, stale.Reason, stale.Change));
        Assert.True(stale.Observation!.Known);
        Assert.Equal(Digest, stale.Consumed!.RevisionSha256);
        // Unexpected poll exception: every market gets its own UNKNOWN/POLL_FAILED at that poll's clock; baseline kept.
        f.Clock = f.Clock.AddMinutes(2); f.RevisionThrows = true;
        Assert.Empty(await tracker.PollAsync(f.Revision, f.Leads, default));
        foreach (var m in ResearchLeadMatching.Markets)
        {
            var v = tracker.View(m, f.Clock);
            Assert.Equal(("UNKNOWN", "POLL_FAILED", "UNKNOWN"), (v.Status, v.Reason, v.Change));
            Assert.Equal(f.Clock, v.Observation!.ObservedAtUtc);
        }
        Assert.Equal(Digest, tracker.Snapshot["PH"].Consumed!.RevisionSha256);
        Assert.Equal(("UNKNOWN", "NOT_OBSERVED"), (new ResearchLeadsRevisionTracker().View("PH", f.Clock).Status, new ResearchLeadsRevisionTracker().View("PH", f.Clock).Reason));
    }

    [Fact]
    public void Tracker_keeps_the_consumed_baseline_through_unknown_readings()
    {
        var tracker = new ResearchLeadsRevisionTracker();
        var known = ResearchLeadsRevision.Interpret(Ok(Data), "PH", Observed);
        Assert.Equal("BASELINE", tracker.Observe(known));
        Assert.True(tracker.ConsumeAfterReread("PH", Leads(Observed), Observed));
        Assert.Equal("UNKNOWN", tracker.Observe(ResearchLeadsRevision.Interpret(Ok(Data), "PH", Observed.AddMinutes(30))));
        Assert.Equal("STALE", tracker.Snapshot["PH"].Last.Reason);
        Assert.Equal(Digest, tracker.Snapshot["PH"].Consumed!.RevisionSha256);
        Assert.Equal("UNKNOWN", tracker.Observe(ResearchLeadsRevision.Interpret(Ok(Data.Replace("\"matched\":4", "\"matched\":5")), "PH", Observed)));
        Assert.Equal("UNCHANGED", tracker.Observe(known));
        // Not CHANGED/BASELINE: nothing to consume.
        Assert.False(tracker.ConsumeAfterReread("PH", Leads(Observed), Observed));
        Assert.Equal("CHANGED", tracker.Observe(ResearchLeadsRevision.Interpret(Ok(Data.Replace(Digest, new string('b', 64))), "PH", Observed)));
        Assert.Equal("UNKNOWN", tracker.Observe(ResearchLeadsRevision.Interpret(Ok(Data), "US", Observed)));
        Assert.False(tracker.Snapshot.ContainsKey("US"));
    }
}
