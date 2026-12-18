using System.Globalization;

namespace Bliss.Domain.Commercial;

// AGM-DYNAMIC-PRICING-INTEGRATION-CLOSURE: the quote -> checkout -> settlement money contract for an issued
// individualized offer (QuoteBinding.Issue). Pure and deterministic: no Stripe call, persistence, HTTP or clock read.
//   Delta_money = |P_quote - P_checkout| + |P_checkout - P_settlement| = 0
// compared like-for-like: same currency, same integer minor units, gross amounts only (refunds and adjustments are
// reconciled separately). A checkout is always exactly one line at the offer's total; nothing is added, rounded,
// converted or floored. There is no fixed or universal price anywhere in this file.
//
// Currency: Stripe expects amounts in the currency's minor unit and treats currencies as two-decimal unless listed
// otherwise (zero-decimal, three-decimal and special cases such as ISK/HUF/TWD/UGX). To make Stripe minor units provably
// identical to ISO 4217 minor units without a conversion table, only the eight pilot-market currencies plus USD are
// accepted (EUR, RON, COP, DOP, PHP, MYR, USD), all two-decimal on both sides. Any other currency is refused, not converted.
public static class QuoteCheckoutContract
{
    public static readonly IReadOnlySet<string> CheckoutCurrencies =
        new HashSet<string>(StringComparer.Ordinal) { "EUR", "RON", "COP", "DOP", "PHP", "MYR", "USD" };

    public const string CurrencyNotSupported = "CHECKOUT_CURRENCY_NOT_SUPPORTED";
    public const string OfferInvalid = "CHECKOUT_OFFER_INVALID";
    public const string OfferExpired = "CHECKOUT_OFFER_EXPIRED";
    public const string BindingRequired = "CHECKOUT_BINDING_REQUIRED";
    public const string LiveModeRefused = "CHECKOUT_LIVE_MODE_REFUSED";
    public const string Mismatch = "CHECKOUT_SETTLEMENT_MISMATCH";
    public const string NotPaid = "CHECKOUT_NOT_PAID";

    /// <summary>The exact checkout request for an offer: one line, quantity 1, unit amount = offer total.</summary>
    public sealed record CheckoutRequest(Guid QuoteId, int VersionNumber, string ClientReferenceId, string Currency,
        long UnitAmountMinor, int Quantity, IReadOnlyDictionary<string, string> Metadata);

    /// <summary>What a test-mode Stripe Checkout Session and its PaymentIntent report (read back, never trusted blindly).</summary>
    public sealed record SettlementReadback(bool Livemode, string Mode, string PaymentStatus, string Currency,
        long AmountSubtotal, long AmountTotal, long LineItemUnitAmount, int LineItemQuantity, long AmountReceived,
        string ClientReferenceId, IReadOnlyDictionary<string, string> Metadata);

    public sealed record Equivalence(bool Equivalent, string? Refusal, long DeltaMinor, long QuoteMinor, long CheckoutMinor,
        long? SettlementMinor, string Currency);

    private static bool Hex64(string? s) => s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static string ClientReference(QuoteOffer o) =>
        o.QuoteId.ToString("D") + ":v" + o.VersionNumber.ToString(CultureInfo.InvariantCulture);

    /// <summary>Build the checkout request, or a refusal code. Never changes the amount.</summary>
    public static (CheckoutRequest? Request, string? Refusal) Build(QuoteOffer o, string bindingDigest, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(o);
        if (now >= o.ExpiresAt || now < o.IssuedAt) return (null, OfferExpired);
        return Prepare(o, bindingDigest);
    }

    // The request fields only; expiry is a property of *creating* a checkout, not of verifying a completed one.
    private static (CheckoutRequest? Request, string? Refusal) Prepare(QuoteOffer o, string bindingDigest)
    {
        if (o.QuoteId == Guid.Empty || o.VersionNumber < 1 || o.AmountMinor <= 0 || string.IsNullOrWhiteSpace(o.OrderReference))
            return (null, OfferInvalid);
        if (!CheckoutCurrencies.Contains(o.CurrencyCode ?? string.Empty) || !Iso4217.TryExponent(o.CurrencyCode, out var exp) || exp != 2)
            return (null, CurrencyNotSupported);
        if (!Hex64(bindingDigest)) return (null, BindingRequired);
        var metadata = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["alpha_quote_id"] = o.QuoteId.ToString("D"),
            ["alpha_quote_version"] = o.VersionNumber.ToString(CultureInfo.InvariantCulture),
            ["alpha_order_reference"] = o.OrderReference,
            ["alpha_binding_digest"] = bindingDigest,
            ["alpha_amount_minor"] = o.AmountMinor.ToString(CultureInfo.InvariantCulture),
            ["alpha_currency"] = o.CurrencyCode!,
        };
        return (new CheckoutRequest(o.QuoteId, o.VersionNumber, ClientReference(o), o.CurrencyCode!.ToLowerInvariant(),
            o.AmountMinor, 1, metadata), null);
    }

    /// <summary>Verify a test-mode settlement readback against the offer. Equivalent only when Delta_money = 0 and every
    /// binding field matches; a live-mode readback is refused (this contract is for authorized test-mode evidence).</summary>
    public static Equivalence Verify(QuoteOffer o, string bindingDigest, SettlementReadback r)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(r);
        var (req, refusal) = Prepare(o, bindingDigest);
        var currency = o.CurrencyCode ?? string.Empty;
        if (req is null) return new Equivalence(false, refusal, -1, o.AmountMinor, 0, null, currency);
        if (r.Livemode) return new Equivalence(false, LiveModeRefused, -1, o.AmountMinor, req.UnitAmountMinor, null, currency);
        var checkout = r.LineItemQuantity == 1 ? r.LineItemUnitAmount : -1;
        long Abs(long x) => x < 0 ? checked(-x) : x;
        var sameCurrency = string.Equals(r.Currency, req.Currency, StringComparison.Ordinal);
        if (!sameCurrency || checkout < 0 || r.AmountReceived < 0 || r.Metadata is null)
            return new Equivalence(false, Mismatch, -1, o.AmountMinor, checkout, r.AmountReceived, currency);
        // Nonnegative inputs keep both differences representable. Their sum may still overflow.
        var quoteGap = Abs(o.AmountMinor - checkout);
        var settlementGap = Abs(checkout - r.AmountReceived);
        if (quoteGap > long.MaxValue - settlementGap)
            return new Equivalence(false, Mismatch, -1, o.AmountMinor, checkout, r.AmountReceived, currency);
        var delta = quoteGap + settlementGap;
        var bound = r.Mode == "payment" && r.AmountSubtotal == checkout && r.AmountTotal == checkout
            && r.ClientReferenceId == req.ClientReferenceId
            && req.Metadata.All(kv => r.Metadata.TryGetValue(kv.Key, out var v) && v == kv.Value);
        if (r.PaymentStatus != "paid") return new Equivalence(false, NotPaid, delta, o.AmountMinor, checkout, r.AmountReceived, currency);
        return new Equivalence(delta == 0 && bound, delta == 0 && bound ? null : Mismatch, delta, o.AmountMinor, checkout,
            r.AmountReceived, currency);
    }
}
