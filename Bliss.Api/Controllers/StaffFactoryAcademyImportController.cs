using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Domain.WeddingPlanner;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Controllers;

// AGM-015 T02 (owner 7507272439): custody-bound import of one held Factory PARENT artwork into a canonical Academy
// production candidate, so it can receive an evidence-bound Academy review. Reads only through the existing dedicated Bliss
// read channel (FACTORY_CHANNEL_TOKEN_BLISS); no new Factory route, no owner credential, no derivative, no provider call.
// The importer is a verified staff principal recorded as ACADEMY_IMPORTER, never the producer; the Factory requester is not a
// verified principal, so the producer is UNVERIFIED and the candidate can never reach INDEPENDENT_PASS through this path.
// The workspace's current confirmed Brand DNA and brief are assessment context only, never claimed as generation inputs.
// Release, delivery and dispatch are unchanged: HELD / NOT_SENT.
[ApiController]
[Authorize]
[Route("api/internal/factory-artwork/{assetId:guid}/academy-candidate")]
public sealed class StaffFactoryAcademyImportController(BlissAuthenticationOptions auth, IConfiguration configuration, BlissDbContext db,
    WeddingPlannerService planner, AcademyProductionService production) : ControllerBase
{
    public sealed record ImportRequest(Guid WorkspaceId, Guid BriefId, int ExpectedVersion, string Label);
    private bool Allowed() => auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);
    private void NoStore() { Response.Headers.CacheControl = "private, no-store"; Response.Headers["X-Content-Type-Options"] = "nosniff"; }

    // Every import precondition beyond the shared custody evidence. Null means importable.
    public static string? Refusal(Guid workspaceId, Guid? internalWorkspace, StaffFactoryArtworkController.VerifiedArtwork? artwork,
        StaffFactoryArtworkController.QualityView? quality, AcademyProductionBrief brief, WeddingPlannerBrandDna? currentBrand, IEnumerable<string> activeReferenceIds)
    {
        // Only the single owner-configured internal assessment workspace; never inferred from niche or reference.
        if (internalWorkspace is null || workspaceId != internalWorkspace || brief.WorkspaceId != workspaceId) return "WORKSPACE_NOT_INTERNAL_ASSESSMENT";
        if (FactoryArtworkCustody.EvidenceRefusal(artwork, quality, null, activeReferenceIds) is { } evidence) return evidence;
        if (quality!.AcademyReferenceId != brief.ReferenceId) return "ACADEMY_REFERENCE_MISMATCH";
        if (currentBrand is null || currentBrand.Status != "CONFIRMED" || currentBrand.Id != brief.BrandDnaId) return "BRAND_DNA_NOT_CURRENT_CONFIRMED";
        return null;
    }

    private Task<WeddingPlannerBrandDna?> CurrentBrand(Guid workspaceId, CancellationToken ct) =>
        db.WeddingPlannerBrandDna.AsNoTracking().Where(x => x.WorkspaceId == workspaceId).OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);

    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4 * 1024)]
    public async Task<IActionResult> Import(Guid assetId, [FromBody] ImportRequest request, CancellationToken ct)
    {
        NoStore();
        if (!Allowed() || VerifiedPrincipal.From(auth, User) is not { } principal) return StatusCode(403);
        if (FactoryArtworkCustody.Token(configuration) is not { } token) return StatusCode(503, new { error = "Factory read channel not configured." });
        if (assetId == Guid.Empty || request is null || request.WorkspaceId == Guid.Empty || request.BriefId == Guid.Empty || request.ExpectedVersion < 0)
            return BadRequest();
        // Wrong workspace is refused before any database or Factory read.
        if (FactoryArtworkCustody.InternalWorkspace(configuration) != request.WorkspaceId)
            return Conflict(new { error = "WORKSPACE_NOT_INTERNAL_ASSESSMENT", imported = false, providerCalls = 0 });
        try
        {
            var subject = User.FindFirst("sub")!.Value;
            var workspace = await planner.GetWorkspaceAsync(request.WorkspaceId, true, null, "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct);
            var brief = await production.BriefAsync(workspace.WorkspaceId, request.BriefId, ct);
            if (workspace.Status != Bliss.Domain.WeddingPlanner.WeddingPlannerStatuses.InternalAssessment)
                return Conflict(new { error = "WORKSPACE_NOT_INTERNAL_ASSESSMENT", imported = false, providerCalls = 0 });
            var (artwork, notFound, quality) = await FactoryArtworkCustody.Read(token, assetId, ct);
            if (notFound) return NotFound();
            var refusal = Refusal(workspace.WorkspaceId, FactoryArtworkCustody.InternalWorkspace(configuration), artwork, quality, brief,
                await CurrentBrand(workspace.WorkspaceId, ct), production.References().Select(x => x.ReferenceId));
            if (refusal is not null) return Conflict(new { error = refusal, imported = false, providerCalls = 0 });
            var saved = await production.SubmitAsync(workspace, brief.Id,
                new SubmitProductionCandidate(request.ExpectedVersion, request.Label, $"Held Factory parent artwork {assetId:D}; imported for Academy assessment.", "",
                    AcademyProductionService.FactoryJobKeyPrefix + assetId.ToString("D")),
                "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct, artwork!.Png, principal, null,
                new AcademyProductionService.FactoryImport(assetId, artwork.Sha256, artwork.Rights!, artwork.RightsVersion!.Value,
                    quality!.AcademyReferenceId!, StaffFactoryArtworkController.TaxonomyCodesSha256));
            return StatusCode(saved.Replay ? 200 : 201, new
            {
                candidateId = saved.Row.Id, version = saved.Row.Version, imageSha256 = saved.Row.ImageSha256, isReplay = saved.Replay,
                factory = new { jobId = assetId, rights = artwork.Rights, rightsVersion = artwork.RightsVersion, academyReferenceId = quality.AcademyReferenceId,
                    taxonomyCodesSha256 = StaffFactoryArtworkController.TaxonomyCodesSha256 },
                brandDnaBinding = AcademyProductionService.FactoryBrandBinding, producer = "UNVERIFIED", importer = "VERIFIED_SUBJECT",
                campaignReady = false, release = "HELD", delivery = "NOT_SENT", dispatchAuthorized = false, providerCalls = 0
            });
        }
        catch (WeddingPlannerNotFoundException) { return NotFound(); }
        catch (WeddingPlannerForbiddenException) { return StatusCode(403); }
        catch (WeddingPlannerConflictException) { return Conflict(new { error = "Candidate history changed or key bound to different artwork. Refresh." }); }
        catch (InvalidOperationException) { return BadRequest(new { error = "Invalid import requirements." }); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg
            && (pg.SqlState == PostgresErrorCodes.SerializationFailure || pg.SqlState == PostgresErrorCodes.UniqueViolation)) { return Conflict(); }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or TaskCanceledException or FormatException)
        { return StatusCode(503, new { error = "Verified Factory artwork unavailable." }); }
    }

    // Assessment-time custody of the imported candidate (the same check the Academy image and review routes enforce).
    [HttpGet("{briefId:guid}")]
    public async Task<IActionResult> Custody(Guid assetId, Guid briefId, [FromQuery] Guid workspaceId, CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (assetId == Guid.Empty || briefId == Guid.Empty || workspaceId == Guid.Empty) return BadRequest();
        if (FactoryArtworkCustody.InternalWorkspace(configuration) != workspaceId)
            return Conflict(new { error = "WORKSPACE_NOT_INTERNAL_ASSESSMENT", assessable = false, providerCalls = 0 });
        try
        {
            var subject = User.FindFirst("sub")!.Value;
            var workspace = await planner.GetWorkspaceAsync(workspaceId, true, null, "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct);
            await production.BriefAsync(workspace.WorkspaceId, briefId, ct);
            var key = AcademyProductionService.FactoryJobKeyPrefix + assetId.ToString("D");
            var candidate = await db.AcademyProductionCandidates.AsNoTracking().SingleOrDefaultAsync(x => x.BriefId == briefId && x.IdempotencyKey == key, ct);
            if (candidate is null) return NotFound();
            var custody = await FactoryArtworkCustody.Verify(db, configuration, production.References().Select(x => x.ReferenceId), workspace.WorkspaceId, candidate, ct);
            return Ok(new { candidateId = candidate.Id, jobId = assetId, boundSha256 = candidate.ImageSha256, custody,
                assessable = custody == FactoryArtworkCustody.Current, release = "HELD", delivery = "NOT_SENT", providerCalls = 0 });
        }
        catch (WeddingPlannerNotFoundException) { return NotFound(); }
        catch (WeddingPlannerForbiddenException) { return StatusCode(403); }
    }
}
