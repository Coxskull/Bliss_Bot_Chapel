using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
    // Margin re-checked immediately before the provider request, for network and clock delay.
    public static readonly TimeSpan RequestSafetyMargin = TimeSpan.FromMinutes(2);
    // How long the provider honours an idempotency key (Stripe: 24 hours). After that, an unknown creation outcome is
    // held for reconciliation instead of being blindly recreated.
    public static readonly TimeSpan IdempotencyRetention = TimeSpan.FromHours(24);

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
        if (acceptedAt.Value < offer.IssuedAt || acceptedAt.Value > now || acceptedAt.Value >= offer.ExpiresAt) return Refuse("ACCEPTANCE_TIME_INVALID");
        if (offer.VersionNumber != currentVersion) return Refuse("NOT_CURRENT_VERSION");
        if (now >= offer.ExpiresAt) return Refuse("EXPIRED");
        if (!StripeCurrencyRules.TryProviderAmount(offer.AmountMinor, offer.CurrencyCode, out var providerAmount, out var reason))
            return Refuse(reason ?? "PROVIDER_AMOUNT_UNAVAILABLE");
        // The actual whole-second expiry sent to the provider is what must satisfy the provider minimum.
        var expires = QuoteBinding.WholeSeconds(offer.ExpiresAt < now + MaximumSessionLifetime ? offer.ExpiresAt : now + MaximumSessionLifetime);
        if (expires - now < MinimumSessionLifetime) return Refuse("OFFER_EXPIRES_BEFORE_MINIMUM_SESSION");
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

    /// <summary>Re-check immediately before the provider request: the persisted session expiry must still leave the
    /// provider minimum plus a safety margin for network and clock delay.</summary>
    public static bool WindowStillValid(DateTimeOffset sessionExpiresAt, DateTimeOffset now) =>
        sessionExpiresAt - now >= MinimumSessionLifetime + RequestSafetyMargin;

    /// <summary>
    /// The complete, immutable provider request (Stripe Checkout Session parameters) as canonical JSON. It is persisted
    /// with the instruction BEFORE the first request and re-sent byte-for-byte on any retry of the same attempt, so the
    /// amount, currency, expiry, metadata and idempotency key can never differ between retries.
    /// </summary>
    public const string DefaultReturnBaseUrl = "https://app.alphacreativecontent.com";

    /// <summary>The only company origins a provider may return a customer to; the database enforces the same exact list.</summary>
    public static readonly IReadOnlyList<string> AuthorizedReturnOrigins = ["https://app.alphacreativecontent.com", "https://alphacreativecontent.com"];

    /// <summary>The exact authorized origin for a configured base URL, or null: https only, default port, no user info, path,
    /// query or fragment, and host on the authorized list (case-insensitive host, canonical lowercase result).</summary>
    public static string? AuthorizedReturnOrigin(string? returnBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(returnBaseUrl) || !Uri.TryCreate(returnBaseUrl.Trim(), UriKind.Absolute, out var u)) return null;
        if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || u.UserInfo.Length > 0 || u.AbsolutePath != "/" || u.Query.Length > 0
            || u.Fragment.Length > 0) return null;
        var origin = "https://" + u.IdnHost.ToLowerInvariant();
        return AuthorizedReturnOrigins.Contains(origin, StringComparer.Ordinal) ? origin : null;
    }

    // The return pages only display state; a return never settles anything (settlement needs reconciliation).
    public static string RequestSnapshot(PaymentInstructionPlan plan, string returnBaseUrl = DefaultReturnBaseUrl)
    {
        var origin = AuthorizedReturnOrigin(returnBaseUrl)
            ?? throw new ArgumentException("Return base URL must be an authorized company https origin.", nameof(returnBaseUrl));
        if (plan.Status != PaymentPlanStatus.Ready) throw new InvalidOperationException("Only a Ready plan has a provider request.");
        var metadata = new SortedDictionary<string, string>(plan.Metadata.ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal);
        var request = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["schema"] = "alpha.custom-quote-checkout-request/v1",
            ["provider"] = plan.Provider,
            ["idempotency_key"] = plan.ProviderIdempotencyKey,
            ["mode"] = "payment",
            ["client_reference_id"] = plan.OfferId.ToString("D"),
            ["currency"] = plan.ProviderCurrency,
            ["unit_amount"] = plan.ProviderAmount,
            ["quantity"] = 1,
            ["product_name"] = "ALPHA GLOBAL MEDIA order " + plan.Metadata["alpha_order_reference"],
            ["expires_at"] = plan.ProviderSessionExpiresAt.ToUnixTimeSeconds(),
            ["metadata"] = metadata,
            ["payment_intent_metadata"] = metadata,
            ["success_url"] = origin + "/advertiser-dashboard.html?custom_quote_checkout=returned",
            ["cancel_url"] = origin + "/advertiser-dashboard.html?custom_quote_checkout=cancelled",
        };
        return JsonSerializer.Serialize(request);
    }

    public static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// Whether a new provider attempt may be allocated. Never while the previous attempt's creation is unknown, its
    /// session is open, or a payment is pending, linked or settled. An unknown creation is retried with the SAME attempt
    /// (identical persisted request and key) only while the provider still honours the key; afterwards it is held for
    /// reconciliation.
    /// </summary>
    public static AttemptDecision NextAttempt(IReadOnlyList<AttemptHistory> attempts, DateTimeOffset now)
    {
        if (attempts.Count == 0) return new(AttemptAction.CreateNew, 1, null);
        var last = attempts.OrderBy(a => a.Attempt).Last();
        var events = last.Events;
        if (attempts.Any(a => a.Events.Contains(AttemptEvent.PaymentLinked))) return new(AttemptAction.Refuse, last.Attempt, "PAYMENT_LINKED_OR_SETTLED");
        if (events.Contains(AttemptEvent.PaymentPending)) return new(AttemptAction.Refuse, last.Attempt, "PREVIOUS_ATTEMPT_PAYMENT_PENDING");
        // A hold on ANY attempt (for example a late payment on an earlier, closed attempt) blocks a new one, as the database does.
        if (attempts.Any(a => a.Events.Contains(AttemptEvent.HeldForReconciliation))) return new(AttemptAction.Refuse, last.Attempt, "HELD_FOR_RECONCILIATION");
        var terminal = events.Contains(AttemptEvent.CreationFailedConfirmed) || events.Contains(AttemptEvent.SessionExpiredUnpaid);
        if (terminal)
            return last.Attempt >= MaximumAttempts ? new(AttemptAction.Refuse, last.Attempt, "MAXIMUM_ATTEMPTS")
                : new(AttemptAction.CreateNew, last.Attempt + 1, null);
        if (last.Bound) return new(AttemptAction.ReuseOpenSession, last.Attempt, null);
        return now - last.PreparedAt < IdempotencyRetention
            ? new(AttemptAction.RetrySameAttempt, last.Attempt, null)
            : new(AttemptAction.Refuse, last.Attempt, "HOLD_FOR_RECONCILIATION");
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

public enum AttemptEvent { CreationFailedConfirmed, SessionExpiredUnpaid, PaymentPending, PaymentLinked, HeldForReconciliation }

public enum AttemptAction { CreateNew, RetrySameAttempt, ReuseOpenSession, Refuse }

public sealed record AttemptHistory(int Attempt, DateTimeOffset PreparedAt, bool Bound, IReadOnlySet<AttemptEvent> Events);

public sealed record AttemptDecision(AttemptAction Action, int Attempt, string? RefusalCode);

public static class AttemptEvents
{
    public static string Code(AttemptEvent e) => e switch
    {
        AttemptEvent.CreationFailedConfirmed => "CREATION_FAILED_CONFIRMED",
        AttemptEvent.SessionExpiredUnpaid => "SESSION_EXPIRED_UNPAID",
        AttemptEvent.PaymentPending => "PAYMENT_PENDING",
        AttemptEvent.PaymentLinked => "PAYMENT_LINKED",
        _ => "HELD_FOR_RECONCILIATION",
    };

    public static AttemptEvent? Parse(string code) =>
        Enum.GetValues<AttemptEvent>().Cast<AttemptEvent?>().FirstOrDefault(e => Code(e!.Value) == code);
}
