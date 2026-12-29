using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Bliss.Domain.Commercial;

// Issue #891, stage 1: the domain contract for individualized, country-native quotes and the integrity of
// their acceptance and payment. Pure and deterministic: no persistence, HTTP, provider call or clock reads.
// There is NO universal price, minimum, fixed tier or exchange-rate conversion anywhere in this file.

/// <summary>ISO 4217 minor-unit exponents for currencies ALPHA may quote in. Unknown codes are refused, never guessed.</summary>
public static class Iso4217
{
    private static readonly IReadOnlyDictionary<string, int> Exponents = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["USD"] = 2, ["EUR"] = 2, ["GBP"] = 2, ["CAD"] = 2, ["AUD"] = 2, ["NZD"] = 2, ["SGD"] = 2,
        ["PHP"] = 2, ["COP"] = 2, ["MXN"] = 2, ["BRL"] = 2, ["RON"] = 2, ["INR"] = 2, ["IDR"] = 2,
        ["ZAR"] = 2, ["NGN"] = 2, ["KES"] = 2, ["AED"] = 2, ["PLN"] = 2, ["MYR"] = 2, ["THB"] = 2,
        ["DOP"] = 2, ["PAB"] = 2,
        ["JPY"] = 0, ["KRW"] = 0, ["VND"] = 0, ["CLP"] = 0, ["ISK"] = 0, ["UGX"] = 0,
        ["KWD"] = 3, ["BHD"] = 3, ["JOD"] = 3, ["OMR"] = 3, ["TND"] = 3,
    };

    public static bool IsWellFormed(string? code) =>
        code is { Length: 3 } && code.All(c => c is >= 'A' and <= 'Z');

    public static bool TryExponent(string? code, out int exponent)
    {
        exponent = 0;
        return IsWellFormed(code) && Exponents.TryGetValue(code!, out exponent);
    }

    /// <summary>Display an exact minor-unit amount with the currency's own number of decimals.</summary>
    public static string Format(long amountMinor, string currencyCode)
    {
        if (!TryExponent(currencyCode, out var e)) throw new ArgumentException("Unsupported currency.", nameof(currencyCode));
        var value = e == 0 ? amountMinor.ToString(CultureInfo.InvariantCulture)
            : (amountMinor / (decimal)Pow10(e)).ToString("F" + e.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return value + " " + currencyCode;
    }

    internal static long Pow10(int e) { long p = 1; for (var i = 0; i < e; i++) p *= 10; return p; }
}

public enum EvidenceStatus { Verified, Unverified, Missing }

/// <summary>The market the quote is for, backed by a versioned market economic profile.</summary>
public sealed record MarketEvidence(string CountryCode, string LocalCurrencyCode, Guid? MarketProfileId,
    EvidenceStatus Status, DateTimeOffset? EffectiveAt);

/// <summary>A scope cost already expressed in the quote's local currency, with its evidence reference.</summary>
public sealed record CostLine(string Kind, string Description, long AmountMinor, string CurrencyCode,
    string EvidenceReference, bool Verified);

/// <summary>Tax basis for the customer's jurisdiction. A verified 0 bp basis (for example exempt) is allowed.</summary>
public sealed record TaxBasis(string Jurisdiction, int RateBasisPoints, string SourceReference, bool Verified);

public sealed record CustomQuoteRequest(
    Guid QuoteId, int VersionNumber, Guid AdvertiserId, string OrderReference,
    MarketEvidence Market, string CurrencyCode, IReadOnlyList<CostLine> Costs,
    int MarginBasisPoints, TaxBasis? Tax, long? CustomerBudgetMinor,
    DateTimeOffset IssuedAt, TimeSpan ValidFor);

public enum QuoteComputationStatus { Ready, InformationRequired }
public enum BudgetFit { NotProvided, WithinBudget, ExceedsBudget }

public sealed record QuoteComputation(
    QuoteComputationStatus Status, IReadOnlyList<string> Missing,
    long? SubtotalMinor, long? MarginMinor, long? TaxMinor, long? TotalMinor,
    string CurrencyCode, BudgetFit BudgetFit, DateTimeOffset? ExpiresAt);

public static class CustomQuoteCalculator
{
    public static readonly string[] CostKinds = ["PRODUCTION", "CREATOR_PLACEMENT", "MEDIA", "COORDINATION", "THIRD_PARTY"];
    public static readonly TimeSpan MaximumValidity = TimeSpan.FromDays(30);

    /// <summary>
    /// Compose a quote only from verified, local-currency evidence. Anything missing is reported as information
    /// to request; no amount is invented, defaulted, converted or floored.
    /// </summary>
    /// <summary>Refusal code when the subtotal, margin, tax or total cannot be represented in 64-bit minor units.</summary>
    public const string AmountOutOfRange = "AMOUNT_OUT_OF_RANGE";

    public static QuoteComputation Compute(CustomQuoteRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var missing = new List<string>();
        var currency = r.CurrencyCode ?? string.Empty;
        if (!Iso4217.TryExponent(currency, out _)) missing.Add("SUPPORTED_CURRENCY_REQUIRED");
        if (r.QuoteId == Guid.Empty || r.AdvertiserId == Guid.Empty || r.VersionNumber < 1
            || string.IsNullOrWhiteSpace(r.OrderReference)) missing.Add("QUOTE_IDENTITY_REQUIRED");

        var m = r.Market;
        if (m is null || m.Status == EvidenceStatus.Missing || m.MarketProfileId is null || m.MarketProfileId == Guid.Empty)
            missing.Add("MARKET_EVIDENCE_REQUIRED");
        else
        {
            if (m.Status != EvidenceStatus.Verified) missing.Add("VERIFIED_MARKET_EVIDENCE_REQUIRED");
            if (m.CountryCode is not { Length: 2 } || !m.CountryCode.All(c => c is >= 'A' and <= 'Z')) missing.Add("MARKET_COUNTRY_REQUIRED");
            // Country-native: the quote is priced in the market's own currency, never an exchange-rate restatement.
            if (!string.Equals(m.LocalCurrencyCode, currency, StringComparison.Ordinal)) missing.Add("LOCAL_CURRENCY_REQUIRED");
        }

        var costs = r.Costs ?? [];
        if (costs.Count == 0) missing.Add("SCOPE_COST_REQUIRED");
        for (var i = 0; i < costs.Count; i++)
        {
            var c = costs[i];
            if (c is null || !CostKinds.Contains(c.Kind, StringComparer.Ordinal)) { missing.Add($"COST_KIND_REQUIRED:{i}"); continue; }
            if (c.AmountMinor <= 0) missing.Add($"COST_AMOUNT_REQUIRED:{i}");
            if (!string.Equals(c.CurrencyCode, currency, StringComparison.Ordinal)) missing.Add($"LOCAL_CURRENCY_COST_REQUIRED:{i}");
            if (!c.Verified || string.IsNullOrWhiteSpace(c.EvidenceReference)) missing.Add($"VERIFIED_COST_EVIDENCE_REQUIRED:{i}");
        }

        if (r.MarginBasisPoints is < 0 or > 10_000) missing.Add("STAFF_MARGIN_DECISION_REQUIRED");
        if (r.Tax is null) missing.Add("TAX_BASIS_REQUIRED");
        else if (!r.Tax.Verified || r.Tax.RateBasisPoints is < 0 or > 10_000
            || string.IsNullOrWhiteSpace(r.Tax.Jurisdiction) || string.IsNullOrWhiteSpace(r.Tax.SourceReference))
            missing.Add("VERIFIED_TAX_BASIS_REQUIRED");
        if (r.ValidFor <= TimeSpan.Zero || r.ValidFor > MaximumValidity) missing.Add("VALIDITY_PERIOD_REQUIRED");
        if (r.CustomerBudgetMinor is <= 0) missing.Add("CUSTOMER_BUDGET_INVALID");

        if (missing.Count > 0)
            return new QuoteComputation(QuoteComputationStatus.InformationRequired, missing, null, null, null, null,
                currency, BudgetFit.NotProvided, null);

        long subtotal, margin, tax, total;
        try
        {
            subtotal = checked(costs.Sum(c => c.AmountMinor));
            margin = RoundHalfUp(subtotal, r.MarginBasisPoints);
            var taxable = checked(subtotal + margin);
            tax = RoundHalfUp(taxable, r.Tax!.RateBasisPoints);
            total = checked(taxable + tax);
        }
        catch (OverflowException)
        {
            // Fail closed: a total that cannot be represented in 64-bit minor units is refused, never thrown or wrapped.
            return new QuoteComputation(QuoteComputationStatus.InformationRequired, [AmountOutOfRange], null, null, null, null,
                currency, BudgetFit.NotProvided, null);
        }
        var fit = r.CustomerBudgetMinor is null ? BudgetFit.NotProvided
            : total <= r.CustomerBudgetMinor ? BudgetFit.WithinBudget : BudgetFit.ExceedsBudget;
        return new QuoteComputation(QuoteComputationStatus.Ready, [], subtotal, margin, tax, total, currency, fit,
            r.IssuedAt + r.ValidFor);
    }

    // Integer minor units only; half-up rounding of a basis-point share. Shared with the section 14 comparison.
    internal static long RoundHalfUp(long amount, int basisPoints) =>
        (long)decimal.Round(amount * (decimal)basisPoints / 10_000m, 0, MidpointRounding.AwayFromZero);
}

/// <summary>An issued offer: one exact quote version, customer, order, amount, currency and validity window.</summary>
/// <remarks>TermsSha256, when present (64 lowercase hex), is the digest of the immutable customer terms document; it is
/// then part of the binding (v2), so accepting the binding digest accepts exactly those terms.</remarks>
public sealed record QuoteOffer(Guid QuoteId, int VersionNumber, Guid AdvertiserId, string OrderReference,
    long AmountMinor, string CurrencyCode, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, string TermsSha256 = "");

public static class QuoteBinding
{
    /// <summary>
    /// Server-keyed HMAC over the canonical offer. It travels in provider metadata and on acceptance requests, and is
    /// always recomputed from the stored offer: a client can never assert a price, currency or identity.
    /// </summary>
    public static string Digest(QuoteOffer o, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(o);
        if (key is null || key.Length < 32) throw new ArgumentException("Binding key must be at least 32 bytes.", nameof(key));
        if (o.IssuedAt != WholeSeconds(o.IssuedAt) || o.ExpiresAt != WholeSeconds(o.ExpiresAt))
            throw new ArgumentException("Offer timestamps must be whole UTC seconds (issue offers via QuoteBinding.Issue).", nameof(o));
        var canonical = string.Join('|', string.IsNullOrEmpty(o.TermsSha256) ? "alpha-quote-binding-v1" : "alpha-quote-binding-v2", o.QuoteId.ToString("D"),
            o.VersionNumber.ToString(CultureInfo.InvariantCulture), o.AdvertiserId.ToString("D"), o.OrderReference,
            o.AmountMinor.ToString(CultureInfo.InvariantCulture), o.CurrencyCode,
            o.IssuedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            o.ExpiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(o.TermsSha256))
        {
            if (o.TermsSha256.Length != 64 || !o.TermsSha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new ArgumentException("Terms digest must be 64 lowercase hex characters.", nameof(o));
            canonical += "|" + o.TermsSha256;
        }
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static bool Matches(QuoteOffer o, byte[] key, string? presented) =>
        presented is { Length: 64 } && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Digest(o, key)), Encoding.ASCII.GetBytes(presented));

    /// <summary>Create an offer from a Ready computation. Throws if the computation is not Ready.</summary>
    /// <summary>
    /// Compute from this exact request and issue only if Ready. Timestamps are normalized to whole UTC seconds here,
    /// so the stored offer and its binding digest can never disagree on precision.
    /// </summary>
    public static QuoteOffer Issue(CustomQuoteRequest r, string termsSha256 = "")
    {
        var c = CustomQuoteCalculator.Compute(r);
        if (c.Status != QuoteComputationStatus.Ready || c.TotalMinor is not long total || c.ExpiresAt is not DateTimeOffset exp)
            throw new InvalidOperationException("Only a Ready computation can be issued as an offer.");
        return new QuoteOffer(r.QuoteId, r.VersionNumber, r.AdvertiserId, r.OrderReference, total, c.CurrencyCode,
            WholeSeconds(r.IssuedAt), WholeSeconds(exp), termsSha256);
    }

    public static DateTimeOffset WholeSeconds(DateTimeOffset t) =>
        DateTimeOffset.FromUnixTimeSeconds(t.ToUnixTimeSeconds());
}

public enum AcceptanceOutcome { Accepted, Replayed, Expired, NotCurrentVersion, WrongCustomer, Tampered, AlreadyAccepted, InvalidRequest }

public static class QuoteAcceptance
{
    /// <summary>Accept exactly one current, unexpired, untampered offer for its own customer. Idempotent per key.</summary>
    public static AcceptanceOutcome Evaluate(QuoteOffer offer, byte[] key, int currentVersion, Guid requestingAdvertiserId,
        string? presentedDigest, DateTimeOffset now, string idempotencyKey, string? existingAcceptanceKey)
    {
        // Identity and integrity are checked first on EVERY request, including replays: a foreign or tampered
        // request never learns that an acceptance exists.
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return AcceptanceOutcome.InvalidRequest;
        if (!QuoteBinding.Matches(offer, key, presentedDigest)) return AcceptanceOutcome.Tampered;
        if (requestingAdvertiserId != offer.AdvertiserId) return AcceptanceOutcome.WrongCustomer;
        // A legitimate same-key retry stays a replay even after expiry; a different key never re-accepts.
        if (existingAcceptanceKey is not null)
            return string.Equals(existingAcceptanceKey, idempotencyKey, StringComparison.Ordinal)
                ? AcceptanceOutcome.Replayed : AcceptanceOutcome.AlreadyAccepted;
        if (offer.VersionNumber != currentVersion) return AcceptanceOutcome.NotCurrentVersion;
        if (now >= offer.ExpiresAt) return AcceptanceOutcome.Expired;
        return AcceptanceOutcome.Accepted;
    }
}

/// <summary>A payment-provider receipt as read back server-side from the provider (never from the browser).</summary>
/// <param name="PaymentReference">Provider payment object created for this accepted offer (for example a checkout session).</param>
/// <param name="PaidAt">Authoritative provider settlement time read server-side; null means not verified.</param>
public sealed record ProviderReceipt(string ReceiptId, string Status, bool LiveMode, long AmountMinor, string CurrencyCode,
    string? MetadataQuoteId, int? MetadataVersion, string? MetadataDigest, string? PaymentReference, DateTimeOffset? PaidAt);

public enum ReceiptOutcome
{
    Matched, NotAccepted, NotPaid, TestMode, QuoteMismatch, PaymentReferenceMismatch, DigestMismatch,
    AmountMismatch, CurrencyMismatch, PaidAtMissing, PaidBeforeAcceptance, PaidAfterExpiry, Duplicate,
}

public static class QuoteReceiptMatcher
{
    /// <summary>
    /// A receipt settles an accepted offer only on an exact match of quote, version, provider payment reference,
    /// binding digest, amount and currency, with a verified settlement time inside [accepted, expiry), once. Anything else is held for staff; nothing is auto-corrected or refunded.
    /// </summary>
    public static ReceiptOutcome Match(QuoteOffer offer, byte[] key, DateTimeOffset? acceptedAt, string? expectedPaymentReference,
        ProviderReceipt r, IReadOnlySet<string> processedReceiptIds, bool quoteAlreadyPaid, bool requireLiveMode)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (processedReceiptIds.Contains(r.ReceiptId) || quoteAlreadyPaid) return ReceiptOutcome.Duplicate;
        if (acceptedAt is null) return ReceiptOutcome.NotAccepted;
        if (!string.Equals(r.Status, "paid", StringComparison.Ordinal)) return ReceiptOutcome.NotPaid;
        if (requireLiveMode && !r.LiveMode) return ReceiptOutcome.TestMode;
        if (!string.Equals(r.MetadataQuoteId, offer.QuoteId.ToString("D"), StringComparison.Ordinal)
            || r.MetadataVersion != offer.VersionNumber) return ReceiptOutcome.QuoteMismatch;
        if (string.IsNullOrWhiteSpace(expectedPaymentReference)
            || !string.Equals(r.PaymentReference, expectedPaymentReference, StringComparison.Ordinal))
            return ReceiptOutcome.PaymentReferenceMismatch;
        if (!QuoteBinding.Matches(offer, key, r.MetadataDigest)) return ReceiptOutcome.DigestMismatch;
        // Providers report lower-case ISO codes; compare normalized, then require the exact minor-unit amount.
        if (!string.Equals((r.CurrencyCode ?? string.Empty).ToUpperInvariant(), offer.CurrencyCode, StringComparison.Ordinal))
            return ReceiptOutcome.CurrencyMismatch;
        if (r.AmountMinor != offer.AmountMinor) return ReceiptOutcome.AmountMismatch;
        // Settlement time, not creation time: a checkout opened before expiry but paid later must not settle.
        if (r.PaidAt is not DateTimeOffset paidAt) return ReceiptOutcome.PaidAtMissing;
        if (paidAt < acceptedAt.Value || paidAt < offer.IssuedAt) return ReceiptOutcome.PaidBeforeAcceptance;
        if (paidAt >= offer.ExpiresAt) return ReceiptOutcome.PaidAfterExpiry;
        return ReceiptOutcome.Matched;
    }
}

public sealed record CurrencyTotal(string CurrencyCode, long AmountMinor, int Count);

public static class CommercialReporting
{
    /// <summary>Group amounts per currency. There is deliberately no cross-currency grand total.</summary>
    public static IReadOnlyList<CurrencyTotal> GroupByCurrency(IEnumerable<(string CurrencyCode, long AmountMinor)> amounts) =>
        amounts.GroupBy(a => a.CurrencyCode, StringComparer.Ordinal)
            .Select(g => new CurrencyTotal(g.Key, checked(g.Sum(x => x.AmountMinor)), g.Count()))
            .OrderBy(t => t.CurrencyCode, StringComparer.Ordinal).ToArray();
}

/// <summary>
/// Provider (Stripe) currency rules, kept SEPARATE from ISO 4217: a provider may represent a currency with a different
/// exponent or limits. Only explicitly reviewed currencies are configured; everything else is refused.
/// Source: Stripe "Supported currencies" (two-decimal by default; COP max 10 digits, IDR 12, others 8; ISK/UGX are
/// zero-decimal in ISO but must be sent as two-decimal multiples of 100, so they are not configured here).
/// </summary>
public static class StripeCurrencyRules
{
    private sealed record Rule(int ProviderExponent, int MaxDigits);

    // The seven current markets (PH PHP, RO RON, ID IDR, MY MYR, CO COP, PA USD, DO DOP) plus EUR for ES/PT/LT.
    private static readonly IReadOnlyDictionary<string, Rule> Rules = new Dictionary<string, Rule>(StringComparer.Ordinal)
    {
        ["PHP"] = new(2, 8), ["RON"] = new(2, 8), ["IDR"] = new(2, 12), ["MYR"] = new(2, 8),
        ["COP"] = new(2, 10), ["USD"] = new(2, 8), ["DOP"] = new(2, 8), ["EUR"] = new(2, 8),
    };

    public static IReadOnlyCollection<string> ConfiguredCurrencies => Rules.Keys.ToArray();

    /// <summary>Inverse of TryProviderAmount: the exact ISO minor amount for a provider amount, or false if inexact.</summary>
    public static bool TryIsoAmount(long providerAmount, string currencyCode, out long isoMinor)
    {
        isoMinor = 0;
        if (providerAmount <= 0 || !Iso4217.TryExponent(currencyCode, out var isoExponent) || !Rules.TryGetValue(currencyCode, out var rule)
            || rule.ProviderExponent < isoExponent) return false;
        var factor = Iso4217.Pow10(rule.ProviderExponent - isoExponent);
        if (providerAmount % factor != 0) return false;
        isoMinor = providerAmount / factor;
        return true;
    }

    /// <summary>Convert an ISO minor amount to the provider's integer amount, or return why it cannot be charged.</summary>
    public static bool TryProviderAmount(long isoMinor, string currencyCode, out long providerAmount, out string? reason)
    {
        providerAmount = 0; reason = null;
        if (!Iso4217.TryExponent(currencyCode, out var isoExponent)) { reason = "UNSUPPORTED_CURRENCY"; return false; }
        if (!Rules.TryGetValue(currencyCode, out var rule)) { reason = "PROVIDER_CURRENCY_NOT_CONFIGURED"; return false; }
        if (isoMinor <= 0) { reason = "INVALID_AMOUNT"; return false; }
        if (rule.ProviderExponent < isoExponent) { reason = "PROVIDER_EXPONENT_LOSES_PRECISION"; return false; }
        providerAmount = checked(isoMinor * Iso4217.Pow10(rule.ProviderExponent - isoExponent));
        if (providerAmount.ToString(CultureInfo.InvariantCulture).Length > rule.MaxDigits) { reason = "PROVIDER_MAXIMUM_EXCEEDED"; providerAmount = 0; return false; }
        return true;
    }
}
