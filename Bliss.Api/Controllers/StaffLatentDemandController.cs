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
    public sealed record ReviewRequest(Guid MatchId, string Decision, string Rationale, bool EvidenceReviewed);

    // Unique-key or serializable race (possibly wrapped by EF's transient handler): the loser gets 409, never 500.
    private static bool Contention(Exception e)
    {
        for (var x = (Exception?)e; x is not null; x = x.InnerException)
            if (x is Npgsql.PostgresException { SqlState: "40001" or "23505" or "40P01" } || x is DbUpdateException) return true;
        return false;
    }

    private bool Allowed() => config.GetValue<bool>(EnabledKey) && auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);

    // The candidate exactly as GET .../reconsideration would compute it now, or null when the pair is no longer latent.
    public static async Task<CommercialReconsideration.Candidate?> CurrentCandidate(BlissDbContext db, Guid opportunityId, Guid creatorId, CancellationToken ct)
    {
        var rules = await db.RuleVersions.AsNoTracking().Where(r => r.IsActive).Take(2).ToArrayAsync(ct);
        if (rules.Length != 1) return null;
        var demand = await db.AdvertiserOpportunities.AsNoTracking()
            .Where(o => o.Id == opportunityId && o.AuthorityStatus == "VERIFIED" && o.Status == "ACTIVE" && o.AdvertiserProgram.Status == "ACTIVE"
                && !db.BlissMatches.Any(m => m.AdvertiserOpportunityId == o.Id && m.Status == "APPROVED")).ToArrayAsync(ct);
        var supply = await db.Creators.AsNoTracking()
            .Where(c => c.Id == creatorId && c.AuthorityStatus == "VERIFIED" && db.AdInventorySlots.Any(s => s.IsAvailable && s.ContentItem.CreatorId == c.Id)).ToArrayAsync(ct);
        if (demand.Length != 1 || supply.Length != 1) return null;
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
        // Deterministic key per pair and rule: a repeated request replays the same formation run.
        var key = "pair:" + request.OpportunityId.ToString("N") + ":" + request.CreatorId.ToString("N") + ":" + request.RuleVersionId.ToString("N");
        var replay = await db.MatchFormationRuns.AsNoTracking().AnyAsync(x => x.SourceSystem == SourceSystem && x.IdempotencyKey == key, ct);
        if (!replay)
        {
            var candidate = await CurrentCandidate(db, request.OpportunityId, request.CreatorId, ct);
            if (candidate is null || candidate.RuleVersionId != request.RuleVersionId || candidate.EvidenceSha256 != request.EvidenceSha256)
                return Conflict(new { error = "Candidate is no longer the current latent-demand result; reload reconsideration." });
        }
        try
        {
            var r = await formation.FormAsync(new MatchFormationCommand(SourceSystem, key, request.CreatorId, request.OpportunityId, request.RuleVersionId, true), ct);
            return Ok(new { matchId = r.BlissMatchId, formationRunId = r.RunId, matchStatus = r.MatchStatus, replay = r.IsReplay,
                reviewRequired = r.MatchStatus == EntityStatuses.ReviewRequired, quoted = false, offered = false, contacted = false });
        }
        catch (InvalidOperationException e) when (!Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (Contention(e)) { return Conflict(new { error = "Concurrent formation; reload." }); }
    }

    [HttpPost("match-review")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Review([FromBody] ReviewRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value; if (string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        if (request.MatchId == Guid.Empty || !request.EvidenceReviewed || request.Decision is not ("APPROVE" or "REJECT" or "HOLD")
            || request.Rationale is not { Length: >= 10 and <= 2000 } || request.Rationale.Any(c => char.IsControl(c) && c is not '\n')) return BadRequest();
        // Only matches formed through this staff path are reviewed here; other lanes keep their own review flow.
        if (!await db.MatchFormationRuns.AsNoTracking().AnyAsync(x => x.BlissMatchId == request.MatchId && x.SourceSystem == SourceSystem, ct)) return NotFound();
        var evaluation = await db.MatchEvaluationRuns.AsNoTracking().Where(x => x.BlissMatchId == request.MatchId)
            .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        if (evaluation is null) return Conflict(new { error = "Evaluation required before review." });
        // One decision per evaluation and decision value; a repeat replays.
        var key = "review:" + request.MatchId.ToString("N") + ":" + evaluation.Value.ToString("N") + ":" + request.Decision;
        try
        {
            var r = await review.DecideAsync(new MatchReviewCommand(SourceSystem, key, request.MatchId, subject, request.Decision, request.Rationale.Trim()), ct);
            return Ok(new { decisionId = r.DecisionId, matchId = r.BlissMatchId, decision = r.Decision, resultingMatchStatus = r.ResultingMatchStatus,
                replay = r.IsReplay, quoted = false, offered = false, contacted = false });
        }
        catch (InvalidOperationException e) when (!Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (Contention(e)) { return Conflict(new { error = "Concurrent review; reload." }); }
    }
}
