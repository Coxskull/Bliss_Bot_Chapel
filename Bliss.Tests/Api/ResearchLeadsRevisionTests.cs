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

    [Fact]
    public void Tracker_keeps_the_last_trusted_baseline_through_unknown_readings()
    {
        var tracker = new ResearchLeadsRevisionTracker();
        var known = ResearchLeadsRevision.Interpret(Ok(Data), "PH", Observed);
        Assert.Equal("BASELINE", tracker.Observe(known));
        Assert.Equal("UNKNOWN", tracker.Observe(ResearchLeadsRevision.Interpret(Ok(Data), "PH", Observed.AddMinutes(30))));
        Assert.Equal("UNKNOWN", tracker.Snapshot["PH"].Change);
        Assert.Equal("STALE", tracker.Snapshot["PH"].Last.Reason);
        Assert.Equal(Digest, tracker.Snapshot["PH"].LastKnown!.RevisionSha256);
        Assert.Equal("UNKNOWN", tracker.Observe(ResearchLeadsRevision.Interpret(Ok(Data.Replace("\"matched\":4", "\"matched\":5")), "PH", Observed)));
        Assert.Equal("UNCHANGED", tracker.Observe(known));
        Assert.Equal("CHANGED", tracker.Observe(ResearchLeadsRevision.Interpret(Ok(Data.Replace(Digest, new string('b', 64))), "PH", Observed)));
        Assert.Equal("UNKNOWN", tracker.Observe(ResearchLeadsRevision.Interpret(Ok(Data), "US", Observed)));
        Assert.False(tracker.Snapshot.ContainsKey("US"));
    }
}
