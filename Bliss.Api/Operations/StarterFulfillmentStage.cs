namespace Bliss.Api.Operations;

// AGM-019-T10: one derived fulfillment stage per Starter order, computed only from
// already recorded evidence. It authorizes nothing: payment, render, release and
// delivery keep their own independent checks. Evidence that is out of order or
// contradictory is REVIEW_REQUIRED, never silently advanced.
//
// Transition graph (each stage needs every earlier one):
//   AWAITING_ACCEPTANCE → AWAITING_PAYMENT_INSTRUCTIONS → AWAITING_PAYMENT
//   → IN_PRODUCTION (→ PRODUCTION_REVIEW while a render exception is held)
//   → PACKAGE_READY_FOR_REVIEW
//   → (REVISION_IN_PROGRESS → PACKAGE_READY_FOR_REVIEW, at most once)
//   → AWAITING_FINAL_APPROVAL → COMPLETED
public static class StarterFulfillmentStage
{
    // Acknowledged and Approved refer to the current package: the revised one once a
    // revision was requested, otherwise the original.
    // ProductionExceptionHeld: a durable render exception is held for review. It only
    // matters before a package exists; a recorded package supersedes it.
    public sealed record Evidence(bool Accepted,string PaymentMilestone,bool OriginalPackage,bool RevisionRequested,
        bool RevisedPackage,bool Acknowledged,bool Approved,bool ProductionExceptionHeld=false);
    public sealed record Stage(string Code,string NextStep,string NextActor);

    public const string Customer="CUSTOMER",Alpha="ALPHA",None="NONE";
    public static readonly string[] Codes=["AWAITING_ACCEPTANCE","AWAITING_PAYMENT_INSTRUCTIONS","AWAITING_PAYMENT","IN_PRODUCTION",
        "PRODUCTION_REVIEW","PACKAGE_READY_FOR_REVIEW","REVISION_IN_PROGRESS","AWAITING_FINAL_APPROVAL","COMPLETED","REVIEW_REQUIRED"];
    private static Stage Review=>new("REVIEW_REQUIRED","Order needs manual review. Contact ALPHA support before taking any action.",Alpha);

    public static Stage Derive(Evidence e)
    {
        var paid=e.PaymentMilestone=="RECONCILIATION_RECORDED";
        // Later evidence must never exist without the evidence it depends on.
        if(!e.Accepted&&(e.PaymentMilestone!="AWAITING_ACCEPTANCE"||e.OriginalPackage||e.RevisionRequested||e.RevisedPackage||e.Acknowledged||e.Approved))return Review;
        if(!paid&&(e.OriginalPackage||e.RevisionRequested||e.RevisedPackage||e.Acknowledged||e.Approved||e.ProductionExceptionHeld))return Review;
        if(!e.OriginalPackage&&(e.RevisionRequested||e.RevisedPackage||e.Acknowledged||e.Approved))return Review;
        if(!e.RevisionRequested&&e.RevisedPackage)return Review;
        if(e.Approved&&!e.Acknowledged)return Review;
        // A pending revision supersedes the original package: acknowledgement or approval
        // of the current package cannot exist until the revised package is recorded.
        if(e.RevisionRequested&&!e.RevisedPackage&&(e.Acknowledged||e.Approved))return Review;
        if(!e.Accepted)return new("AWAITING_ACCEPTANCE","Review and accept the offer.",Customer);
        return e.PaymentMilestone switch
        {
            "AWAITING_PAYMENT_INSTRUCTIONS"=>new("AWAITING_PAYMENT_INSTRUCTIONS","ALPHA will record secure payment instructions.",Alpha),
            "PAYMENT_INSTRUCTIONS_RECORDED"=>new("AWAITING_PAYMENT","Use the order's secure payment link once. Do not pay twice.",Customer),
            "RECONCILIATION_RECORDED"=>Paid(e),
            _=>Review
        };
    }
    private static Stage Paid(Evidence e)
    {
        // Customer-safe: the failure reason and recovery eligibility stay staff-only.
        if(!e.OriginalPackage&&e.ProductionExceptionHeld)
            return new("PRODUCTION_REVIEW","ALPHA is reviewing production of your order. No action is needed from you.",Alpha);
        if(!e.OriginalPackage)return new("IN_PRODUCTION","ALPHA is preparing your package. Quality review happens before it is shared.",Alpha);
        if(e.RevisionRequested&&!e.RevisedPackage)return new("REVISION_IN_PROGRESS","ALPHA is preparing your included revision.",Alpha);
        if(!e.Acknowledged)return new("PACKAGE_READY_FOR_REVIEW","Review your private package and confirm receipt.",Customer);
        if(!e.Approved)return new("AWAITING_FINAL_APPROVAL",e.RevisionRequested?"Approve your revised package."
            :"Approve the package or request your included revision.",Customer);
        return new("COMPLETED","Order complete. Release outside this private package stays held unless separately approved.",None);
    }
}
