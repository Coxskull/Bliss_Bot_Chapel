using System.Text.Json;
using Bliss.Domain.Economics;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Bliss.Tests.Persistence.BenchmarkEvidenceTests;

namespace Bliss.Tests.Persistence;

/// <summary>
/// AGM-015 section 05 on real PostgreSQL (isolated schema per test): jsonb and timestamp round trips under exact replay,
/// conflicting replay, concurrent same-key staging, concurrent reviews, concurrent first promotion of one source URL,
/// rollback, and the readback query's keyset/subquery translation. Synthetic fixtures only (example.test).
/// CI requires BLISS_TEST_POSTGRES_CONNECTION; local runs without it return without exercising PostgreSQL.
/// </summary>
public sealed class BenchmarkEvidencePostgresTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _base;
        private readonly string _schema = $"bench_ci_{Guid.NewGuid():N}";
        public DbContextOptions<BlissDbContext> Options { get; }

        private Fixture(string baseConnection)
        {
            _base = baseConnection;
            Options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(baseConnection) { SearchPath = _schema }.ConnectionString).Options;
        }

        public static async Task<Fixture?> CreateAsync()
        {
            var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION");
            if (string.IsNullOrWhiteSpace(connection))
            {
                // Never report an unexecuted PostgreSQL integration test as passed in CI.
                Assert.False(string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase),
                    "BLISS_TEST_POSTGRES_CONNECTION must be configured for CI PostgreSQL coverage.");
                return null;
            }
            var fixture = new Fixture(connection);
            await using (var admin = new NpgsqlConnection(connection))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE SCHEMA \"{fixture._schema}\";";
                await create.ExecuteNonQueryAsync();
            }
            await using var setup = fixture.Context();
            await setup.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            await new EconomicsDataSeeder(setup).SeedAsync();
            return fixture;
        }

        public BlissDbContext Context() => new(Options);

        public async ValueTask DisposeAsync()
        {
            await using var admin = new NpgsqlConnection(_base);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE;";
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task<Guid> StagedCandidateAsync(Fixture f, string key, string? document = null)
    {
        await using var db = f.Context();
        var service = new EconomicsResearchService(db, VerifiedEnabled);
        var run = await service.QueueAsync(Queue("run-" + key));
        var staged = await service.StageCandidateAsync(Stage(run.Run.Id, "stage-" + key, document ?? Json()));
        return Assert.Single(staged.Run.Candidates).Id;
    }

    [Fact]
    public async Task Exact_replay_survives_jsonb_normalization_and_microsecond_timestamps_and_a_conflict_is_refused()
    {
        await using var f = await Fixture.CreateAsync();
        if (f is null) return;
        // Sub-microsecond ticks: PostgreSQL keeps microseconds, so the stored value differs from the submitted one.
        var retrieved = new DateTime(Retrieved.Ticks - Retrieved.Ticks % 10_000_000 + 1_234_567, DateTimeKind.Utc);
        var submitted = Json();
        Guid runId, candidateId;
        await using (var db = f.Context())
        {
            var service = new EconomicsResearchService(db, VerifiedEnabled);
            runId = (await service.QueueAsync(Queue("jsonb-run"))).Run.Id;
            var staged = await service.StageCandidateAsync(Stage(runId, "jsonb-stage", submitted, retrievedAt: retrieved));
            candidateId = staged.ActionId;
        }
        await using (var db = f.Context())
        {
            var stored = await db.EconomicsResearchCandidates.AsNoTracking().SingleAsync(x => x.Id == candidateId);
            Assert.NotEqual(submitted, stored.RawPayloadJson);   // jsonb reformatted and reordered the document
            Assert.NotEqual(retrieved.Ticks, stored.RetrievedAt.Ticks);   // microsecond truncation
            Assert.Empty(BenchmarkEvidenceProfile.Parse(stored.RawPayloadJson).Errors);   // still a valid canonical document

            var service = new EconomicsResearchService(db, VerifiedEnabled);
            var reordered = JsonSerializer.Serialize(JsonSerializer.Deserialize<SortedDictionary<string, JsonElement>>(submitted));
            var replay = await service.StageCandidateAsync(Stage(runId, "jsonb-stage", reordered, retrievedAt: retrieved));
            Assert.True(replay.IsReplay);
            Assert.Equal(candidateId, replay.ActionId);

            var conflict = await Assert.ThrowsAsync<EconomicsIdempotencyConflictException>(() =>
                service.StageCandidateAsync(Stage(runId, "jsonb-stage", Json(d => d["limitations"] = "changed"), retrievedAt: retrieved)));
            Assert.Contains("rawPayloadJson", conflict.Message);
            var late = await Assert.ThrowsAsync<EconomicsIdempotencyConflictException>(() =>
                service.StageCandidateAsync(Stage(runId, "jsonb-stage", submitted, retrievedAt: retrieved.AddMilliseconds(1))));
            Assert.Contains("retrievedAt", late.Message);
        }
        await using (var db = f.Context())
            Assert.Equal(1, await db.EconomicsResearchCandidates.CountAsync());
    }

    [Fact]
    public async Task Concurrent_same_key_staging_creates_exactly_one_candidate_and_the_loser_replays_on_retry()
    {
        await using var f = await Fixture.CreateAsync();
        if (f is null) return;
        Guid runId;
        await using (var db = f.Context())
            runId = (await new EconomicsResearchService(db, VerifiedEnabled).QueueAsync(Queue("race-run"))).Run.Id;
        var command = Stage(runId, "race-stage", Json());

        async Task<Exception?> Attempt()
        {
            await using var db = f.Context();
            try { await new EconomicsResearchService(db, VerifiedEnabled).StageCandidateAsync(command); return null; }
            catch (Exception ex) { return ex; }
        }
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(Attempt)));
        // Losers either saw the winner (replay) or hit the unique (SourceSystem, IdempotencyKey) index.
        Assert.All(outcomes.Where(x => x is not null), ex => Assert.IsType<DbUpdateException>(ex));
        await using (var db = f.Context())
        {
            Assert.Equal(1, await db.EconomicsResearchCandidates.CountAsync());
            Assert.True((await new EconomicsResearchService(db, VerifiedEnabled).StageCandidateAsync(command)).IsReplay);
        }
    }

    [Fact]
    public async Task Concurrent_reviews_of_one_candidate_record_exactly_one_decision()
    {
        await using var f = await Fixture.CreateAsync();
        if (f is null) return;
        var candidateId = await StagedCandidateAsync(f, "review-race");
        async Task<Exception?> Attempt(string decision, string key)
        {
            await using var db = f.Context();
            try { await new EconomicsResearchService(db, VerifiedEnabled).ReviewCandidateAsync(Review(candidateId, decision, "INDEPENDENT_REVIEWER", key)); return null; }
            catch (Exception ex) { return ex; }
        }
        var outcomes = await Task.WhenAll(
            Task.Run(() => Attempt(EconomicsResearchReviewDecisions.Accept, "race-accept")),
            Task.Run(() => Attempt(EconomicsResearchReviewDecisions.Reject, "race-reject")));
        Assert.Single(outcomes, x => x is null);
        // Serialized per run: the loser sees the committed decision (no deadlock, no unique-index race).
        var loser = Assert.Single(outcomes, x => x is not null)!;
        Assert.IsType<InvalidOperationException>(loser);
        Assert.Contains("Only STAGED", loser.Message);
        await using var check = f.Context();
        var decision = await check.EconomicsResearchReviewDecisions.AsNoTracking().SingleAsync();
        var candidate = await check.EconomicsResearchCandidates.AsNoTracking().SingleAsync(x => x.Id == candidateId);
        var observations = await check.MarketBenchmarkObservations.AsNoTracking().Where(x => x.Metric == Metric).ToListAsync();
        if (decision.Decision == EconomicsResearchReviewDecisions.Accept)
        {
            Assert.Equal(EconomicsResearchCandidateStatuses.Promoted, candidate.Status);
            Assert.Equal(candidate.PromotedObservationId, (Guid?)Assert.Single(observations).Id);
        }
        else
        {
            Assert.Equal(EconomicsResearchCandidateStatuses.Rejected, candidate.Status);
            Assert.Empty(observations);
        }
    }

    [Fact]
    public async Task Concurrent_same_key_reviews_record_one_decision_and_the_other_replays()
    {
        await using var f = await Fixture.CreateAsync();
        if (f is null) return;
        var candidateId = await StagedCandidateAsync(f, "review-replay");
        async Task<EconomicsResearchRunResult> Attempt()
        {
            await using var db = f.Context();
            return await new EconomicsResearchService(db, VerifiedEnabled).ReviewCandidateAsync(
                Review(candidateId, EconomicsResearchReviewDecisions.Accept, "INDEPENDENT_REVIEWER", "same-review-key"));
        }
        var results = await Task.WhenAll(Task.Run(Attempt), Task.Run(Attempt), Task.Run(Attempt));
        Assert.Single(results, x => !x.IsReplay);
        Assert.Equal(1, results.Select(x => x.ActionId).Distinct().Count());
        await using var check = f.Context();
        Assert.Equal(1, await check.EconomicsResearchReviewDecisions.CountAsync());
        Assert.Equal(1, await check.MarketBenchmarkObservations.CountAsync(x => x.Metric == Metric));
    }

    [Fact]
    public async Task Concurrent_first_promotions_of_one_source_url_create_one_approved_source()
    {
        await using var f = await Fixture.CreateAsync();
        if (f is null) return;
        var first = await StagedCandidateAsync(f, "source-a");
        var second = await StagedCandidateAsync(f, "source-b", Json(d => d["observedDate"] = Retrieved.AddDays(-2).ToString("yyyy-MM-dd")));
        async Task Verify(Guid candidateId, string key)
        {
            await using var db = f.Context();
            await new EconomicsResearchService(db, VerifiedEnabled).ReviewCandidateAsync(
                Review(candidateId, EconomicsResearchReviewDecisions.VerifyAndApproveSource, "INDEPENDENT_REVIEWER", key));
        }
        await Task.WhenAll(Task.Run(() => Verify(first, "verify-a")), Task.Run(() => Verify(second, "verify-b")));
        await using var check = f.Context();
        var source = await check.ResearchSources.AsNoTracking().SingleAsync(x => x.SourceUrl == Url);   // one, not two
        Assert.True(source.IsApproved);
        var verified = await check.MarketBenchmarkObservations.AsNoTracking().Where(x => x.Metric == Metric).ToListAsync();
        Assert.Equal(2, verified.Count);
        Assert.All(verified, o => Assert.Equal((ObservationVerificationStatuses.Verified, source.Id), (o.VerificationStatus, o.ResearchSourceId)));
    }

    [Fact]
    public async Task A_refused_or_rolled_back_review_leaves_no_trace_and_its_key_stays_usable()
    {
        await using var f = await Fixture.CreateAsync();
        if (f is null) return;
        var candidateId = await StagedCandidateAsync(f, "rollback");
        await using (var db = f.Context())
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => new EconomicsResearchService(db, VerifiedEnabled)
                .ReviewCandidateAsync(Review(candidateId, EconomicsResearchReviewDecisions.AcceptVerified, "INDEPENDENT_REVIEWER", "rb-1")));
            Assert.StartsWith("SOURCE_NOT_APPROVED", refused.Message);
        }
        await using (var db = f.Context())
        {
            // A caller's own transaction: the review joins it (and its source lock), and a rollback undoes everything.
            await using var outer = await db.Database.BeginTransactionAsync();
            await new EconomicsResearchService(db, VerifiedEnabled).ReviewCandidateAsync(
                Review(candidateId, EconomicsResearchReviewDecisions.VerifyAndApproveSource, "INDEPENDENT_REVIEWER", "rb-2"));
            await outer.RollbackAsync();
        }
        await using (var db = f.Context())
        {
            Assert.Equal(EconomicsResearchCandidateStatuses.Staged, (await db.EconomicsResearchCandidates.AsNoTracking().SingleAsync(x => x.Id == candidateId)).Status);
            Assert.Empty(await db.EconomicsResearchReviewDecisions.ToListAsync());
            Assert.False(await db.ResearchSources.AnyAsync(x => x.SourceUrl == Url));
            Assert.False(await db.MarketBenchmarkObservations.AnyAsync(x => x.Metric == Metric));
            var reviewed = await new EconomicsResearchService(db, VerifiedEnabled).ReviewCandidateAsync(
                Review(candidateId, EconomicsResearchReviewDecisions.VerifyAndApproveSource, "INDEPENDENT_REVIEWER", "rb-2"));
            Assert.False(reviewed.IsReplay);
        }
    }

    [Fact]
    public async Task Readback_pages_through_every_observation_on_postgres_with_the_evidence_parsed_from_jsonb()
    {
        await using var f = await Fixture.CreateAsync();
        if (f is null) return;
        var candidateId = await StagedCandidateAsync(f, "readback");
        await using (var db = f.Context())
        {
            await new EconomicsResearchService(db, VerifiedEnabled).ReviewCandidateAsync(
                Review(candidateId, EconomicsResearchReviewDecisions.VerifyAndApproveSource, "INDEPENDENT_REVIEWER", "readback-review"));
            for (var i = 0; i < 5; i++)
                db.MarketBenchmarkObservations.Add(new MarketBenchmarkObservation
                {
                    Id = Guid.NewGuid(), ResearchSourceId = EconomicsDataSeeder.TestSourceId, GeographicMarketId = EconomicsDataSeeder.ManilaId,
                    Metric = "SYNTHETIC_FILLER", NumericValue = i + 1, RetrievedAt = DateTime.UtcNow, ConfidenceLevel = EconomicsConfidenceLevels.Low,
                    VerificationStatus = ObservationVerificationStatuses.Estimated, Notes = "Synthetic filler.", CreatedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();
        }
        await using var read = f.Context();
        var all = await read.MarketBenchmarkObservations.CountAsync(x => x.GeographicMarketId == EconomicsDataSeeder.ManilaId);
        var seen = new List<BenchmarkEvidenceItem>();
        var matched = new List<BenchmarkEvidenceItem>();
        Guid? after = null;
        var scanned = 0;
        do
        {
            var page = await BenchmarkEvidenceReadback.PageAsync(read, EconomicsDataSeeder.ManilaId, null, after, scanLimit: 2);
            var filtered = await BenchmarkEvidenceReadback.PageAsync(read, EconomicsDataSeeder.ManilaId, "PODCAST_HOST_READ", after, scanLimit: 2);
            Assert.Equal(page.NextAfter, filtered.NextAfter);   // the filter never changes how far a page scans
            Assert.True(page.Scanned <= 2);
            scanned += page.Scanned;
            seen.AddRange(page.Items);
            matched.AddRange(filtered.Items);
            after = page.NextAfter;
        }
        while (after is not null);
        Assert.Equal(all, scanned);
        Assert.Equal(all, seen.Select(x => x.ObservationId).Distinct().Count());
        var evidence = Assert.Single(matched);
        Assert.Equal(ObservationVerificationStatuses.Verified, evidence.VerificationStatus);
        Assert.True(evidence.SourceApproved);
        Assert.True(evidence.EvidenceComplete);
        Assert.Equal(2, evidence.CurrencyExponent);
        Assert.Equal(new BenchmarkDenominator("DOWNLOADS", 1000, 30), evidence.EvidenceProfile!.Denominator);
        Assert.All(seen.Where(x => x.ObservationId != evidence.ObservationId), x => Assert.Equal(new[] { "NO_SUPPLIER_RESEARCH_DOCUMENT" }, x.EvidenceMissing));
    }
}
