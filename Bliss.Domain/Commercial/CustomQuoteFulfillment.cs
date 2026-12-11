namespace Bliss.Domain.Commercial;

// Issue #891 stage 6: one derived fulfillment stage per custom-quote offer, computed only from recorded evidence (offer
// state, append-only payment attempts and their lifecycle events, settlement observations). It is the single gate for
// production: ProductionAuthorized is true only for exactly one verified MATCHED settlement of the accepted offer with
// no held or contradicting payment evidence. It authorizes nothing else (checkout, reconciliation and delivery keep
// their own checks) and never advances on contradictory evidence: that is REVIEW_REQUIRED, decided by staff.
//
// Stages (each needs every earlier one):
//   AWAITING_ACCEPTANCE -> AWAITING_PAYMENT_INSTRUCTIONS (payments not available) | AWAITING_CHECKOUT
//   -> AWAITING_PAYMENT (an attempt exists that is open or whose creation outcome is unknown)
//   -> PAYMENT_PENDING (asynchronous payment in progress) -> PAYMENT_VERIFICATION (provider linked, not yet settled)
//   -> PAID_READY_FOR_PRODUCTION
//   Side stages: PAYMENT_REVIEW (held payment or a non-matching observation), SUPERSEDED, EXPIRED, REVIEW_REQUIRED.
public static class CustomQuoteFulfillment
{
    public const string Customer = "CUSTOMER", Alpha = "ALPHA", None = "NONE";

    public static readonly string[] Codes =
    [
        "AWAITING_ACCEPTANCE", "AWAITING_PAYMENT_INSTRUCTIONS", "AWAITING_CHECKOUT", "AWAITING_PAYMENT", "PAYMENT_PENDING",
        "PAYMENT_VERIFICATION", "PAYMENT_REVIEW", "PAID_READY_FOR_PRODUCTION", "SUPERSEDED", "EXPIRED", "REVIEW_REQUIRED",
        "IN_PRODUCTION", "PRODUCTION_ON_HOLD", "DELIVERED", "COMPLETED",
    ];

    // Observations that are informational only: the provider reports the session unpaid, or a settled payment was
    // re-observed. Every other non-MATCHED
    // observation (amount, currency, quote, digest, reference, timing, test mode, duplicate) needs a staff decision.
    // DUPLICATE_SAME_PAYMENT: the reader's code for a DUPLICATE observation of the very payment that settled the order
    // (same provider payment reference as the MATCHED settlement), produced by reconciling a settled order again.
    public const string DuplicateSamePayment = "DUPLICATE_SAME_PAYMENT";
    private static readonly HashSet<string> InformationalObservations = new(StringComparer.Ordinal) { "NOT_PAID", DuplicateSamePayment };

    public sealed record Attempt(int Number, bool Bound, IReadOnlySet<AttemptEvent> Events);

    /// <param name="OfferState">CustomQuoteAcceptance.State: AWAITING_ACCEPTANCE, ACCEPTED, SUPERSEDED or EXPIRED.</param>
    /// <param name="PaymentsAvailable">The stage 5 payment schema is installed (evidence is readable).</param>
    /// <param name="Attempts">Every payment attempt of this offer with its lifecycle events.</param>
    /// <param name="Observations">Every settlement observation outcome recorded for this offer (MATCHED, AMOUNT_MISMATCH, ...).</param>
    /// <param name="Production">Stage 7: the production order's recorded lifecycle, or null when no order has been opened.</param>
    public sealed record Evidence(string OfferState, bool PaymentsAvailable, IReadOnlyList<Attempt> Attempts, IReadOnlyList<string> Observations,
        IReadOnlyList<CustomQuoteProductionLifecycle.Recorded>? Production = null);

    public sealed record Stage(string Code, string NextStep, string NextActor)
    {
        public bool ProductionAuthorized => Code == "PAID_READY_FOR_PRODUCTION";
    }

    public sealed record AdvertiserCapabilities(bool AcceptOffer, bool StartCheckout, bool ResumeCheckout);

    public sealed record StaffCapabilities(bool Reconcile, bool StartProduction, bool ResolvePaymentReview, bool RecordProduction = false);

    private static Stage Review => new("REVIEW_REQUIRED", "Order needs manual review. Contact ALPHA support before taking any action.", Alpha);

    public static Stage Derive(Evidence e)
    {
        var matched = e.Observations.Count(o => o == "MATCHED");
        var blocking = e.Observations.Any(o => o != "MATCHED" && !InformationalObservations.Contains(o));
        var events = e.Attempts.SelectMany(a => a.Events).ToList();
        var linkedAttempts = e.Attempts.Count(a => a.Events.Contains(AttemptEvent.PaymentLinked));
        var held = events.Contains(AttemptEvent.HeldForReconciliation);
        var anyPaymentEvidence = e.Attempts.Count > 0 || e.Observations.Count > 0;

        // Contradictions: payment evidence for an offer that was never accepted, more than one settlement, a settlement
        // without exactly one linked payment, or attempts that are not numbered 1..n.
        if (e.OfferState != "ACCEPTED" && anyPaymentEvidence) return Review;
        if (matched > 1 || linkedAttempts > 1) return Review;
        if (matched == 1 && linkedAttempts != 1) return Review;
        if (!e.Attempts.Select(a => a.Number).OrderBy(n => n).SequenceEqual(Enumerable.Range(1, e.Attempts.Count))) return Review;
        // A production order can only exist on a settled order (the database refuses it otherwise).
        if (e.Production is not null && (matched != 1 || e.OfferState != "ACCEPTED")) return Review;

        switch (e.OfferState)
        {
            case "AWAITING_ACCEPTANCE": return new("AWAITING_ACCEPTANCE", "Review and accept the exact quotation terms.", Customer);
            case "SUPERSEDED": return new("SUPERSEDED", "A newer version of this quotation replaces it.", None);
            case "EXPIRED": return new("EXPIRED", "This quotation expired before acceptance. Ask ALPHA for a new quotation.", Customer);
            case "ACCEPTED": break;
            default: return Review;
        }

        // A settled order with any held or contradicting payment evidence (for example a second payment on a closed
        // attempt) is not released to production until staff resolve it.
        if (matched == 1)
            return held || blocking
                ? new("PAYMENT_REVIEW", "ALPHA is reviewing a payment record on this order. Do not pay again.", Alpha)
                : e.Production is { } history ? ProductionStage(history)
                : new("PAID_READY_FOR_PRODUCTION", "Payment verified. ALPHA is preparing your production.", Alpha);
        if (held || blocking) return new("PAYMENT_REVIEW", "ALPHA is reviewing a payment record on this order. Do not pay again.", Alpha);
        if (linkedAttempts == 1) return new("PAYMENT_VERIFICATION", "Payment received. ALPHA is verifying it. Do not pay again.", Alpha);
        if (events.Contains(AttemptEvent.PaymentPending))
            return new("PAYMENT_PENDING", "Your payment is processing with the provider. Do not pay again.", None);
        if (!e.PaymentsAvailable)
            return new("AWAITING_PAYMENT_INSTRUCTIONS", "ALPHA will provide secure payment instructions for this order.", Alpha);
        var latest = e.Attempts.OrderBy(a => a.Number).LastOrDefault();
        if (latest is not null && !Terminal(latest))
            return new("AWAITING_PAYMENT", "Continue with your secure checkout for this order. Pay only once.", Customer);
        return new("AWAITING_CHECKOUT", "Start secure checkout for the exact accepted amount.", Customer);
    }

    private static Stage ProductionStage(IReadOnlyList<CustomQuoteProductionLifecycle.Recorded> history) => CustomQuoteProductionLifecycle.FulfillmentStage(history) switch
    {
        "COMPLETED" => new("COMPLETED", "Your order is complete.", None),
        "DELIVERED" => new("DELIVERED", "Your advertisement has been delivered. Please review it.", Customer),
        "PRODUCTION_ON_HOLD" => new("PRODUCTION_ON_HOLD", "Production is paused. ALPHA will contact you.", Alpha),
        _ => new("IN_PRODUCTION", "Your advertisement is in production.", Alpha),
    };

    // An attempt is closed when its creation was confirmed not to happen, or its session expired unpaid.
    private static bool Terminal(Attempt a) =>
        a.Events.Contains(AttemptEvent.CreationFailedConfirmed) || a.Events.Contains(AttemptEvent.SessionExpiredUnpaid);

    public static AdvertiserCapabilities ForAdvertiser(Stage stage, bool acceptanceEnabled, bool checkoutEnabled) => new(
        AcceptOffer: acceptanceEnabled && stage.Code == "AWAITING_ACCEPTANCE",
        StartCheckout: checkoutEnabled && stage.Code == "AWAITING_CHECKOUT",
        ResumeCheckout: checkoutEnabled && stage.Code == "AWAITING_PAYMENT");

    public static StaffCapabilities ForStaff(Stage stage, Evidence e, bool reconciliationEnabled) => new(
        Reconcile: reconciliationEnabled && e.PaymentsAvailable && e.Attempts.Any(a => a.Bound)
            && stage.Code is "AWAITING_PAYMENT" or "PAYMENT_PENDING" or "PAYMENT_VERIFICATION" or "PAYMENT_REVIEW",
        StartProduction: stage.ProductionAuthorized && e.Production is null,
        ResolvePaymentReview: stage.Code is "PAYMENT_REVIEW" or "REVIEW_REQUIRED",
        RecordProduction: e.Production is not null && stage.Code is "IN_PRODUCTION" or "PRODUCTION_ON_HOLD" or "DELIVERED");
}
