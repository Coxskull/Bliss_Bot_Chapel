using System.Text.Json;
using System.Text.RegularExpressions;
using Bliss.Api.Controllers;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-015 T02: custody of held Factory parent artwork imported for INTERNAL Academy assessment. One rule set is used at import
// and again at every assessment read (image, review): exact bytes re-hashed through the existing dedicated Bliss read channel,
// current CLEARED_FOR_CLIENT rights with a valid version, a valid quality record whose parent digest is those bytes, the
// generation receipt's Academy reference equal to the quality record's and still ACTIVE, and the exact same-transaction import
// binding. Imports are confined to the single owner-configured internal assessment workspace. Anything else is unavailable.
public static class FactoryArtworkCustody
{
    public const string WorkspaceSetting = "ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID";
    public const string Current = "CURRENT", Cleared = "CLEARED_FOR_CLIENT";
    private static readonly Regex Hex = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);

    public static bool IsFactoryKey(string? key) =>
        key is not null && key.StartsWith(AcademyProductionService.FactoryJobKeyPrefix, StringComparison.OrdinalIgnoreCase);

    // Exactly one configured internal assessment workspace; unset or invalid means imports and assessments are refused.
    public static Guid? InternalWorkspace(IConfiguration configuration) =>
        Guid.TryParseExact(configuration[WorkspaceSetting]?.Trim(), "D", out var id) && id != Guid.Empty ? id : null;

    // Demonstrably internal: the workspace carries the internal assessment status (never ACTIVE, so never commercial).
    public static Task<bool> IsInternalWorkspace(BlissDbContext db, Guid workspaceId, CancellationToken ct) =>
        db.WeddingPlannerWorkspaces.AsNoTracking().AnyAsync(x => x.Id == workspaceId && x.Status == Bliss.Domain.WeddingPlanner.WeddingPlannerStatuses.InternalAssessment, ct);

    public static string? Token(IConfiguration configuration) =>
        configuration["FACTORY_CHANNEL_TOKEN_BLISS"] is { } token && Hex.IsMatch(token) ? token : null;

    // Evidence checks shared by import (expectedSha256 null) and assessment (the candidate's bound digest).
    public static string? EvidenceRefusal(StaffFactoryArtworkController.VerifiedArtwork? artwork, StaffFactoryArtworkController.QualityView? quality,
        string? expectedSha256, IEnumerable<string> activeReferenceIds)
    {
        if (artwork is null) return "ARTWORK_UNVERIFIED";
        if (expectedSha256 is not null && artwork.Sha256 != expectedSha256) return "DIGEST_CHANGED";
        if (artwork.Rights != Cleared) return "RIGHTS_NOT_CLEARED_FOR_CLIENT";
        if (artwork.RightsVersion is not (>= 1)) return "RIGHTS_VERSION_UNKNOWN";
        if (quality is null) return "QUALITY_RECORD_INVALID";
        if (quality.Subjects.Count == 0 || quality.Subjects[0].Kind != "PARENT_ARTWORK" || quality.Subjects[0].Sha256 != artwork.Sha256)
            return "PARENT_DIGEST_MISMATCH";
        if (quality.AcademyReferenceId is null) return "ACADEMY_REFERENCE_MISSING";
        if (artwork.ReceiptAcademyReferenceId != quality.AcademyReferenceId) return "RECEIPT_REFERENCE_MISMATCH";
        if (!activeReferenceIds.Contains(quality.AcademyReferenceId, StringComparer.Ordinal)) return "ACADEMY_REFERENCE_INACTIVE";
        return null;
    }

    public static async Task<(StaffFactoryArtworkController.VerifiedArtwork? Artwork, bool NotFound, StaffFactoryArtworkController.QualityView? Quality)> Read(
        string token, Guid assetId, CancellationToken ct)
    {
        var id = assetId.ToString("D");
        using var files = await StaffFactoryArtworkController.ReadChannel(token, "owner/ad-jobs/" + id + "/files?which=artwork", 16 * 1024 * 1024, ct);
        var (artwork, notFound) = StaffFactoryArtworkController.ParseArtworkFile(files.RootElement, assetId, "artwork");
        if (artwork is null) return (null, notFound, null);
        using var quality = await StaffFactoryArtworkController.ReadChannel(token, "owner/ad-jobs/" + id + "/quality-reviews", 128 * 1024, ct);
        return (artwork, false, StaffFactoryArtworkController.ParseQuality(quality.RootElement, assetId));
    }

    // The exact import binding of this candidate: same workspace, brief, digest and job key; exactly one distinct binding.
    public static async Task<AcademyProductionService.FactoryImportBinding?> Binding(BlissDbContext db, Guid workspaceId,
        AcademyProductionCandidate candidate, CancellationToken ct)
    {
        var bindings = (await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x => x.WorkspaceId == workspaceId && x.Action == AcademyProductionService.FactoryImportAction).Select(x => x.Detail).ToListAsync(ct))
            .Select(AcademyProductionService.ParseFactoryImport)
            .Where(x => x is not null && x.CandidateId == candidate.Id && x.BriefId == candidate.BriefId && x.ArtworkSha256 == candidate.ImageSha256
                && candidate.IdempotencyKey == AcademyProductionService.FactoryJobKeyPrefix + x.JobId.ToString("D"))
            .Distinct().ToList();
        return bindings.Count == 1 ? bindings[0] : null;
    }

    // Assessment-time custody of an imported candidate. Returns CURRENT or the reason it is unavailable.
    public static async Task<string> Verify(BlissDbContext db, IConfiguration configuration, IEnumerable<string> activeReferenceIds,
        Guid workspaceId, AcademyProductionCandidate candidate, CancellationToken ct)
    {
        if (InternalWorkspace(configuration) != workspaceId || !await IsInternalWorkspace(db, workspaceId, ct)) return "WORKSPACE_NOT_INTERNAL_ASSESSMENT";
        if (await Binding(db, workspaceId, candidate, ct) is not { } binding) return "IMPORT_BINDING_INVALID";
        if (Token(configuration) is not { } token) return "UNAVAILABLE";
        try
        {
            var (artwork, notFound, quality) = await Read(token, binding.JobId, ct);
            if (notFound) return "UNAVAILABLE";
            var refusal = EvidenceRefusal(artwork, quality, candidate.ImageSha256, activeReferenceIds);
            if (refusal is not null) return refusal;
            return quality!.AcademyReferenceId != binding.AcademyReferenceId ? "REFERENCE_CHANGED" : Current;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException or FormatException)
        { return "UNAVAILABLE"; }
    }
}
