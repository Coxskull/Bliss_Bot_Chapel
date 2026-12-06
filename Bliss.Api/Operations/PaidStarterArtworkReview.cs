using System.Security.Cryptography;
using System.Text.Json;
using Bliss.Domain.Entities;
using Bliss.Domain.CreativeAcademy;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Separate purchased-output reviews, not successive revisions of the same
// Academy candidate. Reuse the four existing Academy quality gates and audit store.
public static class PaidStarterArtworkReview
{
    public const string Action="STARTER_PAID_ARTWORK_QA";
    // RejectionCodes (ACA-6): why a purchased output did not pass, from the Academy's fixed taxonomy, so a rejected
    // output teaches QA instead of becoming a reference. Omitted from stored JSON when absent, so every review
    // recorded before this field existed still round-trips byte-for-byte.
    public sealed record Judgment(string Decision,string Customization,string QualityParity,string Originality,
        string GeographicAuthenticity,bool CriticalDefect,string Rationale,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string[]? RejectionCodes=null);
    public const int MaxDetailLength=2000;
    public const int MaxRejectionCodes=6;
    // A newly recorded REVISE or FAIL must name at least one reason; PASS never carries one.
    public static bool ValidForRecording(Judgment? review)=>Valid(review)
        &&(review!.Decision=="PASS"?review.RejectionCodes is null:review.RejectionCodes is {Length:>0});
    public sealed record Evidence(Guid RunId,string OutputId,string ArtworkSha256,Judgment Review);
    public static Guid Id(Guid runId)=>StarterArtworkDelivery.StableId(Action,runId.ToString("N"));
    public static bool Valid(Judgment? review) =>
        review is not null&&review.Decision is ("PASS" or "REVISE" or "FAIL")
        &&new[]{review.Customization,review.QualityParity,review.Originality,review.GeographicAuthenticity}.All(x=>x is "PASS" or "FAIL")
        &&review.Rationale is {Length:>0 and <=400}&&!string.IsNullOrWhiteSpace(review.Rationale)&&!review.Rationale.Any(char.IsControl)
        &&(review.Decision!="PASS"||!review.CriticalDefect&&new[]{review.Customization,review.QualityParity,review.Originality,review.GeographicAuthenticity}.All(x=>x=="PASS"))
        &&(review.RejectionCodes is null||review.Decision!="PASS"&&review.RejectionCodes.Length is >0 and <=MaxRejectionCodes
            &&review.RejectionCodes.All(c=>c is not null&&ReferenceLibrary.DoNotProduce.Contains(c,StringComparer.Ordinal))
            &&review.RejectionCodes.Distinct(StringComparer.Ordinal).Count()==review.RejectionCodes.Length);
    public static bool ValidArtwork(ControlledAiRun run)
    {
        if(run.Status!="SUCCEEDED_PENDING_REVIEW"||PaidStarterExecution.Parse(run) is null
            ||run.OutputImage is not {Length:>=45} bytes||run.OutputSha256!=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
            ||System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16,4))!=1024
            ||System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20,4))!=1024)return false;
        try{CandidatePng.ValidateGenerated(bytes);return true;}catch(InvalidOperationException){return false;}
    }
    public static string? Detail(ControlledAiRun run,Judgment? review)
    {
        var b=PaidStarterExecution.Parse(run);
        return b is not null&&Valid(review)&&ValidArtwork(run)
            ?JsonSerializer.Serialize(new Evidence(run.Id,b.OutputId,run.OutputSha256,review!)):null;
    }
    public static Evidence? Read(WeddingPlannerAuditEvent? row,StarterServiceOffer.Accepted accepted,ControlledAiRun run)
    {
        if(row is null||row.Id!=Id(run.Id)||row.AdvertiserId!=accepted.AdvertiserId||row.WorkspaceId!=accepted.WorkspaceId
            ||row.Action!=Action||row.ActorType!="OPERATOR"||string.IsNullOrWhiteSpace(row.ActorLabel)||row.Detail is not {Length:>0 and <=2000})return null;
        try{
            var e=JsonSerializer.Deserialize<Evidence>(row.Detail);
            return e is not null&&row.Outcome==e.Review.Decision&&Detail(run,e.Review)==row.Detail?e:null;
        }catch(JsonException){return null;}
    }
    public static async Task<ControlledAiRun?> Find(BlissDbContext db,StarterServiceOffer.Accepted accepted,
        Guid campaignId,Guid reconciliationId,string output,CancellationToken ct)
    {
        var key=PaidStarterReservation.Key(accepted.VersionId,reconciliationId,output);
        var run=await db.ControlledAiRuns.AsNoTracking().SingleOrDefaultAsync(x=>x.WorkspaceId==accepted.WorkspaceId&&x.IdempotencyKey==key,ct);
        var b=run is null?null:PaidStarterExecution.Parse(run);
        return b is not null&&b.OfferId==accepted.VersionId&&b.CampaignId==campaignId&&b.ReconciliationId==reconciliationId&&b.OutputId==output?run:null;
    }
    // Task 5: the one correction retry of an output, bound to the exact original run of the same order and output.
    public static async Task<ControlledAiRun?> FindRetry(BlissDbContext db,StarterServiceOffer.Accepted accepted,
        Guid campaignId,Guid reconciliationId,string output,CancellationToken ct)
    {
        var original=await Find(db,accepted,campaignId,reconciliationId,output,ct);
        if(original is null)return null;
        var key=PaidStarterReservation.RetryKey(accepted.VersionId,reconciliationId,output);
        var run=await db.ControlledAiRuns.AsNoTracking().SingleOrDefaultAsync(x=>x.WorkspaceId==accepted.WorkspaceId&&x.IdempotencyKey==key,ct);
        var b=run is null?null:PaidStarterExecution.Parse(run);
        return b is not null&&b.RevisionRound==1&&b.RetryOfRunId==original.Id&&b.OfferId==accepted.VersionId&&b.CampaignId==campaignId
            &&b.ReconciliationId==reconciliationId&&b.OutputId==output?run:null;
    }

    // The exact run (original or its one retry) of this order and output with the given id; null otherwise.
    // Every selection site then requires its own PASS review, so the approved run is whichever one PASSed
    // (an original with a retry was rejected, and reviews are immutable, so at most one can PASS).
    public static async Task<ControlledAiRun?> FindRun(BlissDbContext db,StarterServiceOffer.Accepted accepted,
        Guid campaignId,Guid reconciliationId,string output,Guid runId,CancellationToken ct)
    {
        var original=await Find(db,accepted,campaignId,reconciliationId,output,ct);
        if(original?.Id==runId)return original;
        var retry=original is null?null:await FindRetry(db,accepted,campaignId,reconciliationId,output,ct);
        return retry?.Id==runId?retry:null;
    }

    // The approved run for an output: a PASSed retry, else a PASSed original, else null.
    public static async Task<ControlledAiRun?> Approved(BlissDbContext db,StarterServiceOffer.Accepted accepted,
        Guid campaignId,Guid reconciliationId,string output,CancellationToken ct)
    {
        var retry=await FindRetry(db,accepted,campaignId,reconciliationId,output,ct);
        if(retry is not null&&await Passed(db,accepted,retry,ct))return retry;
        var original=await Find(db,accepted,campaignId,reconciliationId,output,ct);
        return original is not null&&await Passed(db,accepted,original,ct)?original:null;
    }

    // The plan a retry was reserved with must still be exactly what the original's immutable QA yields.
    public static async Task<PaidStarterCorrectionPlan.Plan?> CurrentPlan(BlissDbContext db,StarterServiceOffer.Accepted accepted,
        ControlledAiRun original,CancellationToken ct)
    {
        var id=Id(original.Id);
        var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        var plan=PaidStarterCorrectionPlan.For(Read(row,accepted,original),id);
        return plan?.Status==PaidStarterCorrectionPlan.Held?plan:null;
    }
    public static async Task<bool> RetryStillBound(BlissDbContext db,StarterServiceOffer.Accepted accepted,ControlledAiRun retry,
        PaidStarterExecution.OrderBinding b,CancellationToken ct)
    {
        if(b.RevisionRound!=1||b.RetryOfRunId is not Guid originalId)return false;
        var original=await Find(db,accepted,b.CampaignId,b.ReconciliationId,b.OutputId,ct);
        if(original is null||original.Id!=originalId||PaidStarterExecution.Parse(original)?.RevisionRound!=0)return false;
        var plan=await CurrentPlan(db,accepted,original,ct);
        return plan is not null&&PaidStarterCorrectionPlan.Sha256(plan)==b.CorrectionPlanSha256
            &&b.CorrectionLines is not null&&plan.CorrectionLines.SequenceEqual(b.CorrectionLines,StringComparer.Ordinal);
    }

    public static async Task<bool> Passed(BlissDbContext db,StarterServiceOffer.Accepted accepted,ControlledAiRun run,CancellationToken ct)
    {
        var id=Id(run.Id);var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        return Read(row,accepted,run)?.Review.Decision=="PASS";
    }
}
