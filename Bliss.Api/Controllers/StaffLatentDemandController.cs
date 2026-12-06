using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Common;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

// Pumpkin Principle, staff half: a latent-demand candidate surfaced by GET .../reconsideration can be formed into a
// match (existing MatchFormationService, evaluated by the active deterministic rule) and then reviewed by staff
// (existing MatchReviewService). Formation is accepted only for the exact candidate the reconsideration would show
// now (same pair, rule and evidence hash). Nothing here prices, quotes, offers, contacts anyone or takes payment.
// Default-off: Runtime:LatentDemandFormation:Enabled.
[ApiController]
[Authorize]
[Route("api/internal/commercial-opportunities")]
public sealed class StaffLatentDemandController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config,
    MatchFormationService formation, MatchReviewService review) : ControllerBase
{
    public const string EnabledKey = "Runtime:LatentDemandFormation:Enabled";
    public const string SourceSystem = "BLISS_LATENT_DEMAND";
    public sealed record FormRequest(Guid OpportunityId, Guid CreatorId, Guid RuleVersionId, string EvidenceSha256);
    public sealed record ReviewRequest(Guid MatchId, Guid EvaluationId, string Decision, string Rationale, bool EvidenceReviewed);

    private bool Allowed() => config.GetValue<bool>(EnabledKey) && auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);

    // The candidate exactly as GET .../reconsideration would compute it now, or null when the pair is no longer latent.
    // Supply uses the shared effective-availability predicate (CommercialReconsideration.EffectiveSupply), so a creator
    // whose only slots are actively held is not supply, while an expired or released hold no longer blocks.
    public static async Task<CommercialReconsideration.Candidate?> CurrentCandidate(BlissDbContext db, Guid opportunityId, Guid creatorId, CancellationToken ct,
        DateTime? now = null)
    {
        var rules = await db.RuleVersions.AsNoTracking().Where(r => r.IsActive).Take(2).ToArrayAsync(ct);
        if (rules.Length != 1) return null;
        var demand = await db.AdvertiserOpportunities.AsNoTracking()
            .Where(o => o.Id == opportunityId && o.AuthorityStatus == "VERIFIED" && o.Status == "ACTIVE" && o.AdvertiserProgram.Status == "ACTIVE"
                && !db.BlissMatches.Any(m => m.AdvertiserOpportunityId == o.Id && m.Status == "APPROVED")).ToArrayAsync(ct);
        var supply = await db.Creators.AsNoTracking().Where(c => c.Id == creatorId && c.AuthorityStatus == "VERIFIED").ToArrayAsync(ct);
        if (demand.Length != 1 || supply.Length != 1) return null;
        var placeable = await CommercialReconsideration.EffectiveSupply(db, [creatorId], now ?? DateTime.UtcNow, ct);
        if (placeable is null || !placeable.Contains(creatorId)) return null;
        if (await db.BlissMatches.AsNoTracking().AnyAsync(m => m.AdvertiserOpportunityId == opportunityId && m.CreatorId == creatorId, ct)) return null;
        var result = CommercialReconsideration.Reconsider(demand, supply, new HashSet<(Guid, Guid)>(), rules[0]);
        return result.Candidates.SingleOrDefault();
    }

    [HttpPost("reconsideration/form")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Form([FromBody] FormRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        if (request.OpportunityId == Guid.Empty || request.CreatorId == Guid.Empty || request.RuleVersionId == Guid.Empty
            || !CreatorCompensationProposal.ValidDocumentHash(request.EvidenceSha256)) return BadRequest();
        // The reviewed evidence hash is the durable idempotency key: a replay is only ever the formation of exactly
        // that evidence, and a different hash can never replay into an existing match.
        var key = FormationKey(request.EvidenceSha256);
        try
        {
            // Check-then-act in one serializable transaction; MatchFormationService joins it instead of opening its own.
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var prior = await db.MatchFormationRuns.AsNoTracking().SingleOrDefaultAsync(x => x.SourceSystem == SourceSystem && x.IdempotencyKey == key, ct);
            if (prior is not null)
            {
                if (prior.AdvertiserOpportunityId != request.OpportunityId || prior.CreatorId != request.CreatorId || prior.RuleVersionId != request.RuleVersionId)
                    return Conflict(new { error = "Evidence hash already formed a different pair." });
            }
            else
            {
                var candidate = await CurrentCandidate(db, request.OpportunityId, request.CreatorId, ct);
                if (candidate is null || candidate.RuleVersionId != request.RuleVersionId || candidate.EvidenceSha256 != request.EvidenceSha256)
                    return Conflict(new { error = "Candidate is no longer the current latent-demand result; reload reconsideration." });
            }
            var r = await formation.FormAsync(new MatchFormationCommand(SourceSystem, key, request.CreatorId, request.OpportunityId, request.RuleVersionId, true), ct);
            if (r.IsReplay != (prior is not null) || r.CreatorId != request.CreatorId || r.AdvertiserOpportunityId != request.OpportunityId) return Conflict();
            var evaluationId = await db.MatchEvaluationRuns.AsNoTracking().Where(x => x.BlissMatchId == r.BlissMatchId)
                .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new { matchId = r.BlissMatchId, formationRunId = r.RunId, evaluationId, matchStatus = r.MatchStatus, replay = r.IsReplay,
                evidenceSha256 = request.EvidenceSha256, reviewRequired = r.MatchStatus == EntityStatuses.ReviewRequired,
                quoted = false, offered = false, contacted = false });
        }
        catch (InvalidOperationException e) when (!CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent formation or changed inputs; reload." }); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    public static string FormationKey(string evidenceSha256) => "latent:" + evidenceSha256;

    // Read-only status of the automatic pass, in two clearly separate parts:
    //  - process: the last pass observed by THIS process only (not durable; lost on restart; another instance may differ).
    //    A skipped (fail-closed) or failed pass carries null counts, never zeros.
    //  - durable: automatically formed matches recorded in MatchFormationRuns, by current match status. A failed read is
    //    reported as UNKNOWN, never as zero.
    [HttpGet("reconsideration/auto-status")]
    public async Task<IActionResult> AutoStatus([FromServices] LatentReconsiderationSignal signal, CancellationToken ct,
        [FromServices] ResearchLeadsRevisionTracker? revisions = null)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        object durable;
        try
        {
            var runs = await db.MatchFormationRuns.AsNoTracking().Where(x => x.SourceSystem == LatentReconsiderationMission.SourceSystem)
                .GroupBy(x => x.BlissMatch.Status).Select(g => new { status = g.Key, count = g.Count() }).ToArrayAsync(ct);
            durable = new { status = "READ", source = "MatchFormationRuns", autoFormations = runs.Sum(x => x.count), byMatchStatus = runs };
        }
        catch (System.Data.Common.DbException) { durable = new { status = "UNKNOWN", source = "MatchFormationRuns", autoFormations = (int?)null, byMatchStatus = (object?)null }; }
        var hosted = HttpContext?.RequestServices?.GetService<IEnumerable<IHostedService>>();
        var last = signal.Last;
        return Ok(new
        {
            schema = "alpha.latent-reconsideration-auto-status/v2", enabled = LatentReconsiderationMission.Enabled(config),
            workerRegistered = hosted is null ? "UNKNOWN" : hosted.OfType<LatentReconsiderationWorker>().Any() ? "YES" : "NO",
            intervalMinutes = LatentReconsiderationMission.IntervalMinutes(config), maxFormationsPerPass = LatentReconsiderationMission.MaxFormationsPerPass,
            process = new { scope = "THIS_PROCESS_ONLY_NOT_DURABLE", lastPassStatus = last?.Status ?? "NO_PASS_RECORDED_IN_THIS_PROCESS", lastPass = last },
            durable,
            // Factory research-lead revisions seen by this process (advisory change tokens; UNKNOWN is never unchanged).
            factoryResearchRevision = new
            {
                scope = "THIS_PROCESS_ONLY_RESEARCH_SIGNAL_NOT_DEMAND_NOT_CONSENT", maxAgeMinutes = ResearchLeadsRevision.MaxAge.TotalMinutes,
                markets = ResearchLeadMatching.Markets.OrderBy(x => x, StringComparer.Ordinal).Select(m =>
                {
                    // Freshness is derived now, on read: an old KNOWN observation reads as UNKNOWN/STALE.
                    var v = revisions?.View(m, DateTimeOffset.UtcNow);
                    return new { market = m, status = v?.Status ?? "UNKNOWN", reason = v is null ? "TRACKER_NOT_AVAILABLE" : v.Reason, change = v?.Change ?? "UNKNOWN",
                        historicalObservation = v?.Observation is { } o ? new { o.Status, o.Reason, o.LeadsSchema, o.Matched, o.RevisionSha256, o.ObservedAtUtc, o.EvidenceSha256 } : null,
                        consumedRevisionSha256 = v?.Consumed?.RevisionSha256, consumedObservedAtUtc = v?.Consumed?.ObservedAtUtc, lastReread = v?.LastReread };
                }).ToArray()
            },
            reviewRequired = true, quoted = false, offered = false, contacted = false, paymentAuthorized = false
        });
    }
    public static string ReviewKey(Guid matchId, Guid evaluationId, string decision) =>
        "review:" + matchId.ToString("N") + ":" + evaluationId.ToString("N") + ":" + decision;

    [HttpPost("match-review")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Review([FromBody] ReviewRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value; if (string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        if (request.MatchId == Guid.Empty || request.EvaluationId == Guid.Empty || !request.EvidenceReviewed || request.Decision is not ("APPROVE" or "REJECT" or "HOLD")
            || request.Rationale is not { Length: >= 10 and <= 2000 } || request.Rationale.Any(c => char.IsControl(c) && c is not '\n')) return BadRequest();
        var rationale = request.Rationale.Trim();
        var key = ReviewKey(request.MatchId, request.EvaluationId, request.Decision);
        try
        {
            // Serializable: the status/evaluation check and the decision commit together, so two competing terminal
            // decisions cannot both succeed (the loser fails serialization and gets 409).
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            // Matches formed by staff or by the automatic pass are reviewed the same way (human decision required).
            if (!await db.MatchFormationRuns.AsNoTracking().AnyAsync(x => x.BlissMatchId == request.MatchId
                    && (x.SourceSystem == SourceSystem || x.SourceSystem == LatentReconsiderationMission.SourceSystem), ct)) return NotFound();
            var prior = await db.MatchReviewDecisions.AsNoTracking().SingleOrDefaultAsync(x => x.SourceSystem == SourceSystem && x.IdempotencyKey == key, ct);
            if (prior is not null)
            {
                // A reused key replays only the identical decision by the same reviewer with the same rationale.
                if (prior.BlissMatchId != request.MatchId || prior.MatchEvaluationRunId != request.EvaluationId || prior.ReviewerLabel != subject
                    || prior.Rationale != rationale || prior.Decision != request.Decision) return Conflict(new { error = "A different decision was already recorded for this evaluation." });
            }
            else
            {
                var status = await db.BlissMatches.AsNoTracking().Where(x => x.Id == request.MatchId).Select(x => x.Status).SingleAsync(ct);
                var latest = await db.MatchEvaluationRuns.AsNoTracking().Where(x => x.BlissMatchId == request.MatchId)
                    .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
                if (status != EntityStatuses.ReviewRequired || latest != request.EvaluationId)
                    return Conflict(new { error = "Match is no longer awaiting review of this evaluation; reload." });
            }
            var r = await review.DecideAsync(new MatchReviewCommand(SourceSystem, key, request.MatchId, subject, request.Decision, rationale), ct);
            if (r.MatchEvaluationRunId != request.EvaluationId || r.IsReplay != (prior is not null)) return Conflict();
            await tx.CommitAsync(ct);
            return Ok(new { decisionId = r.DecisionId, matchId = r.BlissMatchId, evaluationId = r.MatchEvaluationRunId, decision = r.Decision,
                resultingMatchStatus = r.ResultingMatchStatus, replay = r.IsReplay, quoted = false, offered = false, contacted = false });
        }
        catch (InvalidOperationException e) when (!CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent review; reload." }); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }
}
