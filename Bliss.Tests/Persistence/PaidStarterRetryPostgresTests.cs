using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.Entities;
using Bliss.Domain.WeddingPlanner;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-019 Task 5, real PostgreSQL (disposable schema, no provider, no dispatch): the one bounded correction retry.
// Original reservation and QA stay immutable; the retry is refused while the original's billing is unresolved, uses its
// own key, binds the rejected original and the exact plan from its recorded QA, is idempotent, cannot be re-bound to a
// different plan, and the approved run for the output is whichever one PASSed.
public sealed class PaidStarterRetryPostgresTests
{
    private const string Output = "static_or_carousel_creative_1";

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var b in data) { crc ^= b; for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u); }
        return ~crc;
    }
    private static void Chunk(MemoryStream png, string type, byte[] payload)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(n, (uint)payload.Length); png.Write(n);
        var body = Encoding.ASCII.GetBytes(type).Concat(payload).ToArray(); png.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(n, Crc(body)); png.Write(n);
    }
    // A valid 8-bit grayscale 1024x1024 PNG (the generated-artwork shape QA requires).
    internal static byte[] Png(byte shade)
    {
        var raw = new byte[1024 * 1025];
        for (var row = 0; row < 1024; row++) Array.Fill(raw, shade, row * 1025 + 1, 1024);
        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Optimal, true)) z.Write(raw);
        using var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, 1024); BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), 1024); ihdr[8] = 8;
        Chunk(png, "IHDR", ihdr); Chunk(png, "IDAT", idat.ToArray()); Chunk(png, "IEND", []);
        return png.ToArray();
    }

    [CampaignAuthorityPostgresFact]
    public async Task One_bounded_retry_binds_the_rejected_original_and_its_exact_plan()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "starter_retry_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            Guid advertiser = Guid.NewGuid(), workspace = Guid.NewGuid(), brand = Guid.NewGuid(), brief = Guid.NewGuid(), rec = Guid.NewGuid();
            var accepted = new StarterServiceOffer.Accepted(advertiser, Guid.NewGuid(), workspace);
            var grant = new CampaignImageAuthorization.Grant(Guid.NewGuid(), new string('a', 64), Guid.NewGuid(), ControlledAiService.Hash("Approved recipe"), "Approved recipe");
            var ai = new ControlledAiOptions { Enabled = true, MaxCallsPerDay = 10, ImageReservationUsd = .25m, DailyBudgetUsd = 5m, TotalBudgetUsd = 5m };
            var now = DateTime.UtcNow;
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.Advertisers.Add(new Advertiser { Id = advertiser, Name = "Retry fixture", CreatedAt = now });
                db.WeddingPlannerWorkspaces.Add(new WeddingPlannerWorkspace { Id = workspace, AdvertiserId = advertiser, IsPrimary = true, Status = "ACTIVE",
                    SourceSystem = "RETRY_TEST", IdempotencyKey = "retry-" + workspace.ToString("N"), CreatedAt = now, UpdatedAt = now });
                db.WeddingPlannerBrandDna.Add(new WeddingPlannerBrandDna { Id = brand, WorkspaceId = workspace, Version = 1, Status = "CONFIRMED",
                    IdempotencyKey = "brand-" + brand.ToString("N"), CreatedAt = now });
                db.Add(new AcademyProductionBrief { Id = brief, WorkspaceId = workspace, BrandDnaId = brand, IdempotencyKey = "brief-" + brief.ToString("N"), CreatedAt = now });
                await db.SaveChangesAsync();
            }

            Guid originalId;
            await using (var db = new BlissDbContext(options))
            {
                await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                var (run, replay) = await PaidStarterReservation.Reserve(db, ai, accepted, grant, brief, rec, Output, "requester", default);
                await tx.CommitAsync();
                Assert.False(replay); originalId = run.Id;
            }
            // The original was generated and reviewed REVISE with ACA-6 reasons and a failed geography gate.
            var judgment = new PaidStarterArtworkReview.Judgment("REVISE", "PASS", "PASS", "PASS", "FAIL", false, "Flat and foreign.", ["FLAT_LIGHTING", "WEAK_CONTRAST"]);
            await using (var db = new BlissDbContext(options))
            {
                var run = await db.ControlledAiRuns.SingleAsync(x => x.Id == originalId);
                run.Status = "SUCCEEDED_PENDING_REVIEW"; run.OutputImage = Png(90);
                run.OutputSha256 = Convert.ToHexString(SHA256.HashData(run.OutputImage)).ToLowerInvariant();
                await db.SaveChangesAsync();
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = PaidStarterArtworkReview.Id(run.Id), AdvertiserId = advertiser, WorkspaceId = workspace,
                    Action = PaidStarterArtworkReview.Action, ActorType = "OPERATOR", ActorLabel = "reviewer", Outcome = "REVISE",
                    Detail = PaidStarterArtworkReview.Detail(run, judgment)!, OccurredAt = now });
                await db.SaveChangesAsync();
            }

            PaidStarterCorrectionPlan.Plan plan;
            await using (var db = new BlissDbContext(options))
            {
                var original = (await PaidStarterArtworkReview.Find(db, accepted, grant.CampaignId, rec, Output, default))!;
                plan = (await PaidStarterArtworkReview.CurrentPlan(db, accepted, original, default))!;
                Assert.Equal(PaidStarterCorrectionPlan.Held, plan.Status);
                // The original's billing is unresolved: no retry can be reserved (existing refusal, unchanged).
                await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                await Assert.ThrowsAsync<AiQuotaException>(() => PaidStarterReservation.ReserveRetry(db, ai, accepted, grant, original, plan, "requester", default));
                await tx.RollbackAsync();
            }
            await using (var db = new BlissDbContext(options))
            {
                var run = await db.ControlledAiRuns.SingleAsync(x => x.Id == originalId);
                run.CostStatus = PaidStarterCostReconciliation.Reconciled; run.ActualUsd = .2m;
                await db.SaveChangesAsync();
            }

            Guid retryId;
            await using (var db = new BlissDbContext(options))
            {
                var original = (await PaidStarterArtworkReview.Find(db, accepted, grant.CampaignId, rec, Output, default))!;
                await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                var (retry, replay) = await PaidStarterReservation.ReserveRetry(db, ai, accepted, grant, original, plan, "requester", default);
                await tx.CommitAsync();
                Assert.False(replay); retryId = retry.Id;
                Assert.Equal(PaidStarterReservation.RetryKey(accepted.VersionId, rec, Output), retry.IdempotencyKey);
                Assert.Equal(PaidStarterReservation.Held, retry.Status);
                var b = PaidStarterExecution.Parse(retry)!;
                Assert.Equal((1, (Guid?)originalId, PaidStarterCorrectionPlan.Sha256(plan)), (b.RevisionRound, b.RetryOfRunId, b.CorrectionPlanSha256));
                Assert.Equal(plan.CorrectionLines, b.CorrectionLines);
                // The provider input is the same approved recipe plus only the fixed correction lines.
                var input = System.Text.Json.JsonDocument.Parse(PaidStarterExecution.ProviderInput(b, grant)!).RootElement.GetProperty("productionRecipe").GetString()!;
                Assert.Contains("Approved recipe", input);
                Assert.All(plan.CorrectionLines, l => Assert.Contains(l, input));
                Assert.DoesNotContain("Flat and foreign", input);
                // Reservation audit binds the retry suffix exactly as execution recomputes it.
                Assert.True(await db.WeddingPlannerAuditEvents.AnyAsync(x => x.Action == "STARTER_PAID_ARTWORK_RESERVED"
                    && x.Detail == PaidStarterReservation.AuditDetail(retry.Id, b) && x.Detail!.EndsWith(":retry-1")));
            }
            await using (var db = new BlissDbContext(options))
            {
                var original = (await PaidStarterArtworkReview.Find(db, accepted, grant.CampaignId, rec, Output, default))!;
                await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                // Idempotent replay of the same plan; a different plan can never re-bind the one retry key.
                var (again, replay) = await PaidStarterReservation.ReserveRetry(db, ai, accepted, grant, original, plan, "requester", default);
                Assert.True(replay); Assert.Equal(retryId, again.Id);
                var other = plan with { CorrectionLines = [PaidStarterCorrectionPlan.CodeLines["QR_FAILURE"]] };
                await Assert.ThrowsAsync<WeddingPlannerConflictException>(() => PaidStarterReservation.ReserveRetry(db, ai, accepted, grant, original, other, "requester", default));
                await tx.RollbackAsync();
            }

            await using (var db = new BlissDbContext(options))
            {
                Assert.Equal(retryId, (await PaidStarterArtworkReview.FindRetry(db, accepted, grant.CampaignId, rec, Output, default))!.Id);
                Assert.Equal(originalId, (await PaidStarterArtworkReview.FindRun(db, accepted, grant.CampaignId, rec, Output, originalId, default))!.Id);
                Assert.Equal(retryId, (await PaidStarterArtworkReview.FindRun(db, accepted, grant.CampaignId, rec, Output, retryId, default))!.Id);
                Assert.Null(await PaidStarterArtworkReview.FindRun(db, accepted, grant.CampaignId, rec, Output, Guid.NewGuid(), default));
                Assert.Null(await PaidStarterArtworkReview.FindRun(db, accepted, grant.CampaignId, rec, "static_or_carousel_creative_2", retryId, default));
                var retry = await db.ControlledAiRuns.AsNoTracking().SingleAsync(x => x.Id == retryId);
                Assert.True(await PaidStarterArtworkReview.RetryStillBound(db, accepted, retry, PaidStarterExecution.Parse(retry)!, default));
                // Nothing PASSed yet: no approved run for the output.
                Assert.Null(await PaidStarterArtworkReview.Approved(db, accepted, grant.CampaignId, rec, Output, default));
            }
            // The retry is generated and gets its own immutable QA: PASS.
            await using (var db = new BlissDbContext(options))
            {
                var retry = await db.ControlledAiRuns.SingleAsync(x => x.Id == retryId);
                retry.Status = "SUCCEEDED_PENDING_REVIEW"; retry.OutputImage = Png(200);
                retry.OutputSha256 = Convert.ToHexString(SHA256.HashData(retry.OutputImage)).ToLowerInvariant();
                await db.SaveChangesAsync();
                var pass = new PaidStarterArtworkReview.Judgment("PASS", "PASS", "PASS", "PASS", "PASS", false, "Corrected.");
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = PaidStarterArtworkReview.Id(retry.Id), AdvertiserId = advertiser, WorkspaceId = workspace,
                    Action = PaidStarterArtworkReview.Action, ActorType = "OPERATOR", ActorLabel = "reviewer", Outcome = "PASS",
                    Detail = PaidStarterArtworkReview.Detail(retry, pass)!, OccurredAt = now });
                await db.SaveChangesAsync();
            }
            await using (var db = new BlissDbContext(options))
            {
                var approved = await PaidStarterArtworkReview.Approved(db, accepted, grant.CampaignId, rec, Output, default);
                Assert.Equal(retryId, approved!.Id);
                // The original and its REVISE review are unchanged.
                var original = await db.ControlledAiRuns.AsNoTracking().SingleAsync(x => x.Id == originalId);
                Assert.False(await PaidStarterArtworkReview.Passed(db, accepted, original, default));
                Assert.Equal(PaidStarterReservation.Key(accepted.VersionId, rec, Output), original.IdempotencyKey);
                Assert.Equal(2, await db.ControlledAiRuns.CountAsync());
            }
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
