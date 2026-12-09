using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-015 T11: the one validated per-order closure-evidence chain, shared by the country closure
// report and the customer lifecycle so the two can never diverge. Read-only: package evidence,
// optional revision, customer receipt, final approval, operator closure snapshot, the recorded
// one-render authorization and the signed Stripe receipt. No provider call is made here.
public static class StarterClosureEvidence
{
    // The validated operator closure snapshot for one accepted order, or null when any link of the
    // chain is missing or does not verify. The caller supplies the candidate closure row.
    public static async Task<StarterOrderCompletion.Snapshot?> Snapshot(BlissDbContext db,StarterServiceOffer.Terms terms,
        StarterServiceOffer.Accepted accepted,Guid reconciliationId,WeddingPlannerAuditEvent? closureRow,CancellationToken ct)
    {
        if(closureRow is null)return null;
        var original=await StarterPackageEvidence.Recorded(db,terms,accepted,reconciliationId,ct);
        if(original is null)return null;
        var revision=await StarterPackageEvidence.RecordedRevision(db,accepted,original,ct);
        var revised=revision is null?null:await StarterPackageEvidence.RecordedRevised(db,terms,accepted,reconciliationId,original,ct);
        if(revision is not null&&revised is null)return null;
        var current=revised??original;
        var receipt=await StarterPackageEvidence.RecordedReceipt(db,accepted,current,ct);
        var approval=receipt is null?null:await StarterOrderCompletion.RecordedApproval(db,accepted,current,receipt,ct);
        return approval is null?null:StarterOrderCompletion.ReadSnapshot(accepted,reconciliationId,approval,closureRow);
    }

    // The order's recorded one-render authorization, if any. Valid=false when a stored
    // authorization in this workspace cannot be verified, so cost stays unknown.
    public static async Task<(StarterVideoRenderAuthorization.Authorization? Render,bool Valid)> RecordedRenderAuthorization(
        BlissDbContext db,StarterServiceOffer.Accepted accepted,Guid offerId,Guid reconciliationId,CancellationToken ct)
    {
        var rows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Action==StarterVideoRenderAuthorization.Action
            &&x.AdvertiserId==accepted.AdvertiserId&&x.WorkspaceId==accepted.WorkspaceId).Take(21).ToArrayAsync(ct);
        if(rows.Length>20)return (null,false);
        StarterVideoRenderAuthorization.Authorization? found=null;
        foreach(var row in rows){
            var a=StarterVideoRenderAuthorization.ParseStored(row.Detail);
            if(a is null||!StarterVideoRenderAuthorization.Matches(row,accepted.AdvertiserId,accepted.WorkspaceId,a))return (null,false);
            if(a.OfferId!=offerId)continue;
            if(found is not null||a.ReconciliationId!=reconciliationId)return (null,false);
            found=a;
        }
        return (found,true);
    }

    public static async Task<StarterStripeReceipt?> SignedReceiptFor(BlissDbContext db,StarterServiceOffer.Accepted accepted,Guid campaignId,
        Guid? reconciliationId,CancellationToken ct)
    {
        if(reconciliationId is not Guid rid)return null;
        var reconciliation=await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,campaignId,rid,ct);
        return reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId)?null
            :await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
    }

    // Factory cost evidence for an order's render authorization: a failed verification is a mismatch,
    // no authorization is a known zero provider cost, otherwise the existing Factory cost receipt read.
    public static async Task<StarterProfitability.FactoryCost> FactoryCost(StarterVideoRenderAuthorization.Authorization? render,bool renderValid,
        CancellationToken ct)=>
        !renderValid?new StarterProfitability.FactoryCost(StarterProfitability.CostMismatch,null,null,null,null)
            :render is null?StarterProfitability.NotRendered:await StarterFactoryVideoTransfer.Default.ReadCost(render,ct);
}
