using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Domain.Economics;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Tests.Persistence;

// AGM-015 section 05: Supplier Research benchmarks are lossless, evidence-bound, scope-bound and only VERIFIED by an
// independent review. All values are HYPOTHETICAL test fixtures (example.test sources); none is a real price or benchmark.
public sealed class BenchmarkEvidenceTests
{
    internal const string Url = "https://example.test/podcast-rate-card";
    private const string Publisher = "Example Podcast Network (fixture)";
    internal const string Metric = "PODCAST_HOST_READ_30S_PER_1000_DOWNLOADS";
    private const string Excerpt = "Fixture rate card. Host-read 30-second spots: $18 to $22 per 1,000 downloads in the first 30 days after release.";
    // Relative to the clock, so staging's "retrieved not in the future" rule holds on any runner.
    internal static readonly DateTime Retrieved = DateTime.UtcNow.AddMinutes(-1);
    private static readonly string Observed = Retrieved.AddDays(-1).ToString("yyyy-MM-dd");
    private const string Evidence = "Host-read 30-second spots: $18 to $22 per 1,000 downloads in the first 30 days after release.";

    private static JsonObject Doc() => new()
    {
        ["schema"] = BenchmarkEvidenceProfile.Schema, ["metric"] = Metric, ["sourceUrl"] = Url, ["publisher"] = Publisher,
        ["publicationDate"] = null, ["benchmarkAsOf"] = new JsonObject { ["value"] = "2026-06", ["precision"] = "MONTH" },
        ["observedDate"] = Observed, ["captureSha256"] = new string('a', 64), ["captureReference"] = null, ["excerpt"] = Excerpt,
        ["excerptSha256"] = BenchmarkEvidenceProfile.Sha256(Excerpt), ["evidence"] = Evidence, ["countryCode"] = "PH",
        ["sourceMarket"] = "Philippines (fixture)", ["mediaChannel"] = "PODCAST_HOST_READ", ["durationSeconds"] = 30,
        ["denominator"] = new JsonObject { ["unit"] = "DOWNLOADS", ["count"] = 1000, ["windowDays"] = 30 },
        ["currency"] = "USD", ["currencyBasis"] = "PUBLISHER_EXPLICIT", ["value"] = null, ["rangeLow"] = "18", ["rangeHigh"] = "22",
        ["sampleSize"] = null, ["reliability"] = "PUBLISHER_REPORTED_RANGE", ["uncertaintyKind"] = "RANGE_ONLY",
        ["uncertaintyValue"] = null, ["uncertaintyNote"] = "Publisher range only; no statistic stated.",
        ["calibrationVersion"] = "test-calibration/1", ["limitations"] = "Fixture only.", ["provenance"] = null,
    };

    internal static string Json(Action<JsonObject>? change = null)
    {
        var d = Doc();
        change?.Invoke(d);
        return d.ToJsonString();
    }

    private static BenchmarkEvidenceProfile P(string json) => BenchmarkEvidenceProfile.Parse(json).Profile!;

    // Cross-repo contract: the exact bytes emitted by the Factory adapter (alpha-shipping-yard-test
    // railway-factory-staging/supplier-benchmark-staging.mjs buildBlissStaging; pinned there as fixtures/agm015-bliss-benchmark-contract.json).
    private const string FactoryAdapterOutput =
        """{"schema":"alpha.supplier-research-benchmark/v1","metric":"PODCAST_HOST_READ_30S_PER1000_DOWNLOADS_W30","sourceUrl":"https://rates.example.test/podcast/2026","publisher":"Example Podcast Network","publicationDate":null,"benchmarkAsOf":{"value":"2026-11","precision":"MONTH"},"observedDate":"2026-12-01","captureSha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","captureReference":"hf215:fixture:fixture-card","excerpt":"Fixture. Host-read 30s: USD 1,800.00 to 2,400.50 per 1,000 downloads within 30 days.","excerptSha256":"6da7c6aa2347db08fe975283973863887051c0aef2e197806d9f32b2d8db177b","evidence":"Host-read 30s: USD 1,800.00 to 2,400.50 per 1,000 downloads within 30 days.","countryCode":"PH","sourceMarket":"Philippines","mediaChannel":"PODCAST_HOST_READ","durationSeconds":30,"denominator":{"unit":"DOWNLOADS","count":1000,"windowDays":30},"currency":"USD","currencyBasis":"PUBLISHER_EXPLICIT","value":null,"rangeLow":"1800.00","rangeHigh":"2400.50","sampleSize":null,"reliability":"PUBLISHER_REPORTED_RANGE","uncertaintyKind":"NOT_REPORTED","uncertaintyValue":null,"uncertaintyNote":"Not stated by the source.","calibrationVersion":"sr-cal-2026.12","limitations":"Fixture only.","provenance":null}""";

    [Fact]
    public void The_factory_adapter_output_parses_and_is_complete_for_verification()
    {
        var (profile, facts, errors) = BenchmarkEvidenceProfile.Parse(FactoryAdapterOutput);
        Assert.Empty(errors);
        Assert.Equal(new BenchmarkDenominator("DOWNLOADS", 1000, 30), profile!.Denominator);
        Assert.Equal("hf215:fixture:fixture-card", profile.CaptureReference);
        Assert.Equal((1800.00m, 2400.50m, "USD"), (facts!.RangeLow!.Value, facts.RangeHigh!.Value, facts.Currency));
        Assert.Empty(profile.MissingForVerified("PH", facts.Value, facts.RangeLow, facts.RangeHigh));
    }

    [Fact]
    public void The_document_is_lossless_and_never_relabels_the_source_denominator()
    {
        var (profile, facts, errors) = BenchmarkEvidenceProfile.Parse(Json());
        Assert.Empty(errors);
        Assert.Equal(("DOWNLOADS", 1000, 30), (profile!.Denominator.Unit, profile.Denominator.Count, profile.Denominator.WindowDays));
        Assert.Equal(("2026-06", "MONTH"), (profile.BenchmarkAsOf!.Value, profile.BenchmarkAsOf.Precision));
        Assert.Null(profile.PublicationDate);   // unknown stays unknown
        Assert.Equal((18m, 22m, "USD"), (facts!.RangeLow!.Value, facts.RangeHigh!.Value, facts.Currency));
        // Unknown geography and context-inferred currency are representable (and block verification, below).
        Assert.Empty(BenchmarkEvidenceProfile.Parse(Json(d => { d["countryCode"] = null; d["sourceMarket"] = null; })).Errors);
        Assert.Empty(BenchmarkEvidenceProfile.Parse(Json(d => d["currencyBasis"] = "CONTEXT_INFERRED")).Errors);
        Assert.Empty(BenchmarkEvidenceProfile.Parse(Json(d => d["mediaChannel"] = "RADIO_PODCAST_MIXED")).Errors);
        // Native tariff units and provenance from the reconciled Supplier Research union (synthetic values here).
        var tariff = P(Json(d =>
        {
            d["mediaChannel"] = "RADIO_APP_DISPLAY"; d["durationSeconds"] = null; d["reliability"] = "PRIMARY_PUBLISHED_TARIFF";
            d["denominator"] = new JsonObject { ["unit"] = "IMPRESSIONS_SOURCE_DEFINED", ["count"] = 100000, ["windowDays"] = null };
            d["provenance"] = new JsonObject { ["fixtureObservation"] = new JsonObject { ["id"] = "FIXTURE-1" } };
        }));
        Assert.Equal(new BenchmarkDenominator("IMPRESSIONS_SOURCE_DEFINED", 100000, null), tariff.Denominator);
        Assert.Empty(tariff.MissingForVerified("PH", null, 18, 22));   // display impressions are not timed
        Assert.Empty(BenchmarkEvidenceProfile.Parse(Json(d =>
            d["denominator"] = new JsonObject { ["unit"] = "SPOTS", ["count"] = 1, ["windowDays"] = null })).Errors);
    }

    [Theory]
    [InlineData("duplicate", "DUPLICATE_KEY:metric")]
    [InlineData("missing", "MISSING_KEY:limitations")]
    [InlineData("unknown", "UNKNOWN_KEY:contactEmail")]
    [InlineData("float", "RANGELOW_NOT_STRING")]
    [InlineData("exponent", "RANGELOW_NOT_EXACT_DECIMAL")]
    [InlineData("alteredPrice", "PRICE_NOT_IN_EVIDENCE:rangeHigh")]
    [InlineData("alteredExcerpt", "EXCERPT_DIGEST_MISMATCH")]
    [InlineData("evidenceElsewhere", "EVIDENCE_NOT_IN_EXCERPT")]
    [InlineData("basis", "CURRENCY_BASIS_INCONSISTENT")]
    [InlineData("future", "BENCHMARKASOF_AFTER_OBSERVATION")]
    [InlineData("precision", "BENCHMARKASOF_INVALID")]
    [InlineData("denominator", "UNIT_INVALID")]
    [InlineData("statistic", "UNCERTAINTY_VALUE_REQUIRED")]
    [InlineData("lowercaseMetric", "METRIC_NOT_UPPERCASE")]
    [InlineData("provenanceArray", "PROVENANCE_INVALID")]
    public void Strict_parse_refuses(string variant, string code)
    {
        var json = variant switch
        {
            "duplicate" => Json().Replace("\"metric\":", "\"metric\":\"OTHER\",\"metric\":", StringComparison.Ordinal),
            "missing" => Json(d => d.Remove("limitations")),
            "unknown" => Json(d => d["contactEmail"] = "x@example.test"),
            "float" => Json(d => d["rangeLow"] = 18),
            "exponent" => Json(d => d["rangeLow"] = "1.8e1"),
            // The regression ChatGPT asked for: an observation field altered under an unchanged excerpt and digest.
            "alteredPrice" => Json(d => d["rangeHigh"] = "25"),
            "alteredExcerpt" => Json(d => d["excerpt"] = Excerpt.Replace("$22", "$25", StringComparison.Ordinal)),
            "evidenceElsewhere" => Json(d => d["evidence"] = "Host-read 30-second spots: $18 to $22."),
            "basis" => Json(d => d["currency"] = null),
            "future" => Json(d => d["benchmarkAsOf"] = new JsonObject { ["value"] = Retrieved.AddDays(14).ToString("yyyy-MM-dd"), ["precision"] = "DAY" }),
            "precision" => Json(d => d["benchmarkAsOf"] = new JsonObject { ["value"] = "2026-11", ["precision"] = "DAY" }),
            "denominator" => Json(d => d["denominator"] = new JsonObject { ["unit"] = "CPM", ["count"] = 1000, ["windowDays"] = null }),
            "statistic" => Json(d => d["uncertaintyKind"] = "STANDARD_ERROR"),
            "provenanceArray" => Json(d => d["provenance"] = new JsonArray()),
            _ => Json(d => d["metric"] = "podcast"),
        };
        var (profile, _, errors) = BenchmarkEvidenceProfile.Parse(json);
        Assert.Null(profile);
        Assert.Contains(code, errors);
    }

    [Fact]
    public void A_verified_benchmark_needs_known_scope_currency_dates_uncertainty_and_calibration()
    {
        Assert.Empty(P(Json()).MissingForVerified("PH", null, 18, 22));
        Assert.Contains("GEOGRAPHY_UNKNOWN", P(Json(d => d["countryCode"] = null)).MissingForVerified("PH", null, 18, 22));
        Assert.Contains("GEOGRAPHY_MISMATCH", P(Json()).MissingForVerified("MY", null, 18, 22));
        Assert.Contains("CURRENCY_NOT_PUBLISHER_EXPLICIT", P(Json(d => d["currencyBasis"] = "CONTEXT_INFERRED")).MissingForVerified("PH", null, 18, 22));
        Assert.Contains("CURRENCY_REQUIRED", P(Json(d => d["currency"] = "XAU")).MissingForVerified("PH", null, 18, 22));   // not in the ISO table
        Assert.Contains("DURATION_SECONDS_REQUIRED", P(Json(d => d["durationSeconds"] = null)).MissingForVerified("PH", null, 18, 22));
        Assert.Empty(P(Json(d =>
        {
            d["durationSeconds"] = null;
            d["denominator"] = new JsonObject { ["unit"] = "MONTH", ["count"] = 1, ["windowDays"] = null };
        })).MissingForVerified("PH", null, 18, 22));
        Assert.Contains("BENCHMARK_DATE_REQUIRED", P(Json(d => d["benchmarkAsOf"] = null)).MissingForVerified("PH", null, 18, 22));
        Assert.Contains("UNCERTAINTY_KIND_REQUIRED", P(Json(d => d["uncertaintyKind"] = null)).MissingForVerified("PH", null, 18, 22));
        Assert.Contains("CALIBRATION_VERSION_REQUIRED", P(Json(d => d["calibrationVersion"] = null)).MissingForVerified("PH", null, 18, 22));
    }

    internal static QueueEconomicsResearchCommand Queue(string key, string metric = Metric) => new(
        EconomicsDataSeeder.ManilaId, metric, null, "PODCAST", null,
        "Collect podcast host-read benchmarks for this market.", "TEST_OPERATOR", "TEST", key);

    internal static StageEconomicsResearchCandidateCommand Stage(Guid runId, string key, string document, decimal low = 18, decimal high = 22,
        DateTime? retrievedAt = null) => new(
        runId, null, low, high, "USD", Publisher, Url, "PUBLISHED_RATE_CARD", null, retrievedAt ?? Retrieved,
        EconomicsConfidenceLevels.Medium, ObservationVerificationStatuses.Estimated, "SUPPLIER_RESEARCH_NORMALIZER_V1", document,
        "SUPPLIER_RESEARCH", key);

    internal static ReviewEconomicsResearchCandidateCommand Review(Guid candidateId, string decision, string reviewer, string key) =>
        new(candidateId, decision, reviewer, "Source, period, denominator and range checked against the cited page", "TEST", key);

    // Verified-path tests opt in explicitly; production keeps VERIFIED promotion off by default.
    internal static readonly EconomicsResearchOptions VerifiedEnabled = new(true);

    [Fact]
    public async Task Verified_promotion_is_off_by_default_and_estimated_acceptance_still_works()
    {
        await using var db = TestDb.CreateContext();
        await new EconomicsDataSeeder(db).SeedAsync();
        var service = new EconomicsResearchService(db);   // production default
        var run = await service.QueueAsync(Queue("default-off"));
        var candidate = Assert.Single((await service.StageCandidateAsync(Stage(run.Run.Id, "d1", Json()))).Run.Candidates);
        foreach (var decision in new[] { EconomicsResearchReviewDecisions.AcceptVerified, EconomicsResearchReviewDecisions.VerifyAndApproveSource })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ReviewCandidateAsync(Review(candidate.Id, decision, "INDEPENDENT_REVIEWER", "d-" + decision)));
            Assert.StartsWith("VERIFIED_PROMOTION_DISABLED", error.Message);
        }
        Assert.Empty(await db.EconomicsResearchReviewDecisions.ToListAsync());
        Assert.False(await db.ResearchSources.AnyAsync(x => x.SourceUrl == Url));
        var accepted = await service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.Accept, "INDEPENDENT_REVIEWER", "d-accept"));
        var observation = await db.MarketBenchmarkObservations.SingleAsync(x => x.Id == Assert.Single(accepted.Run.Candidates).PromotedObservationId);
        Assert.Equal(ObservationVerificationStatuses.Estimated, observation.VerificationStatus);
    }

    private static async Task<(BlissDbContext Db, EconomicsResearchService Service)> Setup()
    {
        var db = TestDb.CreateContext();
        await new EconomicsDataSeeder(db).SeedAsync();
        return (db, new EconomicsResearchService(db, VerifiedEnabled));
    }

    [Fact]
    public async Task Verification_needs_an_independent_reviewer_and_an_explicitly_approved_source()
    {
        var (db, service) = await Setup();
        await using var _ = db;
        var run = await service.QueueAsync(Queue("evidence-run"));
        var candidate = Assert.Single((await service.StageCandidateAsync(Stage(run.Run.Id, "c1", Json()))).Run.Candidates);

        var notIndependent = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.VerifyAndApproveSource, "test_operator", "r0")));
        Assert.StartsWith("REVIEWER_NOT_INDEPENDENT", notIndependent.Message);
        // Complete metadata never approves a source by itself.
        var unapproved = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.AcceptVerified, "INDEPENDENT_REVIEWER", "r1")));
        Assert.StartsWith("SOURCE_NOT_APPROVED", unapproved.Message);

        var reviewed = await service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.VerifyAndApproveSource, "INDEPENDENT_REVIEWER", "r2"));
        var promoted = Assert.Single(reviewed.Run.Candidates);
        var observation = await db.MarketBenchmarkObservations.Include(x => x.ResearchSource).SingleAsync(x => x.Id == promoted.PromotedObservationId);
        Assert.Equal(ObservationVerificationStatuses.Verified, observation.VerificationStatus);
        Assert.True(observation.ResearchSource!.IsApproved);
        Assert.Contains("explicitly approved the research source", observation.Notes);

        // A later benchmark from the now-approved source can be verified without re-approving it.
        var run2 = await service.QueueAsync(Queue("evidence-run-2"));
        var second = Assert.Single((await service.StageCandidateAsync(Stage(run2.Run.Id, "c2", Json(d => d["observedDate"] = Retrieved.AddDays(-2).ToString("yyyy-MM-dd"))))).Run.Candidates);
        var verified = await service.ReviewCandidateAsync(Review(second.Id, EconomicsResearchReviewDecisions.AcceptVerified, "INDEPENDENT_REVIEWER", "r3"));
        Assert.Equal(ObservationVerificationStatuses.Verified,
            (await db.MarketBenchmarkObservations.SingleAsync(x => x.Id == Assert.Single(verified.Run.Candidates).PromotedObservationId)).VerificationStatus);
    }

    [Fact]
    public async Task Unknown_geography_stages_but_cannot_be_verified_and_plain_acceptance_is_unchanged()
    {
        var (db, service) = await Setup();
        await using var _ = db;
        var run = await service.QueueAsync(Queue("unknown-geo"));
        var staged = Assert.Single((await service.StageCandidateAsync(Stage(run.Run.Id, "u1", Json(d => d["countryCode"] = null)))).Run.Candidates);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewCandidateAsync(Review(staged.Id, EconomicsResearchReviewDecisions.VerifyAndApproveSource, "INDEPENDENT_REVIEWER", "u2")));
        Assert.Contains("GEOGRAPHY_UNKNOWN", error.Message);
        Assert.Equal(EconomicsResearchCandidateStatuses.Staged, (await db.EconomicsResearchCandidates.AsNoTracking().SingleAsync(x => x.Id == staged.Id)).Status);

        var accepted = await service.ReviewCandidateAsync(Review(staged.Id, EconomicsResearchReviewDecisions.Accept, "INDEPENDENT_REVIEWER", "u3"));
        var plain = await db.MarketBenchmarkObservations.Include(x => x.ResearchSource)
            .SingleAsync(x => x.Id == Assert.Single(accepted.Run.Candidates).PromotedObservationId);
        Assert.Equal(ObservationVerificationStatuses.Estimated, plain.VerificationStatus);   // existing behaviour preserved
        Assert.False(plain.ResearchSource!.IsApproved);

        var legacyRun = await service.QueueAsync(Queue("legacy-run"));
        var legacy = Assert.Single((await service.StageCandidateAsync(Stage(legacyRun.Run.Id, "legacy", """{"note":"legacy extraction"}"""))).Run.Candidates);
        var legacyError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewCandidateAsync(Review(legacy.Id, EconomicsResearchReviewDecisions.VerifyAndApproveSource, "INDEPENDENT_REVIEWER", "l1")));
        Assert.StartsWith("EVIDENCE_PROFILE_INCOMPLETE", legacyError.Message);
    }

    [Theory]
    [InlineData("sourceUrl")]
    [InlineData("currency")]
    [InlineData("rangeLow")]
    [InlineData("metric")]
    [InlineData("countryCode")]
    [InlineData("observedDate")]
    public async Task A_document_outside_its_candidate_row_or_run_scope_is_refused_at_staging(string field)
    {
        var (db, service) = await Setup();
        await using var _ = db;
        var run = await service.QueueAsync(Queue("scope-" + field, field == "metric" ? "PODCAST_HOST_READ_60S_PER_1000_DOWNLOADS" : Metric));
        var command = field switch
        {
            "sourceUrl" => Stage(run.Run.Id, "s", Json(d => d["sourceUrl"] = "https://example.test/other")),
            "currency" => Stage(run.Run.Id, "s", Json()) with { CurrencyCode = "EUR" },
            "rangeLow" => Stage(run.Run.Id, "s", Json(), low: 17),
            "countryCode" => Stage(run.Run.Id, "s", Json(d => d["countryCode"] = "MY")),   // the run's market is PH
            "observedDate" => Stage(run.Run.Id, "s", Json(), retrievedAt: Retrieved.AddDays(-3)),
            _ => Stage(run.Run.Id, "s", Json()),
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StageCandidateAsync(command));
        Assert.Contains(field, error.Message);
        Assert.Empty(await db.EconomicsResearchCandidates.ToListAsync());
    }

    [Fact]
    public async Task Exact_replays_return_the_original_but_a_different_request_under_a_used_key_is_a_conflict()
    {
        var (db, service) = await Setup();
        await using var _ = db;
        var run = await service.QueueAsync(Queue("replay-run"));
        Assert.True((await service.QueueAsync(Queue("replay-run"))).IsReplay);
        var queueConflict = await Assert.ThrowsAsync<EconomicsIdempotencyConflictException>(() =>
            service.QueueAsync(Queue("replay-run", "PODCAST_HOST_READ_60S_PER_1000_DOWNLOADS")));
        Assert.Contains("metric", queueConflict.Message);

        var staged = await service.StageCandidateAsync(Stage(run.Run.Id, "replay-stage", Json()));
        // jsonb reorders keys and whitespace: a semantically identical payload is still an exact replay.
        var reordered = JsonSerializer.Serialize(JsonSerializer.Deserialize<SortedDictionary<string, JsonElement>>(Json()));
        var replay = await service.StageCandidateAsync(Stage(run.Run.Id, "replay-stage", reordered));
        Assert.True(replay.IsReplay);
        Assert.Equal(staged.ActionId, replay.ActionId);
        var otherRun = await service.QueueAsync(Queue("replay-run-other"));
        var crossRun = await Assert.ThrowsAsync<EconomicsIdempotencyConflictException>(() =>
            service.StageCandidateAsync(Stage(otherRun.Run.Id, "replay-stage", Json())));
        Assert.Contains("economicsResearchRunId", crossRun.Message);
        var payload = await Assert.ThrowsAsync<EconomicsIdempotencyConflictException>(() =>
            service.StageCandidateAsync(Stage(run.Run.Id, "replay-stage", Json(d => d["limitations"] = "changed"))));
        Assert.Contains("rawPayloadJson", payload.Message);
        Assert.Single(await db.EconomicsResearchCandidates.ToListAsync());

        var candidate = Assert.Single(staged.Run.Candidates);
        await service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.Accept, "INDEPENDENT_REVIEWER", "replay-review"));
        Assert.True((await service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.Accept, "INDEPENDENT_REVIEWER", "replay-review"))).IsReplay);
        var reviewConflict = await Assert.ThrowsAsync<EconomicsIdempotencyConflictException>(() =>
            service.ReviewCandidateAsync(Review(candidate.Id, EconomicsResearchReviewDecisions.Reject, "INDEPENDENT_REVIEWER", "replay-review")));
        Assert.Contains("decision", reviewConflict.Message);
        Assert.Single(await db.EconomicsResearchReviewDecisions.ToListAsync());
    }
}
