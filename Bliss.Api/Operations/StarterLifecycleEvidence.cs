using Bliss.Api.Controllers;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bliss.Api.Operations;

// Shared read-only evidence for the customer lifecycle view (T11) and the operations
// inspection feed (T12): one RepeatableRead snapshot of validated Starter offers, their
// accepted binding, recorded provenance, payment progress and signed receipt, and (AGM-015 T11) the
// signed receipt's received time, the unresolved payment-review flag and the validated operator
// closure snapshot. No live calls.
public static class StarterLifecycleEvidence
{
    public sealed record Gathered(List<StarterCustomerLifecycle.OrderFact> Facts,Dictionary<int,StarterStripeReceipt> Receipts,
        int PaymentReviewRequired,Dictionary<int,ClosureRead>? Closures=null,IReadOnlyList<Attestation>? ProvenanceAttestations=null);
    // AGM-015 T12: per accepted offer with a recorded provenance attestation, the digest of that immutable event (row id +
    // detail). Identifiers stay in Bliss; only opaque digests leave it, as positive resolution evidence.
    public sealed record Attestation(Guid OfferId,string EvidenceSha256);
    // AGM-015 T11: a validated closure snapshot with its recorded render authorization (for the Factory cost read).
    public sealed record ClosureRead(StarterOrderCompletion.Snapshot Snapshot,StarterVideoRenderAuthorization.Authorization? Render,bool RenderValid);

    // null = unavailable (bound exceeded or database error); never presented as an empty ledger.
    public static async Task<Gathered?> GatherAsync(BlissDbContext db,IHostEnvironment host,CancellationToken ct)
    {
        var facts=new List<StarterCustomerLifecycle.OrderFact>();
        var receipts=new Dictionary<int,StarterStripeReceipt>();
        var paymentReview=0;
        var closures=new Dictionary<int,ClosureRead>();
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
                // AGM-015 T11: the verified signed receipt's received time is the payment timestamp (no inference).
                var receiptUtc=receipt is null?null:await ReceiptReceivedUtc(db,receipt.EventId,ct);
                // AGM-015 T11: the order's operator closure (stable id per offer) through the shared validated chain.
                var closure=StarterCustomerLifecycle.ClosureNone;DateTime? closedUtc=null;
                if(state.Paid){
                    var closureId=StarterOrderCompletion.ClosureId(row.Id);
                    var closureRow=await db.WeddingPlannerAuditEvents.AsNoTracking()
                        .SingleOrDefaultAsync(x=>x.Id==closureId&&x.Action==StarterOrderCompletion.ClosureAction,ct);
                    if(closureRow is not null){
                        var snapshot=progress.ReconciliationId is not Guid rid?null
                            :await StarterClosureEvidence.Snapshot(db,terms,accepted,rid,closureRow,ct);
                        if(snapshot is null||snapshot.OfferId!=row.Id)closure=StarterCustomerLifecycle.ClosureReview;
                        else{
                            closure=StarterCustomerLifecycle.ClosureValidated;closedUtc=closureRow.OccurredAt;
                            var (render,renderValid)=await StarterClosureEvidence.RecordedRenderAuthorization(db,accepted,row.Id,snapshot.ReconciliationId,ct);
                            closures[facts.Count]=new(snapshot,render,renderValid);
                        }
                    }
                }
                if(provenance is not null){
                    var attestationId=StarterOfferProvenance.Id(row.Id);
                    var attested=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==attestationId,ct);
                    attestations.Add(new(row.Id,BlissOperationsInspection.Sha(attested.Id.ToString("N")+"|"+(attested.Detail??""))));
                }
                facts.Add(new(row.AdvertiserId,true,state.Paid,state.Fulfilled,receipt?.PaymentIntentId,null,Provenance:provenance,OfferId:row.Id,
                    PaymentReceiptUtc:receiptUtc,Closure:closure,ClosedUtc:closedUtc,PaymentReview:progress.Milestone=="REVIEW_REQUIRED"));
            }
            await tx.CommitAsync(ct);
            return new(facts,receipts,paymentReview,closures,attestations);
        }catch(Exception ex) when(ex is InvalidOperationException or DbUpdateException or Npgsql.NpgsqlException){return null;}
    }

    // received_at of the stored signed Stripe receipt, read in the same RepeatableRead transaction as
    // FindSignedReceipt. Null when there is no transaction or no row.
    private static async Task<DateTime?> ReceiptReceivedUtc(BlissDbContext db,string eventId,CancellationToken ct)
    {
        var tx=db.Database.CurrentTransaction;
        if(tx is null)return null;
        await using var cmd=db.Database.GetDbConnection().CreateCommand();
        cmd.Transaction=tx.GetDbTransaction();
        cmd.CommandTimeout=10;
        cmd.CommandText="SELECT received_at FROM public.alpha_starter_stripe_receipts WHERE event_id = @event";
        var parameter=cmd.CreateParameter();
        parameter.ParameterName="event";parameter.DbType=System.Data.DbType.String;parameter.Value=eventId;
        cmd.Parameters.Add(parameter);
        return await cmd.ExecuteScalarAsync(ct) is DateTime t?DateTime.SpecifyKind(t,DateTimeKind.Utc):null;
    }
}
