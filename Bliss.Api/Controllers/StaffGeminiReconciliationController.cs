using System.Data;
using System.Data.Common;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

// Records operator-reviewed provider billing on one terminal advisory receipt.
// No provider call. The receipt status, its reservation and the shared
// cumulative/day counters are never changed or released here.
[ApiController]
[Authorize]
[Route("api/internal/gemini-second-opinion/reconcile")]
public class StaffGeminiReconciliationController(BlissDbContext db, BlissAuthenticationOptions auth,
    IConfiguration config) : ControllerBase
{
    public sealed class Row
    {
        public string Status { get; set; } = "";
        public decimal ReservedUsd { get; set; }
        public decimal? ActualUsd { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
    }
    public sealed class Audit
    {
        public Guid ReceiptId { get; set; }
        public int Sequence { get; set; }
        public string Outcome { get; set; } = "";
        public decimal? PreviousActualUsd { get; set; }
        public decimal ActualUsd { get; set; }
        public decimal ReservedUsd { get; set; }
        public string EvidenceSha256 { get; set; } = "";
        public string DetailSha256 { get; set; } = "";
        public DateTime CreatedAt { get; set; }
    }
    private ConflictObjectResult Refused(string error) =>
        Conflict(new { error, providerCall = false, financialChange = false });

    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Reconcile(GeminiAdvisoryReconciliation.Input input, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        // Human staff only: a workload identity can read a receipt, never settle one.
        if (GeminiEngineeringWorkload.IsVerified(HttpContext) || !auth.StaffCreativePreparationRequested
            || !StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        var detail = GeminiAdvisoryReconciliation.Detail(input);
        if (detail is null) return BadRequest(new { error = "GEMINI_BILLING_PROOF_INSUFFICIENT", providerCall = false, financialChange = false });
        var permit = ControlledAiService.Hash(detail);
        if (config["GEMINI_RECONCILIATION_ENABLED"] != "YES"
            || !string.Equals(config["GEMINI_RECONCILIATION_PERMIT_SHA256"], permit, StringComparison.Ordinal))
            return Refused("GEMINI_EXACT_RECONCILIATION_PERMIT_REQUIRED");
        var id = input.ReceiptId;
        var actual = input.ActualUsd!.Value;
        var start = input.WindowStart!.Value.UtcDateTime;
        var end = input.WindowEnd!.Value.UtcDateTime;
        if (input.EvidenceCapturedAt!.Value.UtcDateTime > DateTime.UtcNow) return Refused("GEMINI_BILLING_PROOF_INSUFFICIENT");
        var actorHash = ControlledAiService.Hash(User.FindFirst("sub")!.Value);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!await db.Database.SqlQuery<bool>($"""
                SELECT to_regclass('"InternalGeminiAdvisoryReconciliations"') IS NOT NULL AS "Value"
                """).SingleAsync(ct))
                return Refused("GEMINI_RECONCILIATION_SCHEMA_REQUIRED");
            var receipt = await db.Database.SqlQuery<Row>($"""
                SELECT "Status","ReservedUsd","ActualUsd","CreatedAt","FinishedAt"
                FROM "InternalGeminiAdvisoryReceipts" WHERE "Id" = {id} FOR UPDATE
                """).SingleOrDefaultAsync(ct);
            if (receipt is null) return Refused("GEMINI_RECONCILIATION_RECEIPT_NOT_FOUND");
            var latest = await db.Database.SqlQuery<Audit>($"""
                SELECT "ReceiptId","Sequence","Outcome","PreviousActualUsd","ActualUsd","ReservedUsd",
                    "EvidenceSha256","DetailSha256","CreatedAt"
                FROM "InternalGeminiAdvisoryReconciliations" WHERE "ReceiptId" = {id}
                ORDER BY "Sequence" DESC LIMIT 1
                """).SingleOrDefaultAsync(ct);
            // An amount on the receipt always has its audit row; anything else is not ours to interpret.
            if (latest?.ActualUsd != receipt.ActualUsd) return Refused("GEMINI_RECONCILIATION_CONFLICT");
            if (latest is not null && latest.DetailSha256 == permit)
                return Ok(new { reconciliation = latest, replay = true, providerCall = false,
                    financialChange = false, reservationReleased = false, executionAuthorized = false });
            // A RESERVED receipt may still be in flight. The expected values make a
            // stale or repeated request with other evidence or another amount refuse.
            if (receipt.Status is not ("UNKNOWN" or "ANSWERED") || receipt.FinishedAt is not DateTime finished
                || receipt.Status != input.ExpectedStatus || receipt.ActualUsd != input.ExpectedActualUsd)
                return Refused("GEMINI_RECONCILIATION_CONFLICT");
            if (receipt.CreatedAt < start || finished >= end) return Refused("GEMINI_BILLING_WINDOW_MISMATCH");
            // Billing has no per-request line. A window shared with any other
            // advisory receipt cannot be attributed, so nothing is recorded.
            var others = await db.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
                WHERE "Id" <> {id} AND "CreatedAt" < {end} AND COALESCE("FinishedAt", 'infinity') >= {start}
                """).SingleAsync(ct);
            if (others != 0) return Refused("GEMINI_BILLING_ATTRIBUTION_AMBIGUOUS");
            var audit = new Audit
            {
                ReceiptId = id, Sequence = (latest?.Sequence ?? 0) + 1,
                Outcome = GeminiAdvisoryReconciliation.Status(actual, receipt.ReservedUsd),
                PreviousActualUsd = receipt.ActualUsd, ActualUsd = actual, ReservedUsd = receipt.ReservedUsd,
                EvidenceSha256 = input.EvidenceSha256, DetailSha256 = permit, CreatedAt = DateTime.UtcNow
            };
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "InternalGeminiAdvisoryReconciliations" ("ReceiptId","Sequence","Outcome","PreviousActualUsd",
                    "ActualUsd","ReservedUsd","EvidenceSha256","Detail","DetailSha256","ActorHash","CreatedAt")
                VALUES ({id},{audit.Sequence},{audit.Outcome},{audit.PreviousActualUsd},{actual},{audit.ReservedUsd},
                    {audit.EvidenceSha256},{detail},{permit},{actorHash},{audit.CreatedAt})
                """, ct);
            var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "ActualUsd" = {actual}
                WHERE "Id" = {id} AND "Status" = {receipt.Status} AND "ActualUsd" IS NOT DISTINCT FROM {receipt.ActualUsd}
                """, ct);
            if (rows != 1) throw new InvalidOperationException("Receipt changed.");
            await tx.CommitAsync(ct);
            return Ok(new { reconciliation = audit, replay = false, providerCall = false,
                financialChange = true, reservationReleased = false, executionAuthorized = false });
        }
        catch (Exception e) when (e is DbException or DbUpdateException or InvalidOperationException)
        { return Refused("GEMINI_RECONCILIATION_NOT_CONFIRMED"); }
    }
}
