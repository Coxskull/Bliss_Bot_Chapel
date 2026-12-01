using System.Text.Json;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Commercial completion evidence, not a general ledger posting or live Stripe check.
public static class StarterOrderCompletion
{
    public const string ApprovalAction="STARTER_PACKAGE_FINAL_APPROVAL";
    public const string ClosureAction="STARTER_ORDER_COST_CLOSURE_REPORTED";
    public static bool ValidCountry(string? code)=>code is "ES" or "PT" or "RO" or "LT" or "CO" or "DO" or "PH" or "MY";
    public static Guid ApprovalId(Guid offerId)=>StarterArtworkDelivery.StableId(ApprovalAction,offerId.ToString("N"));
    public static Guid ClosureId(Guid offerId)=>StarterArtworkDelivery.StableId(ClosureAction,offerId.ToString("N"));
    public sealed record Approval(Guid ApprovalId,Guid EvidenceId,string ManifestSha256,Guid ReceiptId);
    public sealed record Costs([property: System.Text.Json.Serialization.JsonRequired] long AcquisitionCents,[property: System.Text.Json.Serialization.JsonRequired] long LaborCents,[property: System.Text.Json.Serialization.JsonRequired] long CreativeCents,[property: System.Text.Json.Serialization.JsonRequired] long ThirdPartyCents,[property: System.Text.Json.Serialization.JsonRequired] long OtherCents,[property: System.Text.Json.Serialization.JsonRequired] long ProcessorFeeCents,[property: System.Text.Json.Serialization.JsonRequired] long RefundCents);
    public sealed record Snapshot(Guid OfferId,Guid ReconciliationId,Guid ApprovalId,Guid EvidenceId,string ManifestSha256,Costs Costs,long GrossCents,long ContributionCents,string EvidenceReference,[property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? CountryCode=null);
    public sealed record Closure(Guid ClosureId,long GrossCents,long ContributionCents,string Currency,string Status,string? CountryCode=null);
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public static string ApprovalDetail(StarterPackageEvidence.Readback handoff,StarterPackageEvidence.Receipt receipt)
        =>$"{handoff.EvidenceId:N}:{handoff.ManifestSha256}:{receipt.ReceiptId:N}";
    public static Approval? ReadApproval(StarterServiceOffer.Accepted accepted,StarterPackageEvidence.Readback handoff,StarterPackageEvidence.Receipt receipt,WeddingPlannerAuditEvent? row)
        => row is not null&&row.Id==ApprovalId(accepted.VersionId)&&row.AdvertiserId==accepted.AdvertiserId
        &&row.WorkspaceId==accepted.WorkspaceId&&row.Action==ApprovalAction&&row.ActorType=="ADVERTISER"&&row.Outcome=="APPROVED"
        &&!string.IsNullOrWhiteSpace(row.ActorLabel)&&row.Detail==ApprovalDetail(handoff,receipt)
        &&receipt.EvidenceId==handoff.EvidenceId&&receipt.ManifestSha256==handoff.ManifestSha256
        ?new(row.Id,handoff.EvidenceId,handoff.ManifestSha256,receipt.ReceiptId):null;
    public static async Task<Approval?> RecordedApproval(BlissDbContext db,StarterServiceOffer.Accepted accepted,StarterPackageEvidence.Readback handoff,StarterPackageEvidence.Receipt receipt,CancellationToken ct)
    {
        var id=ApprovalId(accepted.VersionId);
        return ReadApproval(accepted,handoff,receipt,await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct));
    }
    public static string? Canonical(StarterServiceOffer.Accepted accepted,Guid reconciliationId,Approval approval,Costs? costs,string? evidenceReference,string? countryCode=null)
    {
        var reference=evidenceReference?.Trim();
        if(reconciliationId==Guid.Empty||approval.ApprovalId!=ApprovalId(accepted.VersionId)||costs is null
            ||reference is not {Length:>0 and <=120}||reference.Any(char.IsControl)||countryCode is not null&&!ValidCountry(countryCode))return null;
        long[] amounts=[costs.AcquisitionCents,costs.LaborCents,costs.CreativeCents,costs.ThirdPartyCents,costs.OtherCents,costs.ProcessorFeeCents,costs.RefundCents];
        if(amounts.Any(x=>x<0||x>100000000)||costs.RefundCents>14900)return null;
        return JsonSerializer.Serialize(new Snapshot(accepted.VersionId,reconciliationId,approval.ApprovalId,approval.EvidenceId,approval.ManifestSha256,costs,14900,14900-amounts.Sum(),reference,countryCode),Json);
    }
    public static Snapshot? ReadSnapshot(StarterServiceOffer.Accepted accepted,Guid reconciliationId,Approval approval,WeddingPlannerAuditEvent? row)
    {
        if(row is null||row.Id!=ClosureId(accepted.VersionId)||row.AdvertiserId!=accepted.AdvertiserId||row.WorkspaceId!=accepted.WorkspaceId
            ||row.Action!=ClosureAction||row.ActorType!="OPERATOR"||row.Outcome!="REPORTED"||string.IsNullOrWhiteSpace(row.ActorLabel)
            ||row.Detail is not {Length:>0 and <=2000})return null;
        try{
            var value=JsonSerializer.Deserialize<Snapshot>(row.Detail,Json);
            return value is not null&&Canonical(accepted,reconciliationId,approval,value.Costs,value.EvidenceReference,value.CountryCode)==row.Detail
                ?value:null;
        }catch(JsonException){return null;}
    }
    // Parse only a candidate offer identifier; never treat this as validated financial evidence.
    public static Guid? CandidateOfferId(WeddingPlannerAuditEvent row)
    {
        if(row.Detail is not {Length:>0 and <=2000})return null;
        try{return JsonSerializer.Deserialize<Snapshot>(row.Detail,Json)?.OfferId;}
        catch(JsonException){return null;}
    }
    public sealed record CountryTotal(string CountryCode,int ClosedOrderSnapshots,long GrossCents,long AcquisitionCents,long FulfillmentCents,long FeeCents,long RefundCents,long ContributionCents);
    public static CountryTotal[] Aggregate(IEnumerable<Snapshot> snapshots)
    {
        var rows=snapshots.ToArray();
        return new[]{"ES","PT","RO","LT","CO","DO","PH","MY","UNATTRIBUTED"}.Select(code=>{
            var selected=rows.Where(x=>(x.CountryCode??"UNATTRIBUTED")==code).ToArray();
            return new CountryTotal(code,selected.Length,selected.Sum(x=>x.GrossCents),selected.Sum(x=>x.Costs.AcquisitionCents),
                selected.Sum(x=>x.Costs.LaborCents+x.Costs.CreativeCents+x.Costs.ThirdPartyCents+x.Costs.OtherCents),
                selected.Sum(x=>x.Costs.ProcessorFeeCents),selected.Sum(x=>x.Costs.RefundCents),selected.Sum(x=>x.ContributionCents));
        }).ToArray();
    }
    public static Closure? ReadClosure(StarterServiceOffer.Accepted accepted,Guid reconciliationId,Approval approval,WeddingPlannerAuditEvent? row)
    {
        var value=ReadSnapshot(accepted,reconciliationId,approval,row);
        return value is null?null:new(row!.Id,value.GrossCents,value.ContributionCents,"USD","CLOSURE_REPORTED_NOT_LEDGER_POSTED",value.CountryCode);
    }
}
