using System.Text.Json;
using System.Text.RegularExpressions;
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
    private static readonly Regex Hex = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
    private string? Token => configuration["FACTORY_CHANNEL_TOKEN_BLISS"];
    private bool Allowed() => auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);
    private void NoStore() { Response.Headers.CacheControl = "private, no-store"; Response.Headers["X-Content-Type-Options"] = "nosniff"; }
    public const string Cleared = "CLEARED_FOR_CLIENT";

    // Every import precondition, from evidence already verified by the gallery parsers. Null means importable.
    public static string? Refusal(StaffFactoryArtworkController.VerifiedArtwork? artwork, StaffFactoryArtworkController.QualityView? quality,
        AcademyProductionBrief brief, WeddingPlannerBrandDna? currentBrand, IEnumerable<string> activeReferenceIds)
    {
        if (artwork is null) return "ARTWORK_UNVERIFIED";
        if (artwork.Rights != Cleared) return "RIGHTS_NOT_CLEARED_FOR_CLIENT";
        if (artwork.RightsVersion is not (>= 1)) return "RIGHTS_VERSION_UNKNOWN";
        if (quality is null) return "QUALITY_RECORD_INVALID";
        // The parent subject is the exact bytes just re-hashed; derivatives are out of scope.
        if (quality.Subjects.Count == 0 || quality.Subjects[0].Kind != "PARENT_ARTWORK" || quality.Subjects[0].Sha256 != artwork.Sha256)
            return "PARENT_DIGEST_MISMATCH";
        if (quality.AcademyReferenceId is null) return "ACADEMY_REFERENCE_MISSING";
        if (quality.AcademyReferenceId != brief.ReferenceId) return "ACADEMY_REFERENCE_MISMATCH";
        if (!activeReferenceIds.Contains(quality.AcademyReferenceId, StringComparer.Ordinal)) return "ACADEMY_REFERENCE_INACTIVE";
        if (currentBrand is null || currentBrand.Status != "CONFIRMED" || currentBrand.Id != brief.BrandDnaId) return "BRAND_DNA_NOT_CURRENT_CONFIRMED";
        return null;
    }

    private async Task<(StaffFactoryArtworkController.VerifiedArtwork? Artwork, bool NotFound, StaffFactoryArtworkController.QualityView? Quality)> Evidence(
        Guid assetId, string token, CancellationToken ct)
    {
        var id = assetId.ToString("D");
        using var files = await StaffFactoryArtworkController.ReadChannel(token, "owner/ad-jobs/" + id + "/files?which=artwork", 16 * 1024 * 1024, ct);
        var (artwork, notFound) = StaffFactoryArtworkController.ParseArtworkFile(files.RootElement, assetId, "artwork");
        if (artwork is null) return (null, notFound, null);
        using var quality = await StaffFactoryArtworkController.ReadChannel(token, "owner/ad-jobs/" + id + "/quality-reviews", 128 * 1024, ct);
        return (artwork, false, StaffFactoryArtworkController.ParseQuality(quality.RootElement, assetId));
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
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503, new { error = "Factory read channel not configured." });
        if (assetId == Guid.Empty || request is null || request.WorkspaceId == Guid.Empty || request.BriefId == Guid.Empty || request.ExpectedVersion < 0)
            return BadRequest();
        try
        {
            var subject = User.FindFirst("sub")!.Value;
            var workspace = await planner.GetWorkspaceAsync(request.WorkspaceId, true, null, "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct);
            var brief = await production.BriefAsync(workspace.WorkspaceId, request.BriefId, ct);
            var (artwork, notFound, quality) = await Evidence(assetId, token, ct);
            if (notFound) return NotFound();
            var refusal = Refusal(artwork, quality, brief, await CurrentBrand(workspace.WorkspaceId, ct), production.References().Select(x => x.ReferenceId));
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

    // Assessment-time re-check: the imported candidate's bound digest against the Factory's current bytes and rights.
    [HttpGet("{briefId:guid}")]
    public async Task<IActionResult> Custody(Guid assetId, Guid briefId, [FromQuery] Guid workspaceId, CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503, new { error = "Factory read channel not configured." });
        if (assetId == Guid.Empty || briefId == Guid.Empty || workspaceId == Guid.Empty) return BadRequest();
        try
        {
            var subject = User.FindFirst("sub")!.Value;
            var workspace = await planner.GetWorkspaceAsync(workspaceId, true, null, "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct);
            await production.BriefAsync(workspace.WorkspaceId, briefId, ct);
            var key = AcademyProductionService.FactoryJobKeyPrefix + assetId.ToString("D");
            var candidate = await db.AcademyProductionCandidates.AsNoTracking().Where(x => x.BriefId == briefId && x.IdempotencyKey == key)
                .Select(x => new { x.Id, x.ImageSha256 }).SingleOrDefaultAsync(ct);
            if (candidate is null) return NotFound();
            var (artwork, notFound, _) = await Evidence(assetId, token, ct);
            var custody = notFound || artwork is null ? "UNAVAILABLE"
                : artwork.Sha256 != candidate.ImageSha256 ? "DIGEST_CHANGED"
                : artwork.Rights != Cleared ? "RIGHTS_CHANGED" : "CURRENT";
            return Ok(new { candidateId = candidate.Id, jobId = assetId, boundSha256 = candidate.ImageSha256, custody,
                currentRights = artwork?.Rights, currentRightsVersion = artwork?.RightsVersion,
                assessable = custody == "CURRENT", release = "HELD", delivery = "NOT_SENT", providerCalls = 0 });
        }
        catch (WeddingPlannerNotFoundException) { return NotFound(); }
        catch (WeddingPlannerForbiddenException) { return StatusCode(403); }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException or FormatException)
        { return Ok(new { jobId = assetId, custody = "UNAVAILABLE", assessable = false, release = "HELD", delivery = "NOT_SENT", providerCalls = 0 }); }
    }
}
