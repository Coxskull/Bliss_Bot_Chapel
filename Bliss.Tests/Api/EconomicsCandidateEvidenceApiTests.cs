using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

// Synthetic API regression only. No external publisher, provider, or production data.
public sealed class EconomicsCandidateEvidenceApiTests : IClassFixture<BlissApiFactory>
{
    private readonly BlissApiFactory _factory;

    public EconomicsCandidateEvidenceApiTests(BlissApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Candidate_evidence_survives_queue_stage_exact_replay_and_readback_without_promotion()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            await new EconomicsDataSeeder(db).SeedAsync();
        }
        var client = _factory.CreateClient();
        var suffix = Guid.NewGuid().ToString("N");
        const string metric = "ADVERTISING_TARIFF_PER_SPOT_1_30S";
        var queue = new
        {
            geographicMarketId = EconomicsDataSeeder.ManilaId,
            metric,
            platform = "RADIO",
            inventorySlotType = "SYNTHETIC_SPOT",
            researchQuestion = "Synthetic tariff evidence test only.",
            requestedBy = "TEST_OPERATOR",
            sourceSystem = "TEST",
            idempotencyKey = $"evidence-run-{suffix}"
        };
        var queued = await client.PostAsJsonAsync("/api/economics/research-runs", queue);
        Assert.Equal(HttpStatusCode.Created, queued.StatusCode);
        using var queuedJson = JsonDocument.Parse(await queued.Content.ReadAsStringAsync());
        var runId = queuedJson.RootElement.GetProperty("id").GetGuid();

        var queueReplay = await client.PostAsJsonAsync("/api/economics/research-runs", queue);
        Assert.Equal(HttpStatusCode.OK, queueReplay.StatusCode);
        using var queueReplayJson = JsonDocument.Parse(await queueReplay.Content.ReadAsStringAsync());
        Assert.Equal(runId, queueReplayJson.RootElement.GetProperty("id").GetGuid());
        Assert.True(queueReplayJson.RootElement.GetProperty("isReplay").GetBoolean());

        const string raw = """
            {"durationSeconds":30,"denominator":"PER_SPOT","quantity":1,"minorUnitExponent":2,"rangeLowMinor":"12345","rangeHighMinor":"23456","observationDate":null,"sampleSize":null,"statisticalUncertainty":null,"priceAuthority":false}
            """;
        var stage = new
        {
            rangeLow = 123.45m,
            rangeHigh = 234.56m,
            currencyCode = "PHP",
            sourceName = "Synthetic publisher",
            sourceUrl = "https://example.test/synthetic-tariff",
            sourceType = "PUBLIC_WEB",
            retrievedAt = DateTime.UtcNow,
            confidenceLevel = "UNKNOWN",
            verificationStatus = "ESTIMATED",
            extractionModel = "TEST_MODEL",
            rawPayloadJson = raw,
            sourceSystem = "TEST",
            idempotencyKey = $"evidence-stage-{suffix}"
        };
        var path = $"/api/economics/research-runs/{runId}/candidates";
        var staged = await client.PostAsJsonAsync(path, stage);
        Assert.Equal(HttpStatusCode.OK, staged.StatusCode);
        using var stagedJson = JsonDocument.Parse(await staged.Content.ReadAsStringAsync());
        var candidateId = stagedJson.RootElement.GetProperty("candidates")[0].GetProperty("id").GetGuid();

        var replay = await client.PostAsJsonAsync(path, stage);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        using var replayJson = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        Assert.True(replayJson.RootElement.GetProperty("isReplay").GetBoolean());
        Assert.Equal(1, replayJson.RootElement.GetProperty("candidates").GetArrayLength());

        var readback = await client.GetAsync($"/api/economics/research-runs/{runId}");
        Assert.Equal(HttpStatusCode.OK, readback.StatusCode);
        using var readbackJson = JsonDocument.Parse(await readback.Content.ReadAsStringAsync());
        var run = readbackJson.RootElement;
        Assert.Equal(metric, run.GetProperty("metric").GetString());
        Assert.Equal("AWAITING_REVIEW", run.GetProperty("status").GetString());
        var candidate = run.GetProperty("candidates")[0];
        Assert.Equal(candidateId, candidate.GetProperty("id").GetGuid());
        Assert.Equal("STAGED", candidate.GetProperty("status").GetString());
        Assert.Equal("ESTIMATED", candidate.GetProperty("verificationStatus").GetString());
        Assert.Equal(123.45m, candidate.GetProperty("rangeLow").GetDecimal());
        Assert.Equal(234.56m, candidate.GetProperty("rangeHigh").GetDecimal());
        Assert.Equal("PHP", candidate.GetProperty("currencyCode").GetString());
        Assert.False(candidate.TryGetProperty("promotedObservationId", out _));
        using var evidence = JsonDocument.Parse(candidate.GetProperty("rawPayloadJson").GetString()!);
        Assert.Equal("PER_SPOT", evidence.RootElement.GetProperty("denominator").GetString());
        Assert.Equal(JsonValueKind.Null, evidence.RootElement.GetProperty("sampleSize").ValueKind);
        Assert.False(evidence.RootElement.GetProperty("priceAuthority").GetBoolean());

        using var finalScope = _factory.Services.CreateScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<BlissDbContext>();
        var stored = await finalDb.EconomicsResearchCandidates.SingleAsync(x => x.Id == candidateId);
        Assert.Equal(EconomicsDataSeeder.ManilaId, stored.GeographicMarketId);
        Assert.Null(stored.PromotedObservationId);
        Assert.Equal(1, await finalDb.EconomicsResearchCandidates.CountAsync(x => x.EconomicsResearchRunId == runId));
    }
}
