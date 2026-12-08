using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bliss.Domain.CreativeAcademy;
using Bliss.Domain.Entities;
using Bliss.Domain.WeddingPlanner;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Operations;

public sealed record CreateProductionBrief(Guid BrandDnaId, string Family, string Headline, string Cta, string IdempotencyKey);
public sealed record SubmitProductionCandidate(int ExpectedVersion, string Label, string Notes, string ImageBase64, string IdempotencyKey);
public sealed record RecordProductionReview(int ExpectedVersion, string Decision, string Customization,
    string QualityParity, string Originality, string GeographicAuthenticity, bool CriticalDefect,
    string Rationale, string Preserve, string Repair, string IdempotencyKey);

public sealed class AcademyProductionService(BlissDbContext db, BlueprintPhaseService references)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
    private static string Text(string? value, int max, bool required = true)
    {
        var text = (value ?? "").Trim();
        if (text.Length > max || required && text.Length == 0) throw new InvalidOperationException($"Text must be {(required ? "1" : "0")} to {max} characters.");
        return text;
    }
    public IReadOnlyList<AcademyReferenceRecord> References() => references.ReadReferences()
        .Where(x => x.Lifecycle == ReferenceLibrary.Active && x.AssetPresent && !string.IsNullOrWhiteSpace(x.Learn) && !string.IsNullOrWhiteSpace(x.DoNotCopy)).ToList();
    public Task<List<AcademyProductionBrief>> ListAsync(Guid workspace, CancellationToken ct) =>
        db.AcademyProductionBriefs.AsNoTracking().Where(x => x.WorkspaceId == workspace).OrderBy(x => x.CreatedAt).ToListAsync(ct);
    public async Task<AcademyProductionBrief> BriefAsync(Guid workspace, Guid id, CancellationToken ct) =>
        await db.AcademyProductionBriefs.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == workspace && x.Id == id, ct)
        ?? throw new WeddingPlannerNotFoundException("Production brief was not found.");
    public async Task<AcademyProductionCandidate> CandidateAsync(Guid brief, Guid id, CancellationToken ct) =>
        await db.AcademyProductionCandidates.AsNoTracking().SingleOrDefaultAsync(x => x.BriefId == brief && x.Id == id, ct)
        ?? throw new WeddingPlannerNotFoundException("Production candidate was not found.");
    // T02 judgment independence. Proof comes only from VerifiedPrincipal bindings (append-only audit events written in the
    // same transaction as the exact candidate/review/AI-run row, from the server-validated issuer and subject). ActorLabel is
    // never parsed as proof: names, emails, UNKNOWN, DEV_OPERATOR and UUID-shaped labels are not subject-bound.
    //   INDEPENDENT              both sides verified, same issuer, different subjects
    //   SELF_REVIEW              both verified with the same issuer and subject, or equal usable labels
    //   INDEPENDENCE_UNVERIFIED  anything else (legacy rows, unauthenticated/dev identity, mixed issuers, one side unproven)
    public const string AiRunKeyPrefix = "ai-run-", AttachmentAction = "ACADEMY_AI_ATTACHMENT_BOUND", AttachmentSchema = "alpha.academy-ai-attachment/v1";
    // T02 custody-bound import of held Factory parent artwork (alpha.academy-factory-import/v1). The Factory records no
    // verified requester, so the producer stays UNVERIFIED; the importer is recorded as ACADEMY_IMPORTER, never producer.
    // Brand DNA/brief are the Bliss assessment context only: the Factory did not generate against them.
    public const string FactoryJobKeyPrefix = "factory-job-", FactoryImportAction = "ACADEMY_FACTORY_IMPORT_BOUND", FactoryImportSchema = "alpha.academy-factory-import/v1";
    public const string FactoryBrandBinding = "BRIEF_CONTEXT_NOT_GENERATION_BOUND";
    public sealed record FactoryImport(Guid JobId, string ArtworkSha256, string Rights, int RightsVersion, string AcademyReferenceId, string TaxonomyCodesSha256);
    public sealed record FactoryImportBinding(string Schema, Guid CandidateId, Guid BriefId, Guid BrandDnaId, Guid JobId, string ArtworkSha256,
        string Rights, int RightsVersion, string AcademyReferenceId, string TaxonomyCodesSha256, string BrandDnaBinding, string Producer);
    public static FactoryImportBinding? ParseFactoryImport(string? detail)
    {
        if (string.IsNullOrEmpty(detail) || detail.Length > 2000) return null;
        try
        {
            var b = JsonSerializer.Deserialize<FactoryImportBinding>(detail, Json);
            return b is not null && b.Schema == FactoryImportSchema && b.CandidateId != Guid.Empty && b.JobId != Guid.Empty && b.BriefId != Guid.Empty
                && b.ArtworkSha256 is { Length: 64 } ? b : null;
        }
        catch (JsonException) { return null; }
    }
    private sealed record AttachmentBinding(string Schema, Guid CandidateId, Guid RunId, string ImageSha256);
    private static AttachmentBinding? ParseAttachment(string? detail)
    {
        if (string.IsNullOrEmpty(detail) || detail.Length > 2000) return null;
        try
        {
            var b = JsonSerializer.Deserialize<AttachmentBinding>(detail, Json);
            return b is not null && b.Schema == AttachmentSchema && b.CandidateId != Guid.Empty && b.RunId != Guid.Empty
                && b.ImageSha256 is { Length: 64 } ? b : null;
        }
        catch (JsonException) { return null; }
    }
    public const string Independent = "INDEPENDENT", SelfReview = "SELF_REVIEW", Unverified = "INDEPENDENCE_UNVERIFIED";
    private static readonly string[] Unresolved = ["UNKNOWN", "DEV_OPERATOR"];
    public static string Judgment(VerifiedPrincipal? producer, string? producerLabel, VerifiedPrincipal? reviewer, string? reviewerLabel)
    {
        if (producer is not null && reviewer is not null)
        {
            if (!string.Equals(producer.Issuer, reviewer.Issuer, StringComparison.Ordinal)) return Unverified;
            return string.Equals(producer.Subject, reviewer.Subject, StringComparison.OrdinalIgnoreCase) ? SelfReview : Independent;
        }
        static bool Usable(string? x) => !string.IsNullOrWhiteSpace(x) && !Unresolved.Contains(x.Trim(), StringComparer.OrdinalIgnoreCase);
        // Same usable label is the same actor even without proof; it keeps self-review visible for legacy rows.
        return Usable(producerLabel) && Usable(reviewerLabel)
            && string.Equals(producerLabel!.Trim(), reviewerLabel!.Trim(), StringComparison.OrdinalIgnoreCase) ? SelfReview : Unverified;
    }
    // Quality of the latest candidate from its LATEST judgment. A PASS row must itself be consistent (all four gates PASS,
    // no critical defect) and is INDEPENDENT_PASS only when that review's judgment is proven INDEPENDENT.
    public static string Quality(AcademyProductionReview? latest, string? latestJudgment, bool geographyGrounded = true)
    {
        if (latest is null) return "NOT_REVIEWED";
        if (latest.Decision != "PASS") return latest.Decision;
        var gates = new[] { latest.Customization, latest.QualityParity, latest.Originality, latest.GeographicAuthenticity };
        if (latest.CriticalDefect || gates.Any(g => g != "PASS")) return "PASS_RECORD_INCONSISTENT";
        // T03: a geographic-authenticity PASS counts only if staff market evidence for the brief existed when it was recorded.
        if (!geographyGrounded) return "PASS_GEOGRAPHY_EVIDENCE_MISSING";
        return latestJudgment switch
        {
            Independent => "INDEPENDENT_PASS", SelfReview => "PASS_SELF_REVIEW_ONLY", _ => "PASS_INDEPENDENCE_UNVERIFIED"
        };
    }

    // T02 no-provider Academy correction plan. Academy reviews record the four structured gates but no structured ACA-6
    // rejection-code field, so the plan maps ONLY recorded gate failures to the existing fixed, code-owned gate lines
    // (PaidStarterCorrectionPlan.GateLines); codes are reported NOT_RECORDED and never inferred from rationale/repair text.
    // A REVISE/FAIL with no failed gate has no structured reason: UNAVAILABLE_NO_STRUCTURED_REASONS. Authorizes nothing.
    public const string AcademyPlanSchema = "alpha.academy-correction-plan/v1";
    public sealed record AcademyCorrectionPlan(string Schema, Guid BriefId, Guid CandidateId, string CandidateImageSha256, Guid ReviewId,
        int ReviewVersion, string Decision, string RejectionCodes, string[] FailedGates, string[] CorrectionLines, bool CriticalDefect,
        string Status, bool GenerationAuthorized, int ProviderCalls)
    {
        // T03: the brief's own market and copy language for a geographic repair (from the exact brief snapshot), else null.
        // Omitted when null so plans without a geographic failure keep their pre-T03 canonical bytes and digest.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? TargetMarket { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? TargetLanguage { get; init; }
    }
    public static AcademyCorrectionPlan? CorrectionPlan(AcademyProductionReview? review, Guid briefId, string candidateImageSha256,
        string? market = null, string? language = null)
    {
        if (review is null || review.Decision is not ("REVISE" or "FAIL")) return null;
        var gates = new[] { ("CUSTOMIZATION", review.Customization), ("QUALITY_PARITY", review.QualityParity),
            ("ORIGINALITY", review.Originality), ("GEOGRAPHIC_AUTHENTICITY", review.GeographicAuthenticity) }
            .Where(g => g.Item2 == "FAIL").Select(g => g.Item1).ToArray();
        var lines = gates.Select(g => PaidStarterCorrectionPlan.GateLines[g]).Distinct(StringComparer.Ordinal).ToArray();
        var geographic = gates.Contains("GEOGRAPHIC_AUTHENTICITY");
        return new(AcademyPlanSchema, briefId, review.CandidateId, candidateImageSha256, review.Id, review.Version, review.Decision,
            "NOT_RECORDED", gates, lines, review.CriticalDefect,
            gates.Length == 0 ? "UNAVAILABLE_NO_STRUCTURED_REASONS" : "PLAN_ONLY_NO_GENERATION", false, 0)
        { TargetMarket = geographic ? market : null, TargetLanguage = geographic ? language : null };
    }
    public static string PlanSha256(AcademyCorrectionPlan plan) => Hash(Serialize(plan));

    // ---- T03 geographic evidence ----
    // Academy briefs record the Brand DNA market/language and a casting decision; production briefs are prepared with
    // marketResearchComplete=false, so their casting is MARKET_RESEARCH_REQUIRED. Evidence is recorded explicitly: an append-only
    // GEOGRAPHY_EVIDENCE_RECORDED audit event by a verified staff principal, scoped to the exact workspace, brief, Brand DNA revision,
    // market and language. It means STAFF-RECORDED evidence only: the sources and the visual authenticity are NOT independently
    // validated by the system, and the reviewer's own geographic gate remains the judgment. Nothing is inferred from names or text.
    // Evidence never upgrades an earlier verdict: each review is bound, in the same transaction that saves it, to the digests of the
    // evidence that existed when it was recorded (ACADEMY_REVIEW_GEOGRAPHY_BOUND). Evidence added later requires a fresh review.
    public const string GeographyEvidenceAction = "GEOGRAPHY_EVIDENCE_RECORDED", GeographyEvidenceSchema = "alpha.academy-geography-evidence/v1";
    public const string ReviewGeographyAction = "ACADEMY_REVIEW_GEOGRAPHY_BOUND", ReviewGeographySchema = "alpha.academy-review-geography/v1";
    public const string UnspecifiedMarket = "Unspecified market", UnconfirmedLanguage = "Language to be confirmed";
    public const string EvidenceRecorded = "STAFF_EVIDENCE_RECORDED", NoEvidence = "NO_EVIDENCE_RECORDED", LocaleUnstated = "LOCALE_UNSTATED",
        ResearchNotRequired = "RESEARCH_NOT_REQUIRED", NotIndependentlyValidated = "STAFF_RECORDED_NOT_INDEPENDENTLY_VALIDATED";
    public sealed record GeographySource(string Description, string? Url);
    public sealed record RecordGeographyEvidence(IReadOnlyList<GeographySource?>? Sources, string IdempotencyKey);
    public sealed record GeographyEvidence(string Schema, Guid WorkspaceId, Guid BriefId, Guid BrandDnaId, int BrandDnaVersion, string Market, string Language,
        GeographySource[] Sources, string Issuer, string Subject, string IdempotencyKey, DateTime RecordedAt);
    public sealed record StoredGeographyEvidence(GeographyEvidence Evidence, string Sha256);
    public sealed record ReviewGeography(string Schema, Guid ReviewId, Guid BriefId, string[] EvidenceSha256);
    public sealed record GeographyBasis(string Market, string Language, string CastingStatus, bool ResearchRequired, Guid BrandDnaId, int BrandDnaVersion);

    public static GeographyBasis Basis(AcademyProductionBrief brief)
    {
        using var production = JsonDocument.Parse(brief.ProductionBriefJson);
        using var brand = JsonDocument.Parse(brief.BrandSnapshotJson);
        var root = production.RootElement;
        static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var casting = root.TryGetProperty("casting", out var c) ? c : default;
        var market = Str(root, "market");
        var status = casting.ValueKind == JsonValueKind.Object ? Str(casting, "status") : "";
        // Research is not required ONLY for the exact casting decisions that say so (advertiser-approved people, or a known market
        // with research recorded complete), with researchRequired literally false and the casting bound to the brief's own market.
        var notRequired = casting.ValueKind == JsonValueKind.Object && status is "ADVERTISER_ASSET" or "LOCALLY_PLAUSIBLE_DEFAULT"
            && casting.TryGetProperty("researchRequired", out var rr) && rr.ValueKind == JsonValueKind.False
            && string.Equals(Str(casting, "market"), market, StringComparison.Ordinal);
        return new(market, Str(root, "language"), status, !notRequired,
            brief.BrandDnaId, brand.RootElement.TryGetProperty("version", out var v) && v.TryGetInt32(out var n) ? n : 0);
    }
    public static bool LocaleStated(GeographyBasis basis) =>
        !string.IsNullOrWhiteSpace(basis.Market) && basis.Market != UnspecifiedMarket
        && !string.IsNullOrWhiteSpace(basis.Language) && basis.Language != UnconfirmedLanguage;
    // Evidence applies only to the exact workspace, brief, Brand DNA revision, market and language it was recorded for.
    public static bool Applies(GeographyEvidence e, Guid workspace, Guid briefId, GeographyBasis basis) =>
        e.WorkspaceId == workspace && e.BriefId == briefId && e.BrandDnaId == basis.BrandDnaId && e.BrandDnaVersion == basis.BrandDnaVersion
        && string.Equals(e.Market, basis.Market, StringComparison.Ordinal) && string.Equals(e.Language, basis.Language, StringComparison.Ordinal);
    // Status of the brief's evidence now (not of any verdict).
    public static string EvidenceStatus(GeographyBasis basis, IEnumerable<GeographyEvidence> applicable) =>
        !LocaleStated(basis) ? LocaleUnstated : !basis.ResearchRequired ? ResearchNotRequired : applicable.Any() ? EvidenceRecorded : NoEvidence;
    // Whether ONE review was recorded with applicable evidence already present (its bound digests), never later evidence.
    public static bool ReviewHadEvidence(GeographyBasis basis, IReadOnlyCollection<string> boundDigests, IReadOnlyDictionary<string, bool> applicableByDigest) =>
        LocaleStated(basis) && (!basis.ResearchRequired || boundDigests.Any(d => applicableByDigest.GetValueOrDefault(d)));

    private static T? ParseDetail<T>(string? detail) where T : class
    {
        if (string.IsNullOrEmpty(detail) || detail.Length > 2000) return null;
        try { return JsonSerializer.Deserialize<T>(detail, Json); } catch (JsonException) { return null; }
    }
    private static GeographyEvidence? ParseGeography(string? detail) =>
        ParseDetail<GeographyEvidence>(detail) is { } e && e.Schema == GeographyEvidenceSchema && e.BriefId != Guid.Empty && e.WorkspaceId != Guid.Empty
            && e.Sources is { Length: > 0 } && e.Sources.All(s => s is not null) && !string.IsNullOrEmpty(e.Issuer)
            && Guid.TryParseExact(e.Subject, "D", out var s) && s != Guid.Empty ? e : null;
    // All well-formed evidence events for the brief, oldest first. Plain appends have no unique key in the existing audit table, so
    // two concurrent requests with one key can both be stored; readback keeps only the FIRST record per key (later duplicates,
    // identical or not, are ignored). Sequential retries replay; concurrency safety is first-wins readback, not storage uniqueness.
    public Task<List<StoredGeographyEvidence>> GeographyEvidenceAsync(Guid workspace, Guid briefId, CancellationToken ct) =>
        GeographyEvidenceAsync(db, workspace, briefId, ct);
    public static async Task<List<StoredGeographyEvidence>> GeographyEvidenceAsync(BlissDbContext db, Guid workspace, Guid briefId, CancellationToken ct) =>
        (await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.WorkspaceId == workspace && x.Action == GeographyEvidenceAction)
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.Id).Select(x => x.Detail).ToListAsync(ct))
        .Select(d => (Detail: d, Evidence: ParseGeography(d))).Where(x => x.Evidence is not null && x.Evidence.BriefId == briefId && x.Evidence.WorkspaceId == workspace)
        .GroupBy(x => x.Evidence!.IdempotencyKey, StringComparer.Ordinal).Select(g => g.First())
        .Select(x => new StoredGeographyEvidence(x.Evidence!, Hash(x.Detail!))).ToList();
    private Task<Dictionary<Guid, string[]>> ReviewGeographyAsync(Guid workspace, Guid briefId, CancellationToken ct) =>
        ReviewGeographyAsync(db, workspace, briefId, ct);
    private static async Task<Dictionary<Guid, string[]>> ReviewGeographyAsync(BlissDbContext db, Guid workspace, Guid briefId, CancellationToken ct) =>
        (await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.WorkspaceId == workspace && x.Action == ReviewGeographyAction)
            .OrderBy(x => x.OccurredAt).Select(x => x.Detail).ToListAsync(ct))
        .Select(ParseDetail<ReviewGeography>)
        .Where(x => x is not null && x.Schema == ReviewGeographySchema && x.BriefId == briefId && x.EvidenceSha256 is not null)
        .GroupBy(x => x!.ReviewId).ToDictionary(g => g.Key, g => g.First()!.EvidenceSha256);

    // One shared answer for every path that acts on a review (paid Starter status, preview/approve and staff status): was THIS review
    // recorded with applicable staff market evidence already bound to it (or is research exactly not required)? Read-only; never
    // looks at evidence added after the review, never changes stored judgments or customer records.
    public const string GeographyEvidenceRequired = "STAFF_GEOGRAPHY_EVIDENCE_REQUIRED";
    public static async Task<bool> ReviewRecordedWithGeographyEvidenceAsync(BlissDbContext db, Guid workspace, Guid briefId, Guid reviewId, CancellationToken ct)
    {
        var brief = await db.AcademyProductionBriefs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == briefId && x.WorkspaceId == workspace, ct);
        var belongs = brief is not null && await db.AcademyProductionReviews.AsNoTracking().AnyAsync(x => x.Id == reviewId
            && db.AcademyProductionCandidates.Any(c => c.Id == x.CandidateId && c.BriefId == briefId), ct);
        if (!belongs) return false;
        var basis = Basis(brief!);
        if (!LocaleStated(basis)) return false;
        if (!basis.ResearchRequired) return true;
        var bound = (await ReviewGeographyAsync(db, workspace, briefId, ct)).GetValueOrDefault(reviewId) ?? Array.Empty<string>();
        if (bound.Length == 0) return false;
        var applicable = (await GeographyEvidenceAsync(db, workspace, briefId, ct)).ToDictionary(x => x.Sha256, x => Applies(x.Evidence, workspace, briefId, basis), StringComparer.Ordinal);
        return ReviewHadEvidence(basis, bound, applicable);
    }

    // Paid Starter, only when StarterGeographyEvidenceRequested is on: HELD unless the latest review was recorded with applicable
    // evidence, or an artwork release already exists for this exact campaign, candidate, review and approved decision (already
    // fulfilled: preserved as it is and never re-held). Callers keep every existing check; this only adds a hold.
    public static async Task<bool> StarterGeographyHeldAsync(BlissDbContext db, Guid workspace, Guid briefId, Guid campaignId,
        Guid candidateId, string imageSha256, Guid reviewId, CancellationToken ct)
    {
        if (await ReviewRecordedWithGeographyEvidenceAsync(db, workspace, briefId, reviewId, ct)) return false;
        var approval = await db.CandidateApprovalDecisions.AsNoTracking().Where(x => x.CandidateId == candidateId && x.ScopeKey == "ADVERTISER")
            .OrderByDescending(x => x.Version).Select(x => new { x.Id, x.ReviewId, x.Decision }).FirstOrDefaultAsync(ct);
        if (approval is null || approval.ReviewId != reviewId || approval.Decision != "APPROVE") return true;
        var suffix = StarterArtworkDelivery.Suffix(campaignId, candidateId, reviewId, approval.Id, imageSha256);
        return !await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x => x.WorkspaceId == workspace
            && x.Action == StarterArtworkDelivery.ReleaseAction && x.ActorType == "OPERATOR" && x.Outcome == "RELEASED"
            && x.Detail != null && x.Detail.EndsWith(suffix), ct);
    }

    private static GeographySource[] ValidSources(IReadOnlyList<GeographySource?>? sources)
    {
        if (sources is null || sources.Count is < 1 or > 3) throw new InvalidOperationException("Record one to three genuine market sources.");
        return sources.Select(s =>
        {
            if (s is null) throw new InvalidOperationException("Every market source needs a description.");
            var description = Text(s.Description, 400);
            if (description.Length < 20) throw new InvalidOperationException("Describe each market source in at least 20 characters.");
            var url = string.IsNullOrWhiteSpace(s.Url) ? null : s.Url.Trim();
            if (url is not null && (url.Length > 300 || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("A source URL must be an absolute https URL.");
            return new GeographySource(description, url);
        }).ToArray();
    }

    // Records staff market evidence for a brief. Requires a verified staff principal. A sequential retry with the same key, the same
    // issuer and subject, and the same sources replays; anything else under that key conflicts.
    public async Task<(StoredGeographyEvidence Stored, bool Replay)> RecordGeographyAsync(WeddingPlannerWorkspaceResult workspace, Guid briefId,
        RecordGeographyEvidence request, VerifiedPrincipal principal, string actorType, string actorLabel, string? requestId, CancellationToken ct)
    {
        var brief = await BriefAsync(workspace.WorkspaceId, briefId, ct);
        var basis = Basis(brief);
        if (!LocaleStated(basis)) throw new InvalidOperationException("The brief's Brand DNA must state a specific market and language before evidence is recorded.");
        var key = Text(request.IdempotencyKey, 128);
        var sources = ValidSources(request.Sources);
        var existing = (await GeographyEvidenceAsync(workspace.WorkspaceId, briefId, ct)).FirstOrDefault(x => x.Evidence.IdempotencyKey == key);
        if (existing is not null)
            return existing.Evidence.Issuer == principal.Issuer && existing.Evidence.Subject == principal.Subject && existing.Evidence.Sources.SequenceEqual(sources)
                ? (existing, true) : throw new WeddingPlannerConflictException("This idempotency key already recorded different evidence.");
        var evidence = new GeographyEvidence(GeographyEvidenceSchema, workspace.WorkspaceId, briefId, basis.BrandDnaId, basis.BrandDnaVersion, basis.Market,
            basis.Language, sources, principal.Issuer, principal.Subject, key, DateTime.UtcNow);
        var detail = Serialize(evidence);
        // The existing append-only audit column holds at most 2000 characters; no schema change is made for evidence.
        if (detail.Length > 2000) throw new InvalidOperationException("The market evidence is too long. Shorten the source descriptions.");
        db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent
        {
            Id = Guid.NewGuid(), AdvertiserId = workspace.AdvertiserId, WorkspaceId = workspace.WorkspaceId, Action = GeographyEvidenceAction,
            ActorType = actorType, ActorLabel = actorLabel, Outcome = "APPENDED", RequestId = requestId, Detail = detail, OccurredAt = evidence.RecordedAt
        });
        await db.SaveChangesAsync(ct);
        return (new StoredGeographyEvidence(evidence, Hash(detail)), false);
    }

    // includeFactoryImports=false (ordinary advertiser-scoped reads): held Factory imports are internal assessment material and are
    // omitted entirely (candidates, reviews, judgments, custody metadata). Staff and authorized reviewers see them.
    public async Task<object> HistoryAsync(Guid workspace, Guid id, CancellationToken ct, bool includeFactoryImports = true)
    {
        var brief = await BriefAsync(workspace, id, ct);
        var candidates = await db.AcademyProductionCandidates.AsNoTracking().Where(x => x.BriefId == id).OrderBy(x => x.Version)
            .Select(x => new { x.Id, x.BriefId, x.Version, x.ExpectedVersion, x.Label, x.Notes, x.ImageSha256, x.ActorLabel, x.IdempotencyKey, x.CreatedAt }).ToListAsync(ct);
        if (!includeFactoryImports) candidates = candidates.Where(x => !x.IdempotencyKey.StartsWith(FactoryJobKeyPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var visible = candidates.Select(x => x.Id).ToHashSet();
        var reviews = (await db.AcademyProductionReviews.AsNoTracking().Where(x => db.AcademyProductionCandidates.Any(c => c.BriefId == id && c.Id == x.CandidateId))
            .OrderBy(x => x.CreatedAt).ToListAsync(ct)).Where(x => visible.Contains(x.CandidateId)).ToList();
        // Verified-principal bindings for this workspace; a binding counts only for its exact kind and row id.
        var bindings = (await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x => x.WorkspaceId == workspace && x.Action == VerifiedPrincipal.AuditAction).Select(x => x.Detail).ToListAsync(ct))
            .Select(VerifiedPrincipal.Parse).Where(x => x is not null).Select(x => x!.Value)
            .GroupBy(x => (x.Kind, x.RowId)).Where(g => g.Select(p => p.Principal).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Principal);
        VerifiedPrincipal? Bound(string kind, Guid row) => bindings.GetValueOrDefault((kind, row));
        // The producer of an AI draft is the run REQUESTER (not whoever attached it), but only when the candidate was created by a
        // server-controlled attachment path: an ACADEMY_AI_ATTACHMENT_BOUND event for this exact candidate and run, written in the
        // candidate's transaction, AND the stored run output digest equals the candidate image digest. A reserved-prefix key alone
        // (legacy rows, crafted keys, different bytes) is never provenance: such candidates are UNVERIFIED, never independent.
        var attachments = (await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x => x.WorkspaceId == workspace && x.Action == AttachmentAction).Select(x => x.Detail).ToListAsync(ct))
            .Select(ParseAttachment).Where(x => x is not null).Select(x => x!)
            .GroupBy(x => x.CandidateId).Where(g => g.Distinct().Count() == 1).ToDictionary(g => g.Key, g => g.First());
        var runIds = attachments.Values.Select(x => x.RunId).Distinct().ToList();
        var runs = await db.ControlledAiRuns.AsNoTracking().Where(x => runIds.Contains(x.Id) && x.WorkspaceId == workspace && x.BriefId == id && x.Kind == "IMAGE")
            .Select(x => new { x.Id, x.ActorLabel, x.OutputSha256 }).ToDictionaryAsync(x => x.Id, ct);
        var imports = (await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x => x.WorkspaceId == workspace && x.Action == FactoryImportAction).Select(x => x.Detail).ToListAsync(ct))
            .Select(ParseFactoryImport).Where(x => x is not null && x.BriefId == id).Select(x => x!)
            .GroupBy(x => x.CandidateId).Where(g => g.Distinct().Count() == 1).ToDictionary(g => g.Key, g => g.First());
        (string Role, string? Label, VerifiedPrincipal? Principal) Producer(Guid candidateId, string key, string label, string imageSha)
        {
            // Imported Factory artwork: the Factory's requester is not a verified principal, so the producer is always unverified.
            if (key.StartsWith(FactoryJobKeyPrefix, StringComparison.OrdinalIgnoreCase))
                return imports.TryGetValue(candidateId, out var imported) && key == FactoryJobKeyPrefix + imported.JobId.ToString("D") && imported.ArtworkSha256 == imageSha
                    ? ("FACTORY_JOB_UNVERIFIED_REQUESTER", null, null) : ("FACTORY_IMPORT_PROVENANCE_UNVERIFIED", null, null);
            if (!key.StartsWith(AiRunKeyPrefix, StringComparison.OrdinalIgnoreCase)) return ("SUBMITTER", label, Bound(VerifiedPrincipal.AcademyCandidate, candidateId));
            return attachments.TryGetValue(candidateId, out var bound) && key == AiRunKeyPrefix + bound.RunId.ToString("D")
                && bound.ImageSha256 == imageSha && runs.TryGetValue(bound.RunId, out var run) && run.OutputSha256 == imageSha
                ? ("AI_RUN_REQUESTER", run.ActorLabel, Bound(VerifiedPrincipal.AiRunRequest, run.Id))
                : ("AI_DRAFT_PROVENANCE_UNVERIFIED", null, null);
        }
        var producers = candidates.ToDictionary(x => x.Id, x => Producer(x.Id, x.IdempotencyKey, x.ActorLabel, x.ImageSha256));
        static string Evidence(VerifiedPrincipal? p) => p is null ? "UNVERIFIED" : "VERIFIED_SUBJECT";
        var judgments = reviews.ToDictionary(x => x.Id, x =>
        {
            var producer = producers.GetValueOrDefault(x.CandidateId);
            return Judgment(producer.Principal, producer.Label, Bound(VerifiedPrincipal.AcademyReview, x.Id), x.ActorLabel);
        });
        var independence = reviews.Select(x => new
        {
            reviewId = x.Id, candidateId = x.CandidateId, x.Decision, judgment = judgments[x.Id],
            producerRole = producers.GetValueOrDefault(x.CandidateId).Role,
            producerEvidence = Evidence(producers.GetValueOrDefault(x.CandidateId).Principal),
            reviewerEvidence = Evidence(Bound(VerifiedPrincipal.AcademyReview, x.Id))
        }).ToList();
        var latestCandidate = candidates.LastOrDefault();
        var latest = latestCandidate is null ? null
            : reviews.Where(x => x.CandidateId == latestCandidate.Id).OrderBy(x => x.Version).LastOrDefault();
        var basis = Basis(brief);
        var geoEvidence = await GeographyEvidenceAsync(workspace, id, ct);
        var applicable = geoEvidence.ToDictionary(x => x.Sha256, x => Applies(x.Evidence, workspace, id, basis), StringComparer.Ordinal);
        var reviewGeo = await ReviewGeographyAsync(workspace, id, ct);
        bool HadEvidence(AcademyProductionReview r) => ReviewHadEvidence(basis, reviewGeo.GetValueOrDefault(r.Id) ?? Array.Empty<string>(), applicable);
        var evidenceStatus = EvidenceStatus(basis, geoEvidence.Where(x => applicable[x.Sha256]).Select(x => x.Evidence));
        // The latest verdict is judged with the evidence it was recorded with; later evidence asks for a fresh review instead.
        var quality = Quality(latest, latest is null ? null : judgments[latest.Id], latest is null || HadEvidence(latest));
        var plan = latestCandidate is null ? null : CorrectionPlan(latest, id, latestCandidate.ImageSha256, basis.Market, basis.Language);
        var candidateRows = candidates.Select(x => new { x.Id, x.BriefId, x.Version, x.ExpectedVersion, x.Label, x.Notes, x.ImageSha256, x.ActorLabel, x.CreatedAt });
        var factoryImports = candidates.Where(x => imports.TryGetValue(x.Id, out var i) && i.ArtworkSha256 == x.ImageSha256)
            .Select(x => imports[x.Id]).Select(i => new { i.CandidateId, i.JobId, i.ArtworkSha256, rightsAtImport = i.Rights, rightsVersionAtImport = i.RightsVersion,
                i.AcademyReferenceId, i.TaxonomyCodesSha256, i.BrandDnaBinding, producer = i.Producer }).ToList();
        var latestReviewGeography = latest is null ? null : HadEvidence(latest) ? "REVIEWED_WITH_EVIDENCE"
            : evidenceStatus == EvidenceRecorded ? "FRESH_REVIEW_REQUIRED" : "REVIEWED_WITHOUT_EVIDENCE";
        var geography = new { basis.Market, basis.Language, basis.CastingStatus, basis.ResearchRequired, basis.BrandDnaId, basis.BrandDnaVersion,
            evidenceStatus, evidenceValidation = NotIndependentlyValidated, latestReviewGeography,
            reviews = reviews.Select(r => new { reviewId = r.Id, r.GeographicAuthenticity, recordedWithEvidence = HadEvidence(r),
                boundEvidenceSha256 = reviewGeo.GetValueOrDefault(r.Id) ?? Array.Empty<string>() }),
            evidence = geoEvidence.Select(x => new { x.Evidence.Market, x.Evidence.Language, x.Evidence.Sources, recordedBy = "VERIFIED_SUBJECT",
                x.Evidence.RecordedAt, evidenceSha256 = x.Sha256, applies = applicable[x.Sha256], validation = NotIndependentlyValidated }) };
        return new { brief, candidates = candidateRows, reviews, independence, quality, geography, factoryImports,
            correctionPlan = plan, correctionPlanSha256 = plan is null ? null : PlanSha256(plan), campaignReady = false, delivery = "NOT_SENT" };
    }
    public async Task<(AcademyProductionBrief Row, bool Replay)> CreateAsync(WeddingPlannerWorkspaceResult workspace,
        CreateProductionBrief request, string actorType, string actorLabel, string? requestId, CancellationToken ct,
        AcademyProductionReview? reviewedRevision = null)
    {
        var key = Text(request.IdempotencyKey, 128); var family = Text(request.Family, 128).ToLowerInvariant();
        var headline = Text(request.Headline, 500); var cta = Text(request.Cta, 500);
        if (reviewedRevision is not null && (reviewedRevision.Decision != "REVISE" || string.IsNullOrWhiteSpace(reviewedRevision.Repair)))
            throw new InvalidOperationException("An exact saved revision review is required.");
        var fingerprint = reviewedRevision is null ? Hash(Serialize(new { request.BrandDnaId, family, headline, cta }))
            : Hash(Serialize(new { request.BrandDnaId, family, headline, cta, reviewId=reviewedRevision.Id, reviewedRevision.Preserve, reviewedRevision.Repair }));
        var requirements = "Goal: ";
        async Task<AcademyProductionBrief?> Replay() => await db.AcademyProductionBriefs.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == workspace.WorkspaceId && x.IdempotencyKey == key, ct);
        var prior = await Replay();
        if (prior is not null) { Same(prior.RequestSha256, fingerprint); return (prior, true); }
        var brand = await db.WeddingPlannerBrandDna.AsNoTracking().Where(x => x.WorkspaceId == workspace.WorkspaceId)
            .OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);
        if (brand is null || brand.Status != "CONFIRMED" || brand.Id != request.BrandDnaId)
            throw new WeddingPlannerConflictException("Select the latest confirmed Brand DNA before preparing a new brief.");
        var reference = References().FirstOrDefault(x => x.NicheKey.Equals(family, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("No eligible ACTIVE reference exists for this family. No substitute was selected.");
        var file = references.OpenReference(reference.ReferenceId) ?? throw new InvalidOperationException("Reference image is unavailable.");
        var referenceHash = Hash(await File.ReadAllBytesAsync(file.FullPath, ct));
        requirements = $"Goal: {brand.Goals}\nRestrictions: {brand.Restrictions}";
        if (reviewedRevision is not null)
            requirements += "\nPrior staff quality review — preserve: "+reviewedRevision.Preserve
                +"\nRequired corrections: "+reviewedRevision.Repair
                +"\nUse the newly approved headline and CTA. No invented QR code, URL, logo, contact details or unsupported claims. Omit QR codes unless a separately verified destination is provided.";
        var brief = CreativeAcademy.PrepareProductionBrief(family, brand.BrandName, brand.Colors, brand.Font, headline, cta,
            brand.Market, brand.Language, requirements, false, false, false, [reference], []);
        var row = new AcademyProductionBrief
        {
            Id = Guid.NewGuid(), WorkspaceId = workspace.WorkspaceId, BrandDnaId = brand.Id, Family = family, Headline = headline, Cta = cta,
            ReferenceId = reference.ReferenceId, ReferenceSha256 = referenceHash, ReferenceSnapshotJson = Serialize(reference),
            BrandSnapshotJson = Serialize(brand), ProductionBriefJson = Serialize(brief), RecipeSha256 = Hash(brief.GenerationRecipe),
            RequestSha256 = fingerprint, IdempotencyKey = key, ActorLabel = actorLabel, CreatedAt = DateTime.UtcNow
        };
        return await Commit(row, fingerprint, Replay, x => x.RequestSha256, workspace, "PRODUCTION_BRIEF_SAVED", actorType, actorLabel, requestId, ct);
    }
    public async Task<(AcademyProductionCandidate Row, bool Replay)> SubmitAsync(WeddingPlannerWorkspaceResult workspace,
        Guid briefId, SubmitProductionCandidate request, string actorType, string actorLabel, string? requestId, CancellationToken ct,
        byte[]? trustedGeneratedPng = null, VerifiedPrincipal? principal = null, Guid? attachedRunId = null, FactoryImport? factoryImport = null)
    {
        var briefRow = await BriefAsync(workspace.WorkspaceId, briefId, ct);
        var key = Text(request.IdempotencyKey, 128);
        // The "ai-run-" key namespace is reserved for the server-controlled attachment paths, which pass the exact run.
        if (attachedRunId is null ? key.StartsWith(AiRunKeyPrefix, StringComparison.OrdinalIgnoreCase) : key != AiRunKeyPrefix + attachedRunId.Value.ToString("D"))
            throw new InvalidOperationException("This idempotency key namespace is reserved for AI draft attachment.");
        if (factoryImport is null ? key.StartsWith(FactoryJobKeyPrefix, StringComparison.OrdinalIgnoreCase)
            : attachedRunId is not null || trustedGeneratedPng is null || principal is null || key != FactoryJobKeyPrefix + factoryImport.JobId.ToString("D"))
            throw new InvalidOperationException("This idempotency key namespace is reserved for verified Factory artwork import."); var label = Text(request.Label, 200); var notes = Text(request.Notes, 2000, false);
        if (request.ExpectedVersion < 0) throw new InvalidOperationException("A nonnegative version is required.");
        byte[] bytes;
        if (trustedGeneratedPng is not null)
        {
            // Internal caller must resolve the provider output from the exact stored run.
            // No request-body field can enable this separate, bounded path.
            if (!string.IsNullOrEmpty(request.ImageBase64)) throw new InvalidOperationException("Unexpected uploaded image.");
            bytes = trustedGeneratedPng;
            CandidatePng.ValidateGenerated(bytes);
        }
        else
        {
            if (request.ImageBase64 is null || request.ImageBase64.Length > 1_398_104)
                throw new InvalidOperationException("PNG image of at most 1 MiB is required.");
            try { bytes = Convert.FromBase64String(request.ImageBase64); }
            catch (FormatException) { throw new InvalidOperationException("Image data must be base64-encoded PNG."); }
            CandidatePng.Validate(bytes);
        }
        var imageHash = Hash(bytes);
        if (factoryImport is not null && imageHash != factoryImport.ArtworkSha256) throw new InvalidOperationException("Factory artwork digest mismatch.");
        var fingerprint = Hash(Serialize(new { request.ExpectedVersion, label, notes, imageHash }));
        async Task<AcademyProductionCandidate?> Replay() => await db.AcademyProductionCandidates.AsNoTracking().SingleOrDefaultAsync(x => x.BriefId == briefId && x.IdempotencyKey == key, ct);
        // A Factory import replays only onto a candidate that carries its exact, valid import binding (never a bare legacy key).
        async Task<AcademyProductionCandidate> Bound(AcademyProductionCandidate existing)
        {
            if (factoryImport is null) return existing;
            var details = await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x => x.WorkspaceId == workspace.WorkspaceId && x.Action == FactoryImportAction).Select(x => x.Detail).ToListAsync(ct);
            if (!details.Select(ParseFactoryImport).Any(b => b is not null && b.CandidateId == existing.Id && b.BriefId == briefId
                    && b.JobId == factoryImport.JobId && b.ArtworkSha256 == existing.ImageSha256))
                throw new WeddingPlannerConflictException("This key has no valid Factory import binding.");
            return existing;
        }
        var prior = await Replay();
        if (prior is not null) { Same(prior.RequestSha256, fingerprint); return (await Bound(prior), true); }
        var version = await db.AcademyProductionCandidates.Where(x => x.BriefId == briefId).Select(x => (int?)x.Version).MaxAsync(ct) ?? 0;
        if (request.ExpectedVersion != version)
        {
            var winner = await Replay(); if (winner is not null) { Same(winner.RequestSha256, fingerprint); return (await Bound(winner), true); }
            throw new WeddingPlannerConflictException("Candidate history changed. Reload before submitting a revision.");
        }
        var row = new AcademyProductionCandidate
        {
            Id = Guid.NewGuid(), BriefId = briefId, Version = version + 1, ExpectedVersion = version, Label = label, Notes = notes,
            ImageBytes = bytes, ImageSha256 = imageHash, RequestSha256 = fingerprint, IdempotencyKey = key, ActorLabel = actorLabel, CreatedAt = DateTime.UtcNow
        };
        var committed = await Commit(row, fingerprint, Replay, x => x.RequestSha256, workspace, "PRODUCTION_CANDIDATE_SAVED", actorType, actorLabel, requestId, ct,
            principal, factoryImport is null ? VerifiedPrincipal.AcademyCandidate : VerifiedPrincipal.AcademyImporter,
            attachedRunId is not null ? (AttachmentAction, Serialize(new AttachmentBinding(AttachmentSchema, row.Id, attachedRunId.Value, imageHash)))
            : factoryImport is not null ? (FactoryImportAction, Serialize(new FactoryImportBinding(FactoryImportSchema, row.Id, briefId,
                briefRow.BrandDnaId, factoryImport.JobId, imageHash, factoryImport.Rights,
                factoryImport.RightsVersion, factoryImport.AcademyReferenceId, factoryImport.TaxonomyCodesSha256, FactoryBrandBinding, "UNVERIFIED")))
            : null);
        return committed.Replay ? (await Bound(committed.Row), true) : committed;
    }
    public async Task<(AcademyProductionReview Row, bool Replay)> ReviewAsync(WeddingPlannerWorkspaceResult workspace,
        Guid briefId, Guid candidateId, RecordProductionReview request, string actorType, string actorLabel, string? requestId, CancellationToken ct,
        VerifiedPrincipal? principal = null)
    {
        var briefRow = await BriefAsync(workspace.WorkspaceId, briefId, ct);
        var candidate = await CandidateAsync(briefId, candidateId, ct);
        var key = Text(request.IdempotencyKey, 128);
        var decision = Text(request.Decision, 32).ToUpperInvariant();
        var gates = new[] { request.Customization, request.QualityParity, request.Originality, request.GeographicAuthenticity }
            .Select(x => Text(x, 32).ToUpperInvariant()).ToArray();
        var rationale = Text(request.Rationale, 2000); var preserve = Text(request.Preserve, 2000, false); var repair = Text(request.Repair, 2000, false);
        if (request.ExpectedVersion < 0 || !new[] { "PASS", "REVISE", "FAIL" }.Contains(decision) || gates.Any(x => x is not ("PASS" or "FAIL")))
            throw new InvalidOperationException("A valid review decision, nonnegative version, and four independent PASS/FAIL gates are required.");
        if (decision == "PASS" && (request.CriticalDefect || gates.Contains("FAIL")))
            throw new InvalidOperationException("PASS requires all four gates to pass with no critical defect.");
        if (decision == "REVISE" && repair.Length == 0) throw new InvalidOperationException("REVISE requires a repair instruction.");
        var fingerprint = Hash(Serialize(new { request.ExpectedVersion, decision, gates, request.CriticalDefect, rationale, preserve, repair }));
        async Task<AcademyProductionReview?> Replay() => await db.AcademyProductionReviews.AsNoTracking().SingleOrDefaultAsync(x => x.CandidateId == candidateId && x.IdempotencyKey == key, ct);
        var prior = await Replay();
        if (prior is not null) { Same(prior.RequestSha256, fingerprint); return (prior, true); }
        var latestCandidate = await db.AcademyProductionCandidates.Where(x => x.BriefId == briefId).MaxAsync(x => x.Version, ct);
        if (latestCandidate != candidate.Version) throw new WeddingPlannerConflictException("Review the latest candidate revision.");
        var version = await db.AcademyProductionReviews.Where(x => x.CandidateId == candidateId).Select(x => (int?)x.Version).MaxAsync(ct) ?? 0;
        if (request.ExpectedVersion != version)
        {
            var winner = await Replay(); if (winner is not null) { Same(winner.RequestSha256, fingerprint); return (winner, true); }
            throw new WeddingPlannerConflictException("Review history changed. Reload before recording a judgment.");
        }
        var row = new AcademyProductionReview
        {
            Id = Guid.NewGuid(), CandidateId = candidateId, Version = version + 1, ExpectedVersion = version, Decision = decision,
            Customization = gates[0], QualityParity = gates[1], Originality = gates[2], GeographicAuthenticity = gates[3], CriticalDefect = request.CriticalDefect,
            Rationale = rationale, Preserve = preserve, Repair = repair, RequestSha256 = fingerprint, IdempotencyKey = key, ActorLabel = actorLabel, CreatedAt = DateTime.UtcNow
        };
        // T03: bind this verdict to the applicable evidence that exists NOW, in the same transaction (at most 5 digests; one suffices).
        var basis = Basis(briefRow);
        var bound = (await GeographyEvidenceAsync(workspace.WorkspaceId, briefId, ct))
            .Where(x => Applies(x.Evidence, workspace.WorkspaceId, briefId, basis)).Select(x => x.Sha256).Take(5).ToArray();
        (string, string)? geography = bound.Length == 0 ? null
            : (ReviewGeographyAction, Serialize(new ReviewGeography(ReviewGeographySchema, row.Id, briefId, bound)));
        return await Commit(row, fingerprint, Replay, x => x.RequestSha256, workspace, "PRODUCTION_REVIEW_RECORDED", actorType, actorLabel, requestId, ct,
            principal, VerifiedPrincipal.AcademyReview, geography);
    }
    private static void Same(string old, string current)
    {
        if (old != current) throw new WeddingPlannerConflictException("This key belongs to different production input. Use a new key.");
    }
    private async Task<(T Row, bool Replay)> Commit<T>(T row, string fingerprint, Func<Task<T?>> replay, Func<T, string> signature,
        WeddingPlannerWorkspaceResult workspace, string action, string actorType, string actorLabel, string? requestId, CancellationToken ct,
        VerifiedPrincipal? principal = null, string? principalKind = null, (string Action, string Detail)? provenance = null) where T : class
    {
        var audit = new WeddingPlannerAuditEvent
        {
            Id = Guid.NewGuid(), AdvertiserId = workspace.AdvertiserId, WorkspaceId = workspace.WorkspaceId, Action = action,
            ActorType = actorType, ActorLabel = actorLabel, Outcome = "APPENDED", RequestId = requestId,
            Detail = $"{action}: {db.Entry(row).Property("Id").CurrentValue}", OccurredAt = DateTime.UtcNow
        };
        // Explicit provenance: bound to this exact row id, in the same transaction, only for a server-verified principal.
        var binding = principal is null || principalKind is null ? null : new WeddingPlannerAuditEvent
        {
            Id = Guid.NewGuid(), AdvertiserId = workspace.AdvertiserId, WorkspaceId = workspace.WorkspaceId, Action = VerifiedPrincipal.AuditAction,
            ActorType = actorType, ActorLabel = actorLabel, Outcome = "APPENDED", RequestId = requestId,
            Detail = principal.Detail(principalKind, (Guid)db.Entry(row).Property("Id").CurrentValue!), OccurredAt = audit.OccurredAt
        };
        // Server-controlled AI attachment provenance: exact candidate, run and image digest, same transaction.
        var attachment = provenance is not { } p ? null : new WeddingPlannerAuditEvent
        {
            Id = Guid.NewGuid(), AdvertiserId = workspace.AdvertiserId, WorkspaceId = workspace.WorkspaceId, Action = p.Action,
            ActorType = actorType, ActorLabel = actorLabel, Outcome = "APPENDED", RequestId = requestId, Detail = p.Detail, OccurredAt = audit.OccurredAt
        };
        db.Add(row); db.Add(audit); if (binding is not null) db.Add(binding); if (attachment is not null) db.Add(attachment);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(row).State = EntityState.Detached; db.Entry(audit).State = EntityState.Detached;
            if (binding is not null) db.Entry(binding).State = EntityState.Detached;
            if (attachment is not null) db.Entry(attachment).State = EntityState.Detached;
            var winner = await replay();
            if (winner is not null) { Same(signature(winner), fingerprint); return (winner, true); }
            throw new WeddingPlannerConflictException("Production history changed. Reload and retry.");
        }
        return (row, false);
    }
}
