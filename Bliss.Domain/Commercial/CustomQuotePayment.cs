using System.Globalization;

namespace Bliss.Domain.Commercial;

// Issue #891 stage 5 (offline, provider-neutral): how an ACCEPTED custom-quote offer becomes a payment instruction and
// how a provider observation is recorded. Nothing here calls a provider. The application must persist the planned
// instruction (its deterministic idempotency key and exact provider amount) BEFORE any provider request, and the
// provider's payment reference BEFORE the customer receives any link, so settlement can only ever match a reference
// that was recorded in advance.

public enum PaymentPlanStatus { Ready, Refused }

public sealed record PaymentInstructionPlan(
    PaymentPlanStatus Status, string? RefusalCode,
    Guid OfferId, string Provider, int Attempt, string ProviderIdempotencyKey,
    long ProviderAmount, string ProviderCurrency, DateTimeOffset ProviderSessionExpiresAt,
    IReadOnlyDictionary<string, string> Metadata);

public static class CustomQuotePayment
{
    // Provider checkout sessions (Stripe Checkout) must expire between 30 minutes and 24 hours after creation. The
    // session may never outlive the offer, and an offer that expires sooner than the minimum is not payable.
    public static readonly TimeSpan MinimumSessionLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaximumSessionLifetime = TimeSpan.FromHours(24);
    public const int MaximumAttempts = 5;
    public const string Stripe = "STRIPE";

    public static string IdempotencyKey(Guid offerId, int attempt) =>
        "alpha-cq-" + offerId.ToString("N") + "-a" + attempt.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Plan one payment instruction for an accepted, current, unexpired offer. Amount and currency come only from the
    /// stored offer; the provider metadata carries the quote identity and the server binding digest that
    /// QuoteReceiptMatcher later requires. Refusals name the reason; nothing is defaulted or converted.
    /// </summary>
    public static PaymentInstructionPlan Plan(QuoteOffer offer, Guid offerId, string bindingDigest, DateTimeOffset? acceptedAt,
        int currentVersion, DateTimeOffset now, int attempt, string provider = Stripe)
    {
        ArgumentNullException.ThrowIfNull(offer);
        PaymentInstructionPlan Refuse(string code) => new(PaymentPlanStatus.Refused, code, offerId, provider, attempt,
            string.Empty, 0, string.Empty, default, new Dictionary<string, string>());

        if (offerId == Guid.Empty || attempt is < 1 or > MaximumAttempts) return Refuse("INVALID_REQUEST");
        if (provider != Stripe) return Refuse("PROVIDER_NOT_SUPPORTED");
        if (bindingDigest is not { Length: 64 } || !bindingDigest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return Refuse("BINDING_DIGEST_REQUIRED");
        if (acceptedAt is null) return Refuse("NOT_ACCEPTED");
        if (offer.VersionNumber != currentVersion) return Refuse("NOT_CURRENT_VERSION");
        if (now >= offer.ExpiresAt) return Refuse("EXPIRED");
        if (offer.ExpiresAt - now < MinimumSessionLifetime) return Refuse("OFFER_EXPIRES_BEFORE_MINIMUM_SESSION");
        if (!StripeCurrencyRules.TryProviderAmount(offer.AmountMinor, offer.CurrencyCode, out var providerAmount, out var reason))
            return Refuse(reason ?? "PROVIDER_AMOUNT_UNAVAILABLE");

        var expires = QuoteBinding.WholeSeconds(offer.ExpiresAt < now + MaximumSessionLifetime ? offer.ExpiresAt : now + MaximumSessionLifetime);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["alpha_offer_id"] = offerId.ToString("D"),
            ["alpha_quote_id"] = offer.QuoteId.ToString("D"),
            ["alpha_quote_version"] = offer.VersionNumber.ToString(CultureInfo.InvariantCulture),
            ["alpha_order_reference"] = offer.OrderReference,
            ["alpha_binding_digest"] = bindingDigest,
        };
        return new(PaymentPlanStatus.Ready, null, offerId, provider, attempt, IdempotencyKey(offerId, attempt), providerAmount,
            offer.CurrencyCode.ToLowerInvariant(), expires, metadata);
    }

    /// <summary>
    /// The append-only observation outcome stored for a matcher result (commercial.custom_quote_receipt_outcomes).
    /// NotAccepted is never recordable: observations reference an acceptance, so such a receipt is held outside the
    /// quote evidence for staff.
    /// </summary>
    public static string? ObservationOutcome(ReceiptOutcome outcome) => outcome switch
    {
        ReceiptOutcome.Matched => "MATCHED",
        ReceiptOutcome.NotPaid => "NOT_PAID",
        ReceiptOutcome.TestMode => "TEST_MODE",
        ReceiptOutcome.QuoteMismatch => "QUOTE_MISMATCH",
        ReceiptOutcome.PaymentReferenceMismatch => "PAYMENT_REFERENCE_MISMATCH",
        ReceiptOutcome.DigestMismatch => "DIGEST_MISMATCH",
        ReceiptOutcome.AmountMismatch => "AMOUNT_MISMATCH",
        ReceiptOutcome.CurrencyMismatch => "CURRENCY_MISMATCH",
        ReceiptOutcome.PaidAtMissing => "PAID_AT_MISSING",
        ReceiptOutcome.PaidBeforeAcceptance => "PAID_BEFORE_ACCEPTANCE",
        ReceiptOutcome.PaidAfterExpiry => "PAID_AFTER_EXPIRY",
        ReceiptOutcome.Duplicate => "DUPLICATE",
        _ => null,
    };
}
