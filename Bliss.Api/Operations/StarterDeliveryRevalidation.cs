namespace Bliss.Api.Operations;

// AGM-019-T10: the package download reads Stripe outside the database transaction, so
// everything that decides what is delivered is read twice and must be identical: the
// current package (original or delivered revision), its manifest, the exact output hash,
// whether a revision is pending, and the signed receipt bound to the reconciliation.
// A concurrent revision request, revised package or receipt change supersedes the first read.
public static class StarterDeliveryRevalidation
{
    public sealed record Snapshot(Guid? EvidenceId,string? ManifestSha256,string? OutputId,string? OutputSha256,bool RevisionPending,
        string? EventId,string? SessionId,string? PaymentIntentId);

    public static Snapshot Of(StarterPackageEvidence.Readback? current,bool revisionPending,string outputId,StarterStripeReceipt? receipt)
    {
        var output=current?.Outputs.SingleOrDefault(x=>x.Id==outputId);
        return new(current?.EvidenceId,current?.ManifestSha256,output?.Id,output?.Sha256,revisionPending,
            receipt?.EventId,receipt?.SessionId,receipt?.PaymentIntentId);
    }

    public static bool Deliverable(Snapshot s)=>s.EvidenceId is Guid id&&id!=Guid.Empty&&s.ManifestSha256 is {Length:64}
        &&s.OutputId is not null&&s.OutputSha256 is {Length:64}&&!s.RevisionPending&&s.EventId is not null&&s.SessionId is not null
        &&s.PaymentIntentId is not null;

    public static bool StillCurrent(Snapshot beforeStripeRead,Snapshot afterStripeRead)=>
        Deliverable(beforeStripeRead)&&Deliverable(afterStripeRead)&&beforeStripeRead==afterStripeRead;
}
