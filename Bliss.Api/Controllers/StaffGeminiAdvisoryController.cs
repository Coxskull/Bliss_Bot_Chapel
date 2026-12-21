using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/internal/gemini-second-opinion")]
public class StaffGeminiAdvisoryController(BlissDbContext db, BlissAuthenticationOptions auth,
    BlissRuntimeOptions runtime, IConfiguration config, ILogger<StaffGeminiAdvisoryController>? logger = null) : ControllerBase
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = Timeout.InfiniteTimeSpan };
    public sealed record Request(Guid AuthorizationId, string Topic, string? EvidenceSha256 = null);
    public sealed class Receipt
    {
        public Guid Id { get; set; }
        public string Topic { get; set; } = "";
        public string Model { get; set; } = "";
        public string Status { get; set; } = "";
        public decimal ReservedUsd { get; set; }
        public decimal? MeteredEstimateUsd { get; set; }
        public decimal? ActualUsd { get; set; }
        public string? ProviderResponseId { get; set; }
        public int? InputTokens { get; set; }
        public int? OutputTokens { get; set; }
        public string? Advice { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
        public string? EvidenceSha256 { get; set; }
        public string? FailureCode { get; set; }
    }
    // Existing issuer-bound, doubly allowlisted staff may consume only the separately configured exact permit.
    private bool ApprovedStaff() => auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);
    private Task<Receipt?> Find(Guid id, CancellationToken ct) => db.Database.SqlQuery<Receipt>($"""
        SELECT "Id","Topic","Model","Status","ReservedUsd","MeteredEstimateUsd","ActualUsd",
            "ProviderResponseId","InputTokens","OutputTokens","Advice","CreatedAt","FinishedAt",
            to_jsonb(r)->>'EvidenceSha256' AS "EvidenceSha256",
            to_jsonb(r)->>'FailureCode' AS "FailureCode"
        FROM "InternalGeminiAdvisoryReceipts" r WHERE "Id" = {id}
        """).SingleOrDefaultAsync(ct);

    // Only the exact finite SafeFailureCode categories (the same list as the "gemini_advisory_failure_code"
    // constraint): a value the database would refuse is never written, so persistence can never turn a settled
    // UNKNOWN back into an unsettled RESERVED.
    public static bool PersistableFailureCode(string? code) =>
        code is not null && GeminiSecondOpinionProvider.FailureCodes.Contains(code, StringComparer.Ordinal);

    // The additive column is optional until the guarded incremental migration has run.
    private Task<bool> FailureCodeColumnAsync(CancellationToken ct) => db.Database.SqlQuery<bool>($"""
        SELECT EXISTS (
            SELECT 1 FROM pg_catalog.pg_attribute
            WHERE attrelid = to_regclass('"InternalGeminiAdvisoryReceipts"')
                AND attname = 'FailureCode' AND attnum > 0 AND NOT attisdropped
        ) AS "Value"
        """).SingleAsync(ct);

    protected virtual Task<GeminiAdvisoryResult> DispatchAsync(string prompt, string key, decimal reserve, string model, CancellationToken ct) =>
        new GeminiSecondOpinionProvider(Client, model).ReviewAsync(prompt, key, reserve, ct);

    // Read the currently configured permit's receipt without a provider call or budget mutation.
    // Keep the same staff boundary even when generation has been disabled.
    [HttpGet("receipt")]
    public async Task<IActionResult> ReadReceipt(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var machine = GeminiEngineeringWorkload.IsVerified(HttpContext);
        if (machine)
        {
            if (!auth.StaffCreativeReadinessRequested || !auth.StaffCreativePreparationRequested
                || !GeminiSecondOpinionProvider.RequiresEngineeringEvidence(config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] ?? ""))
                return StatusCode(403);
        }
        else if (!ApprovedStaff()) return StatusCode(403);
        if (!Guid.TryParse(config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"], out var permit) || permit == Guid.Empty)
            return Ok(new { receipt = (Receipt?)null, providerCall = false, executionAuthorized = false });
        var receipt = await Find(permit, ct);
        // Never expose historical commercial/staff advice or a different evidence
        // snapshot to a workload. This path does not reserve, dispatch or retry.
        if (machine && receipt is not null &&
            (!GeminiSecondOpinionProvider.RequiresEngineeringEvidence(receipt.Topic)
                || receipt.Topic != config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"]
                || string.IsNullOrEmpty(receipt.EvidenceSha256)
                || receipt.EvidenceSha256 != config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"]))
            return StatusCode(403);
        // Only engineering permits carry an evidence-bound identity. This is a present-time
        // diagnostic, not proof of a prior dispatch result or authorization to execute.
        var topic = config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] ?? "";
        var evidenceSha256 = config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"];
        if (!GeminiSecondOpinionProvider.RequiresEngineeringEvidence(topic)
            || evidenceSha256 is null || !Regex.IsMatch(evidenceSha256, @"\A[0-9a-f]{64}\z"))
            return Ok(new { receipt, providerCall = false, executionAuthorized = false });
        // Do not attest ABSENT for a different or malformed durable receipt.
        if (receipt is not null && (receipt.Topic != topic || receipt.EvidenceSha256 != evidenceSha256))
            return StatusCode(403);
        var reserve = GeminiSecondOpinionProvider.MinimumReservationUsd;
        // Read-only baseline, deliberately excluding exceptions; never advertise readiness
        // for an exception-bound permit without evaluating that exact exception.
        var exceptionConfigured = new[] {
            "GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID",
            "GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_PERMIT_ID",
            "GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"
        }.Any(name => Guid.TryParse(config[name], out var bound) && bound == permit);
        var unresolved = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
            WHERE ("ActualUsd" IS NULL AND ("Status" <> 'ANSWERED' OR "MeteredEstimateUsd" IS NULL))
                OR "ActualUsd" > "ReservedUsd" OR "MeteredEstimateUsd" > "ReservedUsd"
            """).SingleAsync(ct);
        var overReservation = await db.ControlledAiRuns.AsNoTracking()
            .AnyAsync(x => x.CostStatus == "OVER_RESERVATION", ct);
        var options = runtime.ControlledAi;
        var day = DateTime.UtcNow.Date;
        var daily = await db.ControlledAiDailyUsage.AsNoTracking().SingleOrDefaultAsync(x => x.Day == day, ct);
        var total = await db.ControlledAiBudgetLedgers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        var capacity = !options.Enabled ? "CONTROLLED_AI_DISABLED"
            : (daily?.Calls ?? 0) >= options.MaxCallsPerDay
                || (daily?.ReservedUsd ?? 0) + reserve > options.DailyBudgetUsd
                || (total?.ReservedUsd ?? 0) + reserve > options.TotalBudgetUsd
                ? "SHARED_CAPACITY_EXHAUSTED" : "AVAILABLE";
        return Ok(new {
            receipt, providerCall = false, executionAuthorized = false,
            configured = new { permit, topic, evidenceSha256 },
            durableReceipt = receipt is null ? "ABSENT" : "PRESENT",
            admission = new {
                scope = "CURRENT_BASELINE_ONLY", exceptionConfigured,
                unresolvedCount = unresolved,
                reconciliationRequired = unresolved != 0 || overReservation,
                capacity
            }
        });
    }

    [HttpPost("advise")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Advise(Request request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var machine = GeminiEngineeringWorkload.IsVerified(HttpContext);
        if (machine)
        {
            if (!auth.StaffCreativeReadinessRequested || !auth.StaffCreativePreparationRequested
                || !GeminiSecondOpinionProvider.RequiresEngineeringEvidence(request.Topic))
                return StatusCode(403);
        }
        else if (!ApprovedStaff()) return StatusCode(403);
        var evidenceSha256 = config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"];
        var prompt = GeminiSecondOpinionProvider.EvidenceBoundPrompt(request.Topic,
            config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"],
            evidenceSha256);
        if (request.AuthorizationId == Guid.Empty || prompt is null) return BadRequest();
        if (GeminiSecondOpinionProvider.RequiresEngineeringEvidence(request.Topic)
            && !string.Equals(request.EvidenceSha256, evidenceSha256, StringComparison.Ordinal))
            return Conflict(new { error = "GEMINI_EVIDENCE_MISMATCH", providerCall = false });
        var key = config["GEMINI_API_KEY"];
        var model = GeminiSecondOpinionProvider.AuthorizedModel(config["GEMINI_SECOND_OPINION_AUTHORIZED_MODEL"]);
        if (model is null) return Conflict(new { error = "GEMINI_MODEL_NOT_AUTHORIZED", providerCall = false });
        if (config["GEMINI_SECOND_OPINION_ENABLED"] != "YES"
            || !Guid.TryParse(config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"], out var permit) || permit != request.AuthorizationId
            || config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] != request.Topic
            || string.IsNullOrWhiteSpace(key) || key.Length > 256
            || !Regex.IsMatch(key, @"\A[A-Za-z0-9_.-]+\z"))
            return Conflict(new { error = "GEMINI_EXACT_PERMIT_REQUIRED", providerCall = false });
        var receiptEvidence = GeminiSecondOpinionProvider.RequiresEngineeringEvidence(request.Topic) ? evidenceSha256 : null;
        var reserve = GeminiSecondOpinionProvider.MinimumReservationUsd;
        var options = runtime.ControlledAi;
        var actorHash = ControlledAiService.Hash(User.FindFirst("sub")!.Value);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var previous = await Find(permit, ct);
            if (previous is not null)
                return previous.Topic == request.Topic
                    && (!GeminiSecondOpinionProvider.RequiresEngineeringEvidence(request.Topic) || previous.EvidenceSha256 == evidenceSha256)
                    ? Ok(new { receipt = previous, replay = true, providerCall = false, executionAuthorized = false })
                    : Conflict();
            // Legacy advisory receipts remain available before the additive rollout.
            // Engineering topics must not reserve or dispatch until their schema exists.
            if (receiptEvidence is not null && !await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_attribute
                    WHERE attrelid = to_regclass('"InternalGeminiAdvisoryReceipts"')
                        AND attname = 'EvidenceSha256' AND attnum > 0 AND NOT attisdropped
                ) AS "Value"
                """).SingleAsync(ct))
                return Conflict(new { error = "GEMINI_ENGINEERING_SCHEMA_REQUIRED", providerCall = false });
            // Result reviews must refer to a genuine earlier persisted recommendation.
            // A locally fabricated packet is not accepted just because its digest matches.
            if (request.Topic == "ENGINEERING_RESULT_REVIEW")
            {
                var link = GeminiEngineeringResultLink.Parse(config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"]);
                if (link is null || link.ReceiptId == permit)
                    return Conflict(new { error = "GEMINI_RECOMMENDATION_LINK_REQUIRED", providerCall = false });
                var recommendation = await Find(link.ReceiptId, ct);
                if (recommendation is null || recommendation.Topic != "ENGINEERING_RECOMMENDATION"
                    || recommendation.Status != "ANSWERED" || recommendation.EvidenceSha256 != link.EvidenceSha256
                    || recommendation.ProviderResponseId != link.ProviderResponseId || recommendation.Advice != link.Advice)
                    return Conflict(new { error = "GEMINI_RECOMMENDATION_LINK_MISMATCH", providerCall = false });
            }
            // One exact independently authorized follow-up can retain up to two
            // explicitly named UNKNOWN reservations; an exact ENGINEERING_RESULT_REVIEW
            // follow-up on the alternate model may name a third. Never settle or release
            // them, ignore a RESERVED receipt, or overlook an actual/estimated overrun.
            var allowedUnknown = Guid.Empty;
            var allowedSecondUnknown = Guid.Empty;
            var allowedThirdUnknown = Guid.Empty;
            var namedCount = 0;
            if (Guid.TryParse(config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"], out var followup)
                && followup == permit
                && Guid.TryParse(config["GEMINI_SECOND_OPINION_FOLLOWUP_UNKNOWN_ID"], out var priorUnknown)
                && priorUnknown != Guid.Empty && priorUnknown != permit)
            {
                allowedUnknown = priorUnknown;
                namedCount = 1;
                var second = config["GEMINI_SECOND_OPINION_FOLLOWUP_SECOND_UNKNOWN_ID"];
                var third = config["GEMINI_SECOND_OPINION_FOLLOWUP_THIRD_UNKNOWN_ID"];
                // A third name is valid only beside a second, for one result review, and never repeats an ID.
                if (!string.IsNullOrEmpty(third)
                    && (string.IsNullOrEmpty(second) || request.Topic != "ENGINEERING_RESULT_REVIEW"
                        || !Guid.TryParse(third, out allowedThirdUnknown)
                        || allowedThirdUnknown == Guid.Empty || allowedThirdUnknown == permit
                        || allowedThirdUnknown == allowedUnknown
                        || (Guid.TryParse(second, out var secondId) && secondId == allowedThirdUnknown)))
                    return Conflict(new { error = "GEMINI_EXACT_RECOVERY_PERMIT_REQUIRED", providerCall = false });
                if (!string.IsNullOrEmpty(second))
                {
                    if (model != GeminiSecondOpinionProvider.AlternateModel
                        || !Guid.TryParse(second, out allowedSecondUnknown)
                        || allowedSecondUnknown == Guid.Empty || allowedSecondUnknown == permit
                        || allowedSecondUnknown == allowedUnknown)
                        return Conflict(new { error = "GEMINI_EXACT_RECOVERY_PERMIT_REQUIRED", providerCall = false });
                    namedCount = allowedThirdUnknown == Guid.Empty ? 2 : 3;
                    var namedUnknowns = await db.Database.SqlQuery<int>($"""
                        SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
                        WHERE "Id" IN ({allowedUnknown}, {allowedSecondUnknown}, {allowedThirdUnknown}) AND "Status" = 'UNKNOWN'
                            AND "ReservedUsd" = {reserve} AND "ActualUsd" IS NULL
                        """).SingleAsync(ct);
                    if (namedUnknowns != namedCount)
                        return Conflict(new { error = "AI_COST_RECONCILIATION_REQUIRED", providerCall = false });
                }
            }
            // Account transition: the Google account that served earlier reservations is
            // no longer accessible, so their billing can never be exported. One exact
            // owner-authorized recommendation may proceed past exactly three named
            // historical UNKNOWN reservations. They stay UNKNOWN at their original
            // reservation: never settled, released or deleted, and the ledger keeps them.
            // Not combinable with a follow-up binding or a capacity exception.
            var accountTransition = false;
            if (Guid.TryParse(config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_PERMIT_ID"], out var transitionPermit)
                && transitionPermit == permit)
            {
                var transitionIds = (config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_UNKNOWN_IDS"] ?? "")
                    .Split(',', StringSplitOptions.TrimEntries)
                    .Select(value => Guid.TryParse(value, out var parsedTransitionId) ? parsedTransitionId : Guid.Empty).ToArray();
                if (allowedUnknown != Guid.Empty
                    || request.Topic != "ENGINEERING_RECOMMENDATION"
                    || model != GeminiSecondOpinionProvider.Model
                    || string.IsNullOrEmpty(evidenceSha256)
                    || !string.Equals(config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_EVIDENCE_SHA256"], evidenceSha256, StringComparison.Ordinal)
                    || transitionIds.Length != 3 || transitionIds.Distinct().Count() != 3
                    || transitionIds.Any(named => named == Guid.Empty || named == permit)
                    || (Guid.TryParse(config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"], out var transitionException)
                        && transitionException == permit))
                    return Conflict(new { error = "GEMINI_ACCOUNT_TRANSITION_PERMIT_REQUIRED", providerCall = false });
                var retained = await db.Database.SqlQuery<int>($"""
                    SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
                    WHERE "Id" IN ({transitionIds[0]}, {transitionIds[1]}, {transitionIds[2]}) AND "Status" = 'UNKNOWN'
                        AND "ReservedUsd" = {reserve} AND "ActualUsd" IS NULL AND "FinishedAt" IS NOT NULL
                    """).SingleAsync(ct);
                if (retained != 3)
                    return Conflict(new { error = "AI_COST_RECONCILIATION_REQUIRED",
                        reason = "ACCOUNT_TRANSITION_UNKNOWN_MISMATCH", providerCall = false });
                allowedUnknown = transitionIds[0];
                allowedSecondUnknown = transitionIds[1];
                allowedThirdUnknown = transitionIds[2];
                namedCount = 3;
                accountTransition = true;
            }
            var unresolved = await db.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
                WHERE ("ActualUsd" IS NULL AND ("Status" <> 'ANSWERED' OR "MeteredEstimateUsd" IS NULL)
                       AND NOT ("Status" = 'UNKNOWN' AND "Id" IN ({allowedUnknown}, {allowedSecondUnknown}, {allowedThirdUnknown}) AND "ReservedUsd" = {reserve}))
                    OR "ActualUsd" > "ReservedUsd"
                    OR "MeteredEstimateUsd" > "ReservedUsd"
                """).SingleAsync(ct);
            if (unresolved != 0 || await db.ControlledAiRuns.AnyAsync(x => x.CostStatus == "OVER_RESERVATION", ct))
                return Conflict(new { error = "AI_COST_RECONCILIATION_REQUIRED", providerCall = false });
            var day = DateTime.UtcNow.Date;
            var daily = await db.ControlledAiDailyUsage.SingleOrDefaultAsync(x => x.Day == day, ct);
            var total = await db.ControlledAiBudgetLedgers.SingleOrDefaultAsync(x => x.Id == 1, ct);
            // Explicit owner approval of one additional $0.01 advisory reservation
            // may exceed the shared capacity ceiling for this exact follow-up only.
            // Do not change the paid image configuration or reduce existing ledger totals.
            var ownerCapacityException = !accountTransition && allowedUnknown != Guid.Empty
                && Guid.TryParse(config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"], out var exceptionPermit)
                && exceptionPermit == permit
                && daily is not null && total is not null
                && await db.Database.SqlQuery<int>($"""
                    SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
                    WHERE "Id" IN ({allowedUnknown}, {allowedSecondUnknown}, {allowedThirdUnknown}) AND "Status" = 'UNKNOWN'
                        AND "ReservedUsd" = {reserve} AND "ActualUsd" IS NULL
                    """).SingleAsync(ct) == namedCount;
            if (!options.Enabled)
                return Conflict(new { error = "AI_BUDGET_UNAVAILABLE", reason = "CONTROLLED_AI_DISABLED", providerCall = false });
            if (!ownerCapacityException && ((daily?.Calls ?? 0) >= options.MaxCallsPerDay
                || (daily?.ReservedUsd ?? 0) + reserve > options.DailyBudgetUsd
                || (total?.ReservedUsd ?? 0) + reserve > options.TotalBudgetUsd))
                return Conflict(new { error = "AI_BUDGET_UNAVAILABLE", reason = "SHARED_CAPACITY_EXHAUSTED", providerCall = false });
            if (daily is null) { daily = new ControlledAiDailyUsage { Day = day }; db.Add(daily); }
            if (total is null) { total = new ControlledAiBudgetLedger(); db.Add(total); }
            daily.Calls++; daily.ReservedUsd += reserve; daily.Revision++;
            total.Calls++; total.ReservedUsd += reserve; total.Revision++;
            if (receiptEvidence is null)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "InternalGeminiAdvisoryReceipts" ("Id","Topic","Model","ActorHash","ReservedUsd","Status","CreatedAt")
                    VALUES ({permit},{request.Topic},{model},{actorHash},{reserve},'RESERVED',{DateTime.UtcNow})
                    """, ct);
            else
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "InternalGeminiAdvisoryReceipts" ("Id","Topic","Model","ActorHash","ReservedUsd","Status","CreatedAt","EvidenceSha256")
                    VALUES ({permit},{request.Topic},{model},{actorHash},{reserve},'RESERVED',{DateTime.UtcNow},{receiptEvidence})
                    """, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception e) when (e is DbException or DbUpdateException or InvalidOperationException)
        { return Conflict(new { error = "GEMINI_RESERVATION_NOT_CONFIRMED", providerCall = false }); }

        // Dispatch only after the durable shared budget reservation commits.
        // Failure or process loss retains the reservation and never retries.
        GeminiAdvisoryResult? result = null;
        string? failureCode = null;
        try { result = await DispatchAsync(prompt, key, reserve, model, ct); }
        catch (Exception ex)
        {
            failureCode = GeminiSecondOpinionProvider.SafeFailureCode(ex, ct.IsCancellationRequested);
            // Persist only a fixed category and existing permit correlation in existing
            // application logs. Never log the exception object, message, key, prompt or body.
            logger?.LogWarning("Gemini advisory {AuthorizationId} did not produce an accepted answer: {FailureCode}", permit, failureCode);
        }

        try
        {
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            int rows;
            var storedFailure = result is null && PersistableFailureCode(failureCode)
                && await FailureCodeColumnAsync(settle.Token) ? failureCode : null;
            if (result is null && storedFailure is not null)
                rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "InternalGeminiAdvisoryReceipts" SET "Status"='UNKNOWN',"FinishedAt"={DateTime.UtcNow},"FailureCode"={storedFailure}
                    WHERE "Id"={permit} AND "Status"='RESERVED'
                    """, settle.Token);
            else if (result is null)
                rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "InternalGeminiAdvisoryReceipts" SET "Status"='UNKNOWN',"FinishedAt"={DateTime.UtcNow}
                    WHERE "Id"={permit} AND "Status"='RESERVED'
                    """, settle.Token);
            else
                rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "InternalGeminiAdvisoryReceipts" SET "Status"='ANSWERED',"FinishedAt"={DateTime.UtcNow},
                        "ProviderResponseId"={result.ResponseId},"InputTokens"={result.InputTokens},
                        "OutputTokens"={result.OutputTokens},"MeteredEstimateUsd"={result.MeteredEstimateUsd},"Advice"={result.Text}
                    WHERE "Id"={permit} AND "Status"='RESERVED'
                    """, settle.Token);
            if (rows != 1) return StatusCode(503, new { authorizationId = permit, status = "RECONCILIATION_REQUIRED", automaticRetry = false });
            var receipt = await Find(permit, settle.Token);
            return Ok(new { receipt, providerCall = "ATTEMPTED", automaticRetry = false, executionAuthorized = false, failureCode });
        }
        catch (Exception e) when (e is DbException or DbUpdateException or InvalidOperationException or OperationCanceledException)
        { return StatusCode(503, new { authorizationId = permit, status = "RECONCILIATION_REQUIRED", automaticRetry = false }); }
    }
}
