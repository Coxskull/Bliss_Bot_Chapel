namespace Bliss.Domain.Commercial;

// Issue #891 stage 7: the production lifecycle of a custom-quote production order, mirroring the database trigger
// commercial.check_production_event (the database is the authority; this mirror explains state and pre-checks actions).
//   BRIEF_RECORDED -> IN_PRODUCTION -> QA_PASSED (artifact) -> DELIVERED (the QA'd artifact) -> CUSTOMER_ACCEPTED
//   ON_HOLD may interrupt any stage before CUSTOMER_ACCEPTED; only RESUMED follows a hold. Every forward step and RESUMED
//   re-checks the same payment predicate as opening (PaymentBlock); ON_HOLD stays allowed; payment holds are never cleared.
public static class CustomQuoteProductionLifecycle
{
    public const string BriefRecorded = "BRIEF_RECORDED", InProduction = "IN_PRODUCTION", QaPassed = "QA_PASSED", Delivered = "DELIVERED",
        CustomerAccepted = "CUSTOMER_ACCEPTED", OnHold = "ON_HOLD", Resumed = "RESUMED";

    public static readonly string[] Events = [BriefRecorded, InProduction, QaPassed, Delivered, CustomerAccepted, OnHold, Resumed];
    private static readonly string[] Progress = [BriefRecorded, InProduction, QaPassed, Delivered, CustomerAccepted];

    public sealed record Recorded(string Event, string? ArtifactSha256);

    /// <summary>The last progress stage ("NONE" before any) and whether the order is currently on hold.</summary>
    public static (string Stage, bool Held) State(IReadOnlyList<Recorded> history)
    {
        var stage = history.LastOrDefault(e => Progress.Contains(e.Event, StringComparer.Ordinal))?.Event ?? "NONE";
        var held = history.LastOrDefault(e => e.Event is OnHold or Resumed)?.Event == OnHold;
        return (stage, held);
    }

    /// <summary>
    /// The authoritative payment predicate shared by opening an order and by every forward step or RESUMED (mirror of
    /// check_production_order / check_production_event): null when exactly one MATCHED settlement exists, no observation
    /// needs a staff decision and no payment attempt is held; otherwise the database's refusal code, in its precedence.
    /// </summary>
    public static string? PaymentBlock(int matchedSettlements, bool reviewRequiredObservation, bool paymentHeld) =>
        matchedSettlements != 1 ? "PRODUCTION_SETTLEMENT_NOT_UNIQUE"
        : reviewRequiredObservation ? "PRODUCTION_PAYMENT_REVIEW_REQUIRED"
        : paymentHeld ? "PRODUCTION_PAYMENT_HELD" : null;

    /// <summary>Null when the event may be recorded next, otherwise the database's refusal code.</summary>
    public static string? Refusal(IReadOnlyList<Recorded> history, string candidate, string? artifactSha256, bool paymentHeld) =>
        Refusal(history, candidate, artifactSha256, PaymentBlock(1, false, paymentHeld));

    /// <summary>As above, with the full payment predicate (PaymentBlock) evaluated for this order.</summary>
    public static string? Refusal(IReadOnlyList<Recorded> history, string candidate, string? artifactSha256, string? paymentBlock)
    {
        if (!Events.Contains(candidate, StringComparer.Ordinal)) return "PRODUCTION_EVENT_UNKNOWN";
        if (candidate is QaPassed or Delivered != (artifactSha256 is { Length: 64 } && artifactSha256.All(Uri.IsHexDigit)
            && artifactSha256 == artifactSha256.ToLowerInvariant()))
            return "PRODUCTION_ARTIFACT_REQUIRED_EXACTLY_FOR_QA_AND_DELIVERY";
        var (stage, held) = State(history);
        if (candidate == OnHold) return held || stage == CustomerAccepted ? "PRODUCTION_EVENT_OUT_OF_ORDER" : null;
        if (candidate == Resumed) { if (!held) return "PRODUCTION_EVENT_OUT_OF_ORDER"; }
        else if (held) return "PRODUCTION_ON_HOLD";
        else
        {
            var index = Array.IndexOf(Progress, candidate);
            var expected = stage == "NONE" ? 0 : Array.IndexOf(Progress, stage) + 1;
            if (index != expected) return "PRODUCTION_EVENT_OUT_OF_ORDER";
        }
        if (paymentBlock is not null) return paymentBlock;
        if (candidate == Delivered && artifactSha256 != history.LastOrDefault(e => e.Event == QaPassed)?.ArtifactSha256)
            return "PRODUCTION_DELIVERY_NOT_QA_ARTIFACT";
        return null;
    }

    /// <summary>The customer-safe fulfillment stage for an open production order.</summary>
    public static string FulfillmentStage(IReadOnlyList<Recorded> history)
    {
        var (stage, held) = State(history);
        if (stage == CustomerAccepted) return "COMPLETED";
        if (held) return "PRODUCTION_ON_HOLD";
        return stage == Delivered ? "DELIVERED" : "IN_PRODUCTION";
    }
}
