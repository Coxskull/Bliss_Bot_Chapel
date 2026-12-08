using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.WeddingPlanner;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Bliss.Api.Controllers;

[ApiController]
[Route("api/wedding-planner/workspaces/{workspaceId:guid}/production")]
public sealed class AcademyProductionController(WeddingPlannerService planner, WeddingPlannerAccess access,
    AcademyProductionService production, BlissAuthenticationOptions authentication, BlissDbContext db, IConfiguration configuration) : ControllerBase
{
    // T02: held Factory artwork imported for internal Academy assessment. Ordinary (advertiser-scoped) reads never see it; staff and
    // authorized reviewers can read or assess it only while its custody is CURRENT (exact bytes, cleared rights, exact binding).
    private async Task<string> Custody(Guid workspaceId, Bliss.Domain.Entities.AcademyProductionCandidate candidate, CancellationToken ct) =>
        await FactoryArtworkCustody.Verify(db, configuration, production.References().Select(x => x.ReferenceId), workspaceId, candidate, ct);
    private ActionResult CustodyUnavailable(string reason) =>
        Conflict(new { error = "Imported Factory artwork is not currently assessable.", custody = reason, release = "HELD", delivery = "NOT_SENT" });
    [HttpGet("references")]
    public Task<ActionResult> References(Guid workspaceId, CancellationToken ct) => Execute(async () =>
    {
        await Workspace(workspaceId, false, ct); return Ok(production.References());
    });
    [HttpGet("briefs")]
    public Task<ActionResult> Briefs(Guid workspaceId, CancellationToken ct) => Execute(async () =>
    {
        await Workspace(workspaceId, false, ct); return Ok(await production.ListAsync(workspaceId, ct));
    });
    [HttpGet("briefs/{briefId:guid}")]
    public Task<ActionResult> History(Guid workspaceId, Guid briefId, CancellationToken ct) => Execute(async () =>
    {
        await Workspace(workspaceId, false, ct);
        return Ok(await production.HistoryAsync(workspaceId, briefId, ct, includeFactoryImports: access.Resolve(User).IsChapelStaff));
    });
    [Authorize]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [HttpPost("briefs")]
    public Task<ActionResult> Create(Guid workspaceId, CreateProductionBrief request, CancellationToken ct) => Execute(async () =>
    {
        var workspace = await Workspace(workspaceId, true, ct); var actor = access.Resolve(User);
        var result = await production.CreateAsync(workspace, request, actor.ActorType, actor.ActorLabel, RequestCorrelation.Resolve(HttpContext), ct);
        return StatusCode(result.Replay ? 200 : 201, new { brief = result.Row, isReplay = result.Replay, campaignReady = false, delivery = "NOT_SENT" });
    });
    [Authorize]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1_450_000)]
    [HttpPost("briefs/{briefId:guid}/candidates")]
    public Task<ActionResult> Submit(Guid workspaceId, Guid briefId, SubmitProductionCandidate request, CancellationToken ct) => Execute(async () =>
    {
        var workspace = await Workspace(workspaceId, true, ct); var actor = access.Resolve(User);
        var result = await production.SubmitAsync(workspace, briefId, request, actor.ActorType, actor.ActorLabel, RequestCorrelation.Resolve(HttpContext), ct,
            principal: Principal());
        return StatusCode(result.Replay ? 200 : 201, new { candidate = result.Row, isReplay = result.Replay, campaignReady = false, delivery = "NOT_SENT" });
    });
    [HttpGet("briefs/{briefId:guid}/candidates/{candidateId:guid}/image")]
    public Task<ActionResult> Image(Guid workspaceId, Guid briefId, Guid candidateId, CancellationToken ct) => Execute(async () =>
    {
        await Workspace(workspaceId, false, ct);
        await production.BriefAsync(workspaceId, briefId, ct);
        var candidate = await production.CandidateAsync(briefId, candidateId, ct);
        if (FactoryArtworkCustody.IsFactoryKey(candidate.IdempotencyKey))
        {
            if (!access.Resolve(User).IsChapelStaff) return NotFound(new { error = "Production candidate was not found." });
            if (await Custody(workspaceId, candidate, ct) is var reason && reason != FactoryArtworkCustody.Current) return CustodyUnavailable(reason);
        }
        Response.Headers.CacheControl = "private, no-store";
        return File(candidate.ImageBytes, "image/png");
    });
    // Only the Review policy can read evidence from an unrelated tenant.
    // These routes do not widen ordinary advertiser-scoped brief/image reads.
    [Authorize(Policy = BlissAuthorization.ReviewPolicy)]
    [HttpGet("review/briefs/{briefId:guid}")]
    public Task<ActionResult> ReviewHistory(Guid workspaceId, Guid briefId, CancellationToken ct) => Execute(async () =>
    {
        await ReviewerWorkspace(workspaceId, ct);
        return Ok(await production.HistoryAsync(workspaceId, briefId, ct));
    });
    [Authorize(Policy = BlissAuthorization.ReviewPolicy)]
    [HttpGet("review/briefs/{briefId:guid}/candidates/{candidateId:guid}/image")]
    public Task<ActionResult> ReviewImage(Guid workspaceId, Guid briefId, Guid candidateId, CancellationToken ct) => Execute(async () =>
    {
        await ReviewerWorkspace(workspaceId, ct);
        await production.BriefAsync(workspaceId, briefId, ct);
        var candidate = await production.CandidateAsync(briefId, candidateId, ct);
        if (FactoryArtworkCustody.IsFactoryKey(candidate.IdempotencyKey)
            && await Custody(workspaceId, candidate, ct) is var reason && reason != FactoryArtworkCustody.Current) return CustodyUnavailable(reason);
        Response.Headers.CacheControl = "private, no-store";
        return File(candidate.ImageBytes, "image/png");
    });
    [Authorize(Policy = BlissAuthorization.ReviewPolicy)]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [HttpPost("briefs/{briefId:guid}/candidates/{candidateId:guid}/reviews")]
    public Task<ActionResult> Review(Guid workspaceId, Guid briefId, Guid candidateId, RecordProductionReview request, CancellationToken ct) => Execute(async () =>
    {
        var workspace = await ReviewerWorkspace(workspaceId, ct); var actor = access.Resolve(User);
        await production.BriefAsync(workspaceId, briefId, ct);
        var assessed = await production.CandidateAsync(briefId, candidateId, ct);
        if (FactoryArtworkCustody.IsFactoryKey(assessed.IdempotencyKey)
            && await Custody(workspaceId, assessed, ct) is var reason && reason != FactoryArtworkCustody.Current) return CustodyUnavailable(reason);
        var result = await production.ReviewAsync(workspace, briefId, candidateId, request, actor.ActorType, actor.ActorLabel, RequestCorrelation.Resolve(HttpContext), ct,
            principal: Principal());
        return StatusCode(result.Replay ? 200 : 201, new { review = result.Row, isReplay = result.Replay, campaignReady = false, delivery = "NOT_SENT" });
    });
    // T03: staff market/language evidence for a brief (recorded, not independently validated). Requires a server-verified principal;
    // without one nothing is recorded. Append-only. Evidence never upgrades an earlier verdict: a fresh review is required, and only a
    // review recorded after the evidence is bound to it. Does not generate, publish or contact anyone.
    [Authorize(Policy = BlissAuthorization.ReviewPolicy)]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [HttpPost("briefs/{briefId:guid}/geography-evidence")]
    public Task<ActionResult> GeographyEvidence(Guid workspaceId, Guid briefId, AcademyProductionService.RecordGeographyEvidence request, CancellationToken ct) => Execute(async () =>
    {
        var workspace = await ReviewerWorkspace(workspaceId, ct); var actor = access.Resolve(User);
        if (Principal() is not { } principal)
            return StatusCode(403, new { error = "Geography evidence requires a verified principal.", evidenceStatus = "NOT_RECORDED" });
        var result = await production.RecordGeographyAsync(workspace, briefId, request, principal, actor.ActorType, actor.ActorLabel,
            RequestCorrelation.Resolve(HttpContext), ct);
        var e = result.Stored.Evidence;
        return StatusCode(result.Replay ? 200 : 201, new { evidence = new { e.Market, e.Language, e.BrandDnaVersion, e.Sources, recordedBy = "VERIFIED_SUBJECT", e.RecordedAt,
            evidenceSha256 = result.Stored.Sha256, validation = AcademyProductionService.NotIndependentlyValidated },
            evidenceStatus = AcademyProductionService.EvidenceRecorded, freshReviewRequired = true, isReplay = result.Replay, campaignReady = false, delivery = "NOT_SENT" });
    });
    // T02: ActorLabel keeps its resolved-label semantics; proof of identity is the separate server-verified principal binding.
    private VerifiedPrincipal? Principal() => VerifiedPrincipal.From(authentication, User);
    // Reviewer-role bypass is restricted to ReviewPolicy endpoints above.
    // Other tenant GET/POST routes continue to use ordinary workspace binding.
    private Task<WeddingPlannerWorkspaceResult> ReviewerWorkspace(Guid id, CancellationToken ct)
    {
        if (!BlissAuthorization.CanReviewWorkspace(User, authentication, id))
            throw new WeddingPlannerForbiddenException("This reviewer is not assigned to this workspace.");
        var actor = access.Resolve(User);
        return planner.GetWorkspaceAsync(id,
            true,
            actor.BoundAdvertiserId, actor.ActorType, actor.ActorLabel,
            RequestCorrelation.Resolve(HttpContext), ct);
    }
    private async Task<WeddingPlannerWorkspaceResult> Workspace(Guid id, bool write, CancellationToken ct)
    {
        var actor = access.Resolve(User);
        if (write && !access.CanWrite(actor)) throw new WeddingPlannerForbiddenException("This identity cannot write production records.");
        return await planner.GetWorkspaceAsync(id, actor.IsChapelStaff, actor.BoundAdvertiserId,
            actor.ActorType, actor.ActorLabel, RequestCorrelation.Resolve(HttpContext), ct);
    }
    private async Task<ActionResult> Execute(Func<Task<ActionResult>> action)
    {
        try { return await action(); }
        catch (WeddingPlannerNotFoundException ex) { return NotFound(new { error = ex.Message }); }
        catch (WeddingPlannerForbiddenException ex) { return StatusCode(403, new { error = ex.Message }); }
        catch (WeddingPlannerConflictException ex) { return Conflict(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
    }
}
