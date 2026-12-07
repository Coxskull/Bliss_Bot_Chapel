using Bliss.Api.Controllers;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Shared read-only evidence for the customer lifecycle view (T11) and the operations
// inspection feed (T12): one RepeatableRead snapshot of validated Starter offers, their
// accepted binding, recorded provenance, payment progress and signed receipt. No live calls.
public static class StarterLifecycleEvidence
{
    // ProvenanceAttestations: per accepted unpaid offer, the digest of its immutable attestation event
    // (row id + detail). Identifiers stay in Bliss; only opaque digests are published (T12).
    public sealed record Attestation(Guid OfferId,string EvidenceSha256);
    public sealed record Gathered(List<StarterCustomerLifecycle.OrderFact> Facts,Dictionary<int,StarterStripeReceipt> Receipts,
        int PaymentReviewRequired,IReadOnlyList<Attestation>? ProvenanceAttestations=null);

    // null = unavailable (bound exceeded or database error); never presented as an empty ledger.
    public static async Task<Gathered?> GatherAsync(BlissDbContext db,IHostEnvironment host,CancellationToken ct)
    {
        var facts=new List<StarterCustomerLifecycle.OrderFact>();
        var receipts=new Dictionary<int,StarterStripeReceipt>();
        var paymentReview=0;
        var attestations=new List<Attestation>();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
            var rows=await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x=>x.Action==StarterServiceOffer.OfferAction&&x.Outcome=="OFFERED"&&x.ActorType=="OPERATOR")
                .OrderBy(x=>x.Id).Select(x=>new{x.Id,x.AdvertiserId,x.WorkspaceId,x.Detail}).Take(501).ToArrayAsync(ct);
            if(rows.Length>500)return null;
            var evaluator=new CommercialOrdersReadbackController(db,host);
            foreach(var row in rows){
                var terms=StarterServiceOffer.Parse(row.Detail);
                if(terms is null||row.WorkspaceId is not Guid workspace||row.Id!=StarterServiceOffer.OfferId(terms.CampaignId,terms.CampaignDigest)
                    ||terms.AmountCents!=StarterCustomerLifecycle.StarterPriceCents||terms.Currency!="usd"){
                    facts.Add(new(row.AdvertiserId,false,false,false,null,null,MalformedOffer:true));continue;
                }
                var accepted=await StarterServiceOffer.CurrentAccepted(db,terms.CampaignId,row.Id,ct);
                if(accepted is null){facts.Add(new(row.AdvertiserId,false,false,false,null,null));continue;}
                // The accepted order must bind to the same advertiser and workspace as its offer row.
                if(accepted.AdvertiserId!=row.AdvertiserId||accepted.WorkspaceId!=workspace||accepted.VersionId!=row.Id){
                    facts.Add(new(row.AdvertiserId,false,false,false,null,null,MalformedOffer:true));continue;
                }
                var provenance=await StarterOfferProvenance.Recorded(db,new(row.Id,terms.CampaignId,row.AdvertiserId,workspace),ct);
                var state=await evaluator.EvaluatePayment(row.Id,terms,ct);
                var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,terms.CampaignId,ct);
                if(progress.Milestone=="REVIEW_REQUIRED")paymentReview++;
                StarterStripeReceipt? receipt=null;
                if(state.Paid){
                    var reconciliation=progress.ReconciliationId is not Guid rid?null
                        :await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,terms.CampaignId,rid,ct);
                    receipt=reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId)?null
                        :await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
                    if(receipt is not null&&!StarterArtworkDelivery.MatchesSignedReceipt(reconciliation!,row.Id,terms.CampaignId,receipt))receipt=null;
                }
                if(receipt is not null)receipts[facts.Count]=receipt;
                if(provenance is not null&&!state.Paid){
                    var attestation=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==StarterOfferProvenance.Id(row.Id),ct);
                    attestations.Add(new(row.Id,BlissOperationsInspection.Sha(attestation.Id.ToString("N")+"|"+(attestation.Detail??""))));
                }
                facts.Add(new(row.AdvertiserId,true,state.Paid,state.Fulfilled,receipt?.PaymentIntentId,null,Provenance:provenance,OfferId:row.Id));
            }
            await tx.CommitAsync(ct);
            return new(facts,receipts,paymentReview,attestations);
        }catch(Exception ex) when(ex is InvalidOperationException or DbUpdateException or Npgsql.NpgsqlException){return null;}
    }
}
