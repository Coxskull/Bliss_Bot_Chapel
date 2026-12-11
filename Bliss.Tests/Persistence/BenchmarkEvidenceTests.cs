using Bliss.Domain.Economics;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Tests.Persistence;

// AGM-015 section 05: Supplier Research benchmarks carry a complete evidence profile before they can be VERIFIED.
// All values are HYPOTHETICAL test fixtures (example.test sources); none is a real price or benchmark.
public sealed class BenchmarkEvidenceTests
{
    private const string Url = "https://example.test/podcast-host-read-benchmark";
    private const string Publisher = "Example Benchmark Publisher (fixture)";

    private static string Document(string? mediaChannel = "PODCAST", string durationSeconds = "30", string denominator = "PER_1000_ELIGIBLE_IMPRESSIONS",
        string start = "2026-01-01", string end = "2026-06-30", string uncertainty = "RANGE_ONLY", string calibration = "test-calibration/1",
        string currency = "USD", string low = "18", string high = "22", string extra = "") => $$"""
        {"schema":"alpha.supplier-research-benchmark/v1","sourceUrl":"{{Url}}","publisher":"{{Publisher}}",
         "mediaChannel":{{(mediaChannel is null ? "null" : "\"" + mediaChannel + "\"")}},"durationSeconds":{{durationSeconds}},
         "priceDenominator":"{{denominator}}","observationStart":"{{start}}","observationEnd":"{{end}}","sampleSize":null,
         "uncertaintyKind":"{{uncertainty}}","uncertaintyValue":null,"calibrationVersion":"{{calibration}}",
         "currency":"{{currency}}","value":null,"rangeLow":"{{low}}","rangeHigh":"{{high}}"{{extra}}}
        """;

    // Cross-repo contract: the exact bytes emitted by the Factory normalizer
    // (alpha-shipping-yard-test factory-readback/supplier-research-benchmark.mjs, default test fixture).
    private const string FactoryNormalizerOutput =
        """{"schema":"alpha.supplier-research-benchmark/v1","sourceUrl":"https://rates.example.test/radio/2026","publisher":"Example Rate Card Publisher","mediaChannel":"RADIO","durationSeconds":30,"priceDenominator":"PER_PLACEMENT","observationStart":"2026-09-01","observationEnd":"2026-09-30","sampleSize":12,"uncertaintyKind":"RANGE_ONLY","uncertaintyValue":null,"calibrationVersion":"sr-cal-2026.12","currency":"PHP","value":null,"rangeLow":"1800.00","rangeHigh":"2400.50","notes":null}""";

    [Fact]
    public void The_factory_normalizer_output_parses_and_is_complete_for_verification()
    {
        var (profile, facts, errors) = BenchmarkEvidenceProfile.Parse(FactoryNormalizerOutput);
        Assert.Empty(errors);
        Assert.Equal(("RADIO", 30, 12), (profile!.MediaChannel, profile.DurationSeconds, profile.SampleSize));
        Assert.Equal((1800.00m, 2400.50m, "PHP"), (facts!.RangeLow!.Value, facts.RangeHigh!.Value, facts.Currency));
        Assert.Empty(profile.MissingForVerified(facts.Value, facts.RangeLow, facts.RangeHigh, facts.Currency,
            new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void A_canonical_document_parses_strictly()
    {
        var (profile, facts, errors) = BenchmarkEvidenceProfile.Parse(Document());
        Assert.Empty(errors);
        Assert.Equal(("PODCAST", 30, "PER_1000_ELIGIBLE_IMPRESSIONS"), (profile!.MediaChannel, profile.DurationSeconds, profile.PriceDenominator));
        Assert.Equal((18m, 22m, "USD"), (facts!.RangeLow!.Value, facts.RangeHigh!.Value, facts.Currency));
        Assert.Empty(profile.MissingForVerified(null, 18m, 22m, "USD", new DateTime(2026, 12, 12)));

        Assert.Contains("UNKNOWN_KEY:price", BenchmarkEvidenceProfile.Parse(Document(extra: ",\"price\":\"1\"")).Errors);
        Assert.Contains("RANGELOW_NOT_STRING", BenchmarkEvidenceProfile.Parse(Document().Replace("\"rangeLow\":\"18\"", "\"rangeLow\":18")).Errors);   // no binary floats
        Assert.Contains("RANGELOW_NOT_EXACT_DECIMAL", BenchmarkEvidenceProfile.Parse(Document(low: "1e3")).Errors);
        Assert.Contains("MEDIA_CHANNEL_INVALID", BenchmarkEvidenceProfile.Parse(Document(mediaChannel: "CARRIER_PIGEON")).Errors);
        Assert.Contains("OBSERVATION_PERIOD_INVALID", BenchmarkEvidenceProfile.Parse(Document(start: "2026-07-01")).Errors);
        Assert.Contains("OBSERVATIONEND_NOT_ISO_DATE", BenchmarkEvidenceProfile.Parse(Document(end: "06/30/2026")).Errors);
        Assert.Contains("DURATION_SECONDS_INVALID", BenchmarkEvidenceProfile.Parse(Document(durationSeconds: "0")).Errors);
        Assert.False(BenchmarkEvidenceProfile.Declares("""{"indicator":"NY.GDP.PCAP.CD"}"""));
        Assert.True(BenchmarkEvidenceProfile.Declares(Document()));
    }

    [Fact]
    public void A_verified_benchmark_needs_every_section_05_field()
    {
        var at = new DateTime(2026, 12, 12);
        BenchmarkEvidenceProfile P(string doc) => BenchmarkEvidenceProfile.Parse(doc).Profile!;
        Assert.Contains("DURATION_SECONDS_REQUIRED", P(Document(durationSeconds: "null")).MissingForVerified(null, 18, 22, "USD", at));   // timed channel
        Assert.Empty(P(Document(durationSeconds: "null", denominator: "PER_MONTH")).MissingForVerified(null, 18, 22, "USD", at));          // periodic price
        Assert.Empty(P(Document(mediaChannel: "BILLBOARD", durationSeconds: "null", denominator: "PER_WEEK")).MissingForVerified(null, 18, 22, "USD", at));
        Assert.Contains("MEDIA_CHANNEL_REQUIRED", P(Document(mediaChannel: null)).MissingForVerified(null, 18, 22, "USD", at));
        Assert.Contains("PRICE_RANGE_REQUIRED_FOR_RANGE_ONLY", P(Document()).MissingForVerified(20, null, null, "USD", at));
        Assert.Contains("UNCERTAINTY_VALUE_REQUIRED", P(Document(uncertainty: "STANDARD_ERROR")).MissingForVerified(null, 18, 22, "USD", at));
        Assert.Contains("OBSERVATION_AFTER_RETRIEVAL", P(Document(end: "2026-12-31")).MissingForVerified(null, 18, 22, "USD", at));
        Assert.Contains("CURRENCY_REQUIRED", P(Document()).MissingForVerified(null, 18, 22, "XXX", at));   // not in the ISO 4217 table
        Assert.Contains("CURRENCY_REQUIRED", P(Document()).MissingForVerified(null, 18, 22, null, at));
        Assert.Contains("PRICE_REQUIRED", P(Document()).MissingForVerified(null, null, null, "USD", at));
    }

    private static QueueEconomicsResearchCommand Queue(string key) => new(
        EconomicsDataSeeder.ManilaId, "PODCAST_HOST_READ_CPM", null, "PODCAST", null,
        "Collect podcast host-read CPM benchmarks for this market.", "TEST_OPERATOR", "TEST", key);

    private static StageEconomicsResearchCandidateCommand Stage(Guid runId, string key, string document, decimal low = 18, decimal high = 22) => new(
        runId, null, low, high, "USD", Publisher, Url, "PUBLISHED_RATE_CARD", new DateOnly(2026, 7, 1), DateTime.UtcNow,
        EconomicsConfidenceLevels.Medium, ObservationVerificationStatuses.Estimated, "SUPPLIER_RESEARCH_NORMALIZER_V1", document,
        "SUPPLIER_RESEARCH", key);

    private static ReviewEconomicsResearchCandidateCommand Review(Guid candidateId, string decision, string reviewer, string key) =>
        new(candidateId, decision, reviewer, "Source, period, denominator and range checked against the cited page", "TEST", key);

    [Fact]
    public async Task Only_an_independent_review_of_a_complete_document_promotes_a_verified_benchmark_and_approves_its_source()
    {
        await using var db = TestDb.CreateContext();
        await new EconomicsDataSeeder(db).SeedAsync();
        var service = new EconomicsResearchService(db);
        var run = await service.QueueAsync(Queue("evidence-run"));
        var staged = await service.StageCandidateAsync(Stage(run.Run.Id, "evidence-candidate", Document()));
        var candidate = Assert.Single(staged.Run.Candidates);

        var notIndependent = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.AcceptVerified, "test_operator", "r0")));
        Assert.StartsWith("REVIEWER_NOT_INDEPENDENT", notIndependent.Message);

        var reviewed = await service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.AcceptVerified, "INDEPENDENT_REVIEWER", "r1"));
        var promoted = Assert.Single(reviewed.Run.Candidates);
        var observation = await db.MarketBenchmarkObservations.Include(x => x.ResearchSource).SingleAsync(x => x.Id == promoted.PromotedObservationId);
        Assert.Equal(ObservationVerificationStatuses.Verified, observation.VerificationStatus);
        Assert.True(observation.ResearchSource!.IsApproved);
        Assert.Equal((18m, 22m, "USD"), (observation.RangeLow!.Value, observation.RangeHigh!.Value, observation.CurrencyCode));
        Assert.Equal(EconomicsResearchReviewDecisions.AcceptVerified, Assert.Single(promoted.ReviewDecisions).Decision);
    }

    [Fact]
    public async Task Incomplete_or_legacy_evidence_cannot_be_verified_but_plain_acceptance_is_unchanged()
    {
        await using var db = TestDb.CreateContext();
        await new EconomicsDataSeeder(db).SeedAsync();
        var service = new EconomicsResearchService(db);
        var run = await service.QueueAsync(Queue("incomplete-run"));
        var incomplete = Assert.Single((await service.StageCandidateAsync(Stage(run.Run.Id, "incomplete", Document(durationSeconds: "null")))).Run.Candidates);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewCandidateAsync(Review(incomplete.Id, EconomicsResearchReviewDecisions.AcceptVerified, "INDEPENDENT_REVIEWER", "i1")));
        Assert.Contains("DURATION_SECONDS_REQUIRED", error.Message);
        Assert.Equal(EconomicsResearchCandidateStatuses.Staged, (await db.EconomicsResearchCandidates.AsNoTracking().SingleAsync(x => x.Id == incomplete.Id)).Status);

        var legacyRun = await service.QueueAsync(Queue("legacy-run"));
        var legacy = Assert.Single((await service.StageCandidateAsync(Stage(legacyRun.Run.Id, "legacy", """{"note":"legacy extraction"}"""))).Run.Candidates);
        var legacyError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewCandidateAsync(Review(legacy.Id, EconomicsResearchReviewDecisions.AcceptVerified, "INDEPENDENT_REVIEWER", "l1")));
        Assert.StartsWith("EVIDENCE_PROFILE_INCOMPLETE", legacyError.Message);
        var accepted = await service.ReviewCandidateAsync(Review(legacy.Id, EconomicsResearchReviewDecisions.Accept, "INDEPENDENT_REVIEWER", "l2"));
        var plain = await db.MarketBenchmarkObservations.Include(x => x.ResearchSource)
            .SingleAsync(x => x.Id == Assert.Single(accepted.Run.Candidates).PromotedObservationId);
        Assert.Equal(ObservationVerificationStatuses.Estimated, plain.VerificationStatus);   // existing behaviour preserved
        Assert.False(plain.ResearchSource!.IsApproved);
    }

    [Theory]
    [InlineData("https://example.test/other", "sourceUrl")]
    [InlineData("currency", "currency")]
    [InlineData("range", "rangeLow")]
    public async Task A_document_that_disagrees_with_its_candidate_row_is_refused_at_staging(string variant, string field)
    {
        await using var db = TestDb.CreateContext();
        await new EconomicsDataSeeder(db).SeedAsync();
        var service = new EconomicsResearchService(db);
        var run = await service.QueueAsync(Queue("mismatch-" + field));
        var command = variant switch
        {
            "currency" => Stage(run.Run.Id, "m-" + field, Document(currency: "EUR")),
            "range" => Stage(run.Run.Id, "m-" + field, Document(), low: 17, high: 22),
            _ => Stage(run.Run.Id, "m-" + field, Document().Replace(Url, variant)),
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StageCandidateAsync(command));
        Assert.Contains(field, error.Message);
        Assert.Empty(await db.EconomicsResearchCandidates.ToListAsync());
    }
}
