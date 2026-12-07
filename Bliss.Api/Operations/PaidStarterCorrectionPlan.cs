using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bliss.Domain.CreativeAcademy;
using Bliss.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-019 Task 5 (directive 018 lane 5): evidence-backed correction lifecycle for a rejected paid Starter output,
// implementing the provider-free parts of docs/commercial/STARTER-PAID-ARTWORK-REGENERATION-DESIGN.md.
// The plan is derived only from the immutable recorded QA (ACA-6 codes and failed gates) and maps each reason to a
// fixed, code-owned correction line; staff free text never enters it. It is a deterministic, hashed record of what a
// retry would change and authorizes nothing by itself. The one retry per output (PaidStarterReservation.ReserveRetry,
// separate key, existing reservation, caps and consent, explicit per-retry budget approval) binds this exact plan;
// generation still requires the existing separately pinned dispatch run.
public static class PaidStarterCorrectionPlan
{
    public const string Schema = "alpha.starter-artwork-correction-plan/v1";
    public const string RetrySuffix = ":retry-1";
    public const string Held = "HELD_BUDGET_APPROVAL_REQUIRED";
    public const string NoReasons = "NOT_ELIGIBLE_NO_RECORDED_REASONS";

    // One fixed line per ACA-6 code. Changing any line changes every future plan digest, so it is a reviewed code change.
    public static readonly IReadOnlyDictionary<string, string> CodeLines = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["FLAT_LIGHTING"] = "Use directional key light with visible contrast and modelled shadows.",
        ["MUDDY_COLORS"] = "Keep colors clean and separated; use the approved brand palette without desaturated mixing.",
        ["WEAK_CONTRAST"] = "Increase tonal contrast between subject, background and any text area.",
        ["GENERIC_AI_LOOK"] = "Avoid stock-AI styling: use specific, believable props, textures and imperfections.",
        ["UNREALISTIC_SKIN"] = "Render natural skin texture and tone; no plastic smoothing.",
        ["ANATOMY_FAILURE"] = "Keep human anatomy correct: hands, fingers, limbs and faces in natural proportion.",
        ["PRODUCT_REALISM_FAILURE"] = "Show the product with accurate shape, scale and real-world proportions; no invented labels.",
        ["MATERIAL_REALISM_FAILURE"] = "Render materials physically: correct reflections, roughness and edges.",
        ["POOR_HIERARCHY"] = "Establish one clear focal subject and a clean secondary area.",
        ["UNREADABLE_TYPOGRAPHY"] = "Do not render any lettering in the image; leave clean space for typeset copy.",
        ["OVERLOADED_COMPOSITION"] = "Reduce elements to the essential subject and setting; leave negative space.",
        ["WEAK_SCREEN_IMPACT"] = "Make the subject read instantly at small size: bold silhouette and strong focal contrast.",
        ["BRAND_DNA_VIOLATION"] = "Re-apply the confirmed Brand DNA exactly: palette, restrictions and tone.",
        ["REFERENCE_TOO_SIMILAR"] = "Create an original composition clearly distinct from any reference.",
        ["INVENTORY_GEOMETRY_FAILURE"] = "Keep the subject inside the central safe area of the square frame.",
        ["QR_FAILURE"] = "Do not render any QR code or scannable pattern in the image."
    };

    // Gate failures (the four Academy gates) map to fixed lines too; geography repeats the brief's constraints.
    public static readonly IReadOnlyDictionary<string, string> GateLines = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["CUSTOMIZATION"] = "Bind every element to the approved brief and Brand DNA; nothing generic to other businesses.",
        ["QUALITY_PARITY"] = "Match the premium quality bar of the approved Academy references for this niche.",
        ["ORIGINALITY"] = "Create an original composition clearly distinct from any reference.",
        ["GEOGRAPHIC_AUTHENTICITY"] = "Re-apply the approved brief's market, language and culture constraints exactly; no foreign landmarks, scripts or currency."
    };

    public static readonly IReadOnlySet<string> AllowedLines = CodeLines.Values.Concat(GateLines.Values).ToHashSet(StringComparer.Ordinal);
    public const int MaxLines = 20;

    public sealed record Plan(string Schema, Guid RunId, string OutputId, string SourceArtworkSha256, Guid ReviewId, string Decision,
        string[] RejectionCodes, string[] FailedGates, string[] CorrectionLines, bool CriticalDefect, string RetryKeySuffix,
        string Status, bool PaidGenerationAuthorized, int ProviderCalls);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Null for PASS or for an unreadable review. A REVISE/FAIL recorded before ACA-6 reasons existed gets a plan with
    // NOT_ELIGIBLE_NO_RECORDED_REASONS (the design requires 1-6 recorded reasons; none is invented).
    public static Plan? For(PaidStarterArtworkReview.Evidence? evidence, Guid reviewId)
    {
        if (evidence is null || !PaidStarterArtworkReview.Valid(evidence.Review) || evidence.Review.Decision == "PASS") return null;
        var r = evidence.Review;
        // Taxonomy order, not recording order: the same reasons always produce the same plan.
        var codes = ReferenceLibrary.DoNotProduce.Where(c => r.RejectionCodes?.Contains(c, StringComparer.Ordinal) == true).ToArray();
        var gates = new[] { ("CUSTOMIZATION", r.Customization), ("QUALITY_PARITY", r.QualityParity), ("ORIGINALITY", r.Originality),
            ("GEOGRAPHIC_AUTHENTICITY", r.GeographicAuthenticity) }.Where(g => g.Item2 == "FAIL").Select(g => g.Item1).ToArray();
        var lines = codes.Select(c => CodeLines[c]).Concat(gates.Select(g => GateLines[g])).Distinct(StringComparer.Ordinal).ToArray();
        return new(Schema, evidence.RunId, evidence.OutputId, evidence.ArtworkSha256, reviewId, r.Decision, codes, gates, lines,
            r.CriticalDefect, RetrySuffix, codes.Length == 0 ? NoReasons : Held, false, 0);
    }

    public static string Canonical(Plan plan) => JsonSerializer.Serialize(plan, Json);
    public static string Sha256(Plan plan) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(plan)))).ToLowerInvariant();

    // Separation of duties as recorded evidence: was the QA recorded by a different authenticated principal than the
    // one who reserved the paid generation (both are the staff "sub" on their write paths)? Missing identity on either
    // side is UNKNOWN, never independent. Reported, not enforced (enforcement is an owner staffing decision).
    public const string Independent = "INDEPENDENT_OF_REQUESTER", SamePrincipal = "SAME_PRINCIPAL_AS_REQUESTER", UnknownIdentity = "UNKNOWN_IDENTITY";
    public static string Independence(WeddingPlannerAuditEvent qa, ControlledAiRun run) =>
        string.IsNullOrWhiteSpace(qa.ActorLabel) || string.IsNullOrWhiteSpace(run.ActorLabel) ? UnknownIdentity
        : string.Equals(qa.ActorLabel, run.ActorLabel, StringComparison.Ordinal) ? SamePrincipal : Independent;

    // ACA-6 learning tally over recorded paid-output QA: counts only (no subjects, rationale, images or customers).
    // A row counts only when it is bound to its canonical paid run by metadata: review id, operator actor, workspace and
    // advertiser, parsed paid-run binding, output id, artwork digest and generated status. The image bytes are not
    // re-read here (structural and metadata binding, not byte validation); anything unbound is UNREADABLE.
    public sealed record Tally(int Reviews, int Pass, int Revise, int Fail, int Unreadable, int Independent, int SamePrincipal,
        int UnknownIdentity, IReadOnlyDictionary<string, int> ByCode, IReadOnlyDictionary<string, int> ByFailedGate, int WithoutRecordedReasons);

    public static PaidStarterArtworkReview.Evidence? Bound(WeddingPlannerAuditEvent qa, ControlledAiRun? run, Guid? workspaceAdvertiser)
    {
        PaidStarterArtworkReview.Evidence? e;
        try { e = qa.Detail is { Length: > 0 and <= PaidStarterArtworkReview.MaxDetailLength } d ? JsonSerializer.Deserialize<PaidStarterArtworkReview.Evidence>(d) : null; }
        catch (JsonException) { return null; }
        var b = run is null ? null : PaidStarterExecution.Parse(run);
        return e is not null && run is not null && b is not null && qa.Action == PaidStarterArtworkReview.Action && qa.ActorType == "OPERATOR"
            && !string.IsNullOrWhiteSpace(qa.ActorLabel) && qa.Id == PaidStarterArtworkReview.Id(run.Id) && e.RunId == run.Id
            && qa.WorkspaceId == run.WorkspaceId && workspaceAdvertiser is Guid adv && qa.AdvertiserId == adv
            && b.OutputId == e.OutputId && CreatorCompensationProposal.ValidDocumentHash(e.ArtworkSha256)
            && run.OutputSha256 == e.ArtworkSha256 && run.Status == "SUCCEEDED_PENDING_REVIEW"
            && PaidStarterArtworkReview.Valid(e.Review) && qa.Outcome == e.Review.Decision ? e : null;
    }

    // Shared recorded staff QA tally (staff quality-rejections view and T12 operations inspection).
    // Metadata only, never image bytes. null = bound exceeded (nothing counted).
    public static async Task<Tally?> ReadTallyAsync(Bliss.Infrastructure.Persistence.BlissDbContext db,int max,CancellationToken ct)
    {
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
        var rows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Action==PaidStarterArtworkReview.Action)
            .OrderBy(x=>x.Id).Take(max+1).ToListAsync(ct);
        if(rows.Count>max){await tx.RollbackAsync(ct);return null;}
        var runIds=rows.Select(r=>{try{return System.Text.Json.JsonSerializer.Deserialize<PaidStarterArtworkReview.Evidence>(r.Detail??"")?.RunId;}
            catch(System.Text.Json.JsonException){return null;}}).OfType<Guid>().Distinct().ToArray();
        // Metadata only: never the stored image bytes.
        var runs=await db.ControlledAiRuns.AsNoTracking().Where(x=>runIds.Contains(x.Id)).Select(x=>new ControlledAiRun{Id=x.Id,WorkspaceId=x.WorkspaceId,
            BriefId=x.BriefId,Kind=x.Kind,Provider=x.Provider,Model=x.Model,IdempotencyKey=x.IdempotencyKey,InputSnapshotJson=x.InputSnapshotJson,
            InputSha256=x.InputSha256,RequestSha256=x.RequestSha256,ReservedUsd=x.ReservedUsd,ActorLabel=x.ActorLabel,Status=x.Status,
            OutputSha256=x.OutputSha256}).ToDictionaryAsync(x=>x.Id,ct);
        var workspaceIds=rows.Select(r=>r.WorkspaceId).OfType<Guid>().Distinct().ToArray();
        var advertisers=await db.WeddingPlannerWorkspaces.AsNoTracking().Where(w=>workspaceIds.Contains(w.Id))
            .ToDictionaryAsync(w=>w.Id,w=>w.AdvertiserId,ct);
        await tx.CommitAsync(ct);
        return Count(rows.Select(r=>{
            Guid? id=null;try{id=System.Text.Json.JsonSerializer.Deserialize<PaidStarterArtworkReview.Evidence>(r.Detail??"")?.RunId;}catch(System.Text.Json.JsonException){}
            return (r,id is Guid g&&runs.TryGetValue(g,out var run)?run:null,
            r.WorkspaceId is Guid w&&advertisers.TryGetValue(w,out var adv)?adv:(Guid?)null);}));
    }

    public static Tally Count(IEnumerable<(WeddingPlannerAuditEvent Qa, ControlledAiRun? Run, Guid? WorkspaceAdvertiser)> rows)
    {
        int reviews = 0, pass = 0, revise = 0, fail = 0, unreadable = 0, independent = 0, same = 0, unknown = 0, noReasons = 0;
        var byCode = ReferenceLibrary.DoNotProduce.ToDictionary(c => c, _ => 0, StringComparer.Ordinal);
        var byGate = GateLines.Keys.ToDictionary(g => g, _ => 0, StringComparer.Ordinal);
        foreach (var (qa, run, advertiser) in rows)
        {
            reviews++;
            if (Bound(qa, run, advertiser) is not { } e) { unreadable++; continue; }
            switch (Independence(qa, run!)) { case Independent: independent++; break; case SamePrincipal: same++; break; default: unknown++; break; }
            switch (e.Review.Decision) { case "PASS": pass++; continue; case "REVISE": revise++; break; default: fail++; break; }
            if (e.Review.RejectionCodes is not { Length: > 0 } codes) noReasons++;
            else foreach (var c in codes) byCode[c]++;
            foreach (var (gate, value) in new[] { ("CUSTOMIZATION", e.Review.Customization), ("QUALITY_PARITY", e.Review.QualityParity),
                ("ORIGINALITY", e.Review.Originality), ("GEOGRAPHIC_AUTHENTICITY", e.Review.GeographicAuthenticity) })
                if (value == "FAIL") byGate[gate]++;
        }
        return new(reviews, pass, revise, fail, unreadable, independent, same, unknown, byCode, byGate, noReasons);
    }
}
