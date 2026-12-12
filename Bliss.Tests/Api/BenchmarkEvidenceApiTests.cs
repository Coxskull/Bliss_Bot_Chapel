using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Domain.Economics;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

// AGM-015 section 05 readback and replay over HTTP. Synthetic fixtures only (example.test); no real benchmark.
public sealed class BenchmarkEvidenceApiTests : IClassFixture<BlissApiFactory>
{
    private readonly BlissApiFactory _factory;

    public BenchmarkEvidenceApiTests(BlissApiFactory factory) => _factory = factory;

    [Fact]
    public async Task A_conflicting_request_under_a_used_key_is_409_and_an_exact_replay_is_200()
    {
        using (var scope = _factory.Services.CreateScope())
            await new EconomicsDataSeeder(scope.ServiceProvider.GetRequiredService<BlissDbContext>()).SeedAsync();
        var client = _factory.CreateClient();
        var key = "conflict-" + Guid.NewGuid().ToString("N");
        object Queue(string metric) => new
        {
            geographicMarketId = EconomicsDataSeeder.ManilaId, metric, platform = "PODCAST",
            researchQuestion = "Synthetic replay test only.", requestedBy = "TEST_OPERATOR", sourceSystem = "TEST", idempotencyKey = key
        };
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/economics/research-runs", Queue("SYNTHETIC_METRIC_A"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/economics/research-runs", Queue("SYNTHETIC_METRIC_A"))).StatusCode);
        var conflict = await client.PostAsJsonAsync("/api/economics/research-runs", Queue("SYNTHETIC_METRIC_B"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("IDEMPOTENCY_CONFLICT", await conflict.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_media_filter_pages_through_every_observation_instead_of_dropping_rows_beyond_the_scan_cap()
    {
        Guid evidenceObservation;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            await new EconomicsDataSeeder(db).SeedAsync();
            var market = new GeographicMarket
            {
                Id = Guid.NewGuid(), CountryCode = "PH", MarketCode = "PH-PAGE-" + Guid.NewGuid().ToString("N")[..8], CurrencyCode = "PHP",
                CreatedAt = DateTime.UtcNow
            };
            db.GeographicMarkets.Add(market);
            // 600 filler observations sort before any random id, pushing the evidence row past the first 500-row scan.
            for (var i = 1; i <= 600; i++)
                db.MarketBenchmarkObservations.Add(new MarketBenchmarkObservation
                {
                    Id = Guid.Parse($"00000000-0000-0000-0000-{i:000000000000}"), ResearchSourceId = EconomicsDataSeeder.TestSourceId,
                    GeographicMarketId = market.Id, Metric = "SYNTHETIC_FILLER", NumericValue = i, RetrievedAt = DateTime.UtcNow,
                    ConfidenceLevel = EconomicsConfidenceLevels.Low, VerificationStatus = ObservationVerificationStatuses.Estimated,
                    Notes = "Synthetic pagination filler.", CreatedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();

            var service = new EconomicsResearchService(db);
            const string metric = "PODCAST_HOST_READ_30S_PER_1000_DOWNLOADS";
            var run = await service.QueueAsync(new QueueEconomicsResearchCommand(market.Id, metric, null, "PODCAST", null,
                "Synthetic readback test only.", "TEST_OPERATOR", "TEST", "page-run-" + market.Id));
            var retrieved = DateTime.UtcNow.AddMinutes(-1);
            const string excerpt = "Host-read 30-second spots: $18 to $22 per 1,000 downloads in the first 30 days.";
            var doc = new JsonObject
            {
                ["schema"] = BenchmarkEvidenceProfile.Schema, ["metric"] = metric, ["sourceUrl"] = "https://example.test/page-rate-card",
                ["publisher"] = "Example (fixture)", ["publicationDate"] = null,
                ["benchmarkAsOf"] = new JsonObject { ["value"] = "2026", ["precision"] = "YEAR" },
                ["observedDate"] = retrieved.AddDays(-1).ToString("yyyy-MM-dd"), ["captureSha256"] = new string('c', 64), ["captureReference"] = null, ["excerpt"] = excerpt,
                ["excerptSha256"] = BenchmarkEvidenceProfile.Sha256(excerpt), ["evidence"] = excerpt, ["countryCode"] = "PH",
                ["sourceMarket"] = null, ["mediaChannel"] = "PODCAST_HOST_READ", ["durationSeconds"] = 30,
                ["denominator"] = new JsonObject { ["unit"] = "DOWNLOADS", ["count"] = 1000, ["windowDays"] = 30 }, ["currency"] = "USD",
                ["currencyBasis"] = "PUBLISHER_EXPLICIT", ["value"] = null, ["rangeLow"] = "18", ["rangeHigh"] = "22", ["sampleSize"] = null,
                ["reliability"] = "PUBLISHER_REPORTED_RANGE", ["uncertaintyKind"] = "RANGE_ONLY", ["uncertaintyValue"] = null,
                ["uncertaintyNote"] = null, ["calibrationVersion"] = "test-calibration/1", ["limitations"] = null, ["provenance"] = null,
            };
            var staged = await service.StageCandidateAsync(new StageEconomicsResearchCandidateCommand(run.Run.Id, null, 18, 22, "USD",
                "Example (fixture)", "https://example.test/page-rate-card", "PUBLISHED_RATE_CARD", null, retrieved,
                EconomicsConfidenceLevels.Medium, ObservationVerificationStatuses.Estimated, "TEST", doc.ToJsonString(), "SUPPLIER_RESEARCH",
                "page-stage-" + market.Id));
            var reviewed = await service.ReviewCandidateAsync(new ReviewEconomicsResearchCandidateCommand(Assert.Single(staged.Run.Candidates).Id,
                EconomicsResearchReviewDecisions.Accept, "INDEPENDENT_REVIEWER", "Synthetic", "TEST", "page-review-" + market.Id));
            evidenceObservation = Assert.Single(reviewed.Run.Candidates).PromotedObservationId!.Value;
            marketId = market.Id;
        }

        var client = _factory.CreateClient();
        var found = new List<Guid>();
        Guid? after = null;
        var pages = 0;
        do
        {
            var url = $"/api/economics/benchmark-evidence?marketId={marketId}&mediaChannel=PODCAST_HOST_READ" + (after is null ? "" : $"&after={after}");
            using var page = JsonDocument.Parse(await client.GetStringAsync(url));
            Assert.True(page.RootElement.GetProperty("scanned").GetInt32() <= 500);
            foreach (var item in page.RootElement.GetProperty("items").EnumerateArray())
            {
                found.Add(item.GetProperty("observationId").GetGuid());
                Assert.False(item.GetProperty("quoteAuthority").GetBoolean());
                // Record-typed profile: property casing follows the API's serializer settings.
                Assert.Equal("DOWNLOADS", Prop(Prop(item.GetProperty("evidenceProfile"), "denominator"), "unit").GetString());
                Assert.True(item.GetProperty("evidenceComplete").GetBoolean());
                Assert.Equal(2, item.GetProperty("currencyExponent").GetInt32());
            }
            // The API omits null fields (WhenWritingNull): no nextAfter means the scan is exhausted.
            after = page.RootElement.TryGetProperty("nextAfter", out var next) && next.ValueKind != JsonValueKind.Null ? next.GetGuid() : null;
            pages++;
        }
        while (after is not null && pages < 10);
        Assert.Equal(2, pages);
        Assert.Equal(new[] { evidenceObservation }, found);
    }

    [Fact]
    public async Task Explicit_reference_readback_rejects_incomplete_scope_and_missing_anchors()
    {
        var client = _factory.CreateClient();
        var partial = await client.GetAsync("/api/economics/benchmark-evidence?durationSeconds=120");
        Assert.Equal(HttpStatusCode.BadRequest, partial.StatusCode);
        Assert.Contains("LOCAL_CPM_SCOPE_REQUIRED", await partial.Content.ReadAsStringAsync());
        using (var scope = _factory.Services.CreateScope())
            await new EconomicsDataSeeder(scope.ServiceProvider.GetRequiredService<BlissDbContext>()).SeedAsync();
        var market = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            db.GeographicMarkets.Add(new GeographicMarket { Id = market, CountryCode = "PH",
                MarketCode = "PH-REF-" + market.ToString("N")[..8], CityName = "Synthetic City",
                CurrencyCode = "PHP", IsActive = true, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var response = await client.GetAsync($"/api/economics/benchmark-evidence?marketId={market}&mediaChannel=RADIO&anchor30Id={Guid.NewGuid()}&anchor60Id={Guid.NewGuid()}&durationSeconds=120&calibrationVersion=synthetic-v1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("LOCAL_CPM_ANCHORS_NOT_FOUND", body.RootElement.GetProperty("error").GetString());
        Assert.False(body.RootElement.GetProperty("quoteAuthority").GetBoolean());
    }

    [Fact]
    public async Task Reference_readback_uses_two_exact_stored_local_anchors_without_quote_authority()
    {
        var marketId = Guid.NewGuid();
        Guid a, b;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            await new EconomicsDataSeeder(db).SeedAsync();
            db.GeographicMarkets.Add(new GeographicMarket { Id = marketId, CountryCode = "PH",
                MarketCode = "PH-CAL-" + marketId.ToString("N")[..8], CityName = "Synthetic City",
                CurrencyCode = "PHP", IsActive = true, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            var service = new EconomicsResearchService(db);
            async Task<Guid> Anchor(int seconds, decimal cpm)
            {
                var metric = $"SYNTHETIC_RADIO_{seconds}S_ELIGIBLE_CPM";
                var retrieved = DateTime.UtcNow.AddMinutes(-1);
                var amount = cpm.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var excerpt = $"Synthetic fixture: {seconds}-second radio, PHP {amount} per 1,000 eligible impressions.";
                var doc = new JsonObject
                {
                    ["schema"] = BenchmarkEvidenceProfile.Schema, ["metric"] = metric,
                    ["sourceUrl"] = "https://example.test/local-cpm-" + seconds, ["publisher"] = "Fixture publisher",
                    ["publicationDate"] = null, ["benchmarkAsOf"] = new JsonObject { ["value"] = retrieved.ToString("yyyy-MM-dd"), ["precision"] = "DAY" },
                    ["observedDate"] = retrieved.ToString("yyyy-MM-dd"), ["captureSha256"] = new string('c', 64),
                    ["captureReference"] = null, ["excerpt"] = excerpt, ["excerptSha256"] = BenchmarkEvidenceProfile.Sha256(excerpt),
                    ["evidence"] = excerpt, ["countryCode"] = "PH", ["sourceMarket"] = "Synthetic City",
                    ["mediaChannel"] = "RADIO", ["durationSeconds"] = seconds,
                    ["denominator"] = new JsonObject { ["unit"] = "ELIGIBLE_IMPRESSIONS", ["count"] = 1000, ["windowDays"] = null },
                    ["currency"] = "PHP", ["currencyBasis"] = "PUBLISHER_EXPLICIT", ["value"] = amount,
                    ["rangeLow"] = null, ["rangeHigh"] = null, ["sampleSize"] = null, ["reliability"] = "PUBLISHER_STATED_PRICE",
                    ["uncertaintyKind"] = "NOT_REPORTED", ["uncertaintyValue"] = null, ["uncertaintyNote"] = null,
                    ["calibrationVersion"] = "synthetic-v1", ["limitations"] = "Synthetic test only.", ["provenance"] = null
                };
                var run = await service.QueueAsync(new QueueEconomicsResearchCommand(marketId, metric, null, "RADIO", null,
                    "Synthetic reference test.", "TEST_OPERATOR", "TEST", "cal-run-" + marketId + "-" + seconds));
                var staged = await service.StageCandidateAsync(new StageEconomicsResearchCandidateCommand(run.Run.Id, cpm, null, null, "PHP",
                    "Fixture publisher", "https://example.test/local-cpm-" + seconds, "PUBLISHED_RATE_CARD", null, retrieved,
                    EconomicsConfidenceLevels.Medium, ObservationVerificationStatuses.Estimated, "TEST", doc.ToJsonString(), "SUPPLIER_RESEARCH",
                    "cal-stage-" + marketId + "-" + seconds));
                var reviewed = await service.ReviewCandidateAsync(new ReviewEconomicsResearchCandidateCommand(Assert.Single(staged.Run.Candidates).Id,
                    EconomicsResearchReviewDecisions.Accept, "INDEPENDENT_REVIEWER", "Synthetic fixture only.", "TEST", "cal-review-" + marketId + "-" + seconds));
                return Assert.Single(reviewed.Run.Candidates).PromotedObservationId!.Value;
            }
            a = await Anchor(30, 80m);
            b = await Anchor(60, 100m);
        }
        var client = _factory.CreateClient();
        var url = $"/api/economics/benchmark-evidence?marketId={marketId}&mediaChannel=RADIO&anchor30Id={a}&anchor60Id={b}&durationSeconds=120&calibrationVersion=synthetic-v1";
        var estimatedResponse = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, estimatedResponse.StatusCode);
        Assert.Contains("LOCAL_CPM_ANCHORS_NOT_QUALIFIED", await estimatedResponse.Content.ReadAsStringAsync());

        // Test-only pre-existing qualified observation fixture. The production
        // review service deliberately disables VERIFIED promotion; do not enable
        // it to exercise the downstream read-only calculation.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            foreach (var id in new[] { a, b })
            {
                var observation = await db.MarketBenchmarkObservations.FindAsync(id);
                Assert.NotNull(observation);
                Assert.Equal(ObservationVerificationStatuses.Estimated, observation!.VerificationStatus);
                Assert.NotNull(observation.ResearchSourceId);
                var source = await db.ResearchSources.FindAsync(observation.ResearchSourceId!.Value);
                Assert.NotNull(source);
                observation.VerificationStatus = ObservationVerificationStatuses.Verified;
                source!.IsApproved = true;
            }
            await db.SaveChangesAsync();
        }
        var response = await client.GetAsync(url);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, responseBody);
        using var body = JsonDocument.Parse(responseBody);
        var root = body.RootElement;
        Assert.False(root.GetProperty("quoteAuthority").GetBoolean());
        var reference = root.GetProperty("reference");
        Assert.Equal(a, Prop(reference, "anchor30Id").GetGuid());
        Assert.Equal(b, Prop(reference, "anchor60Id").GetGuid());
        Assert.Equal("PHP", Prop(reference, "currency").GetString());
        Assert.InRange(Prop(reference, "referenceCpm").GetDecimal(), 124.9999m, 125.0001m);
    }

    private Guid marketId;

    private static JsonElement Prop(JsonElement e, string name) =>
        e.EnumerateObject().Single(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;
}
