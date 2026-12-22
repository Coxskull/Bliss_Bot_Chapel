using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Domain;

// AGM-COMMERCIAL-BRIDGE-20261218-01. Synthetic end-to-end money path through the existing domain services, in order:
//   QuoteBinding.Issue -> QuoteBinding.Digest (server HMAC key) -> QuoteAcceptance.Evaluate (stage 4)
//   -> QuoteCheckoutContract.Build -> fake test-mode settlement readback -> QuoteCheckoutContract.Verify (delta = 0)
//   -> QuoteReceiptMatcher.Match (stage 5 matching) -> StripeCurrencyRules.TryProviderAmount.
// Every market, floor, cost, tax rate and key below is FICTIONAL test evidence. No provider, network, database or live
// payment is used. Stage 5 checkout creation is NOT wired to any route in this repository; this exercises the service
// boundary only, and stage 4 acceptance stays default-off.
public sealed class CommercialBridgeEightMarketTests
{
    private static readonly DateTimeOffset Issued = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly Guid Advertiser = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly CommissionPolicy Policy = new(2000, 2500);
    private const int Commission = 2250;

    // Market keys as used by the public intake (supabase/functions/alpha-public-intake/marketplace-budget.mjs).
    public static TheoryData<string, string, string, long, long, int> PilotMarkets => new()
    {
        { "MADRID", "ES", "EUR", 42_000, 15_000, 2_100 },
        { "LISBON", "PT", "EUR", 38_500, 0, 2_300 },
        { "VILNIUS", "LT", "EUR", 33_000, 9_900, 2_100 },
        { "BUCHAREST", "RO", "RON", 180_000, 25_000, 1_900 },
        { "MEDELLIN", "CO", "COP", 52_000_000, 8_000_000, 1_900 },
        { "SANTO_DOMINGO", "DO", "DOP", 2_400_000, 300_000, 1_800 },
        { "MANILA", "PH", "PHP", 420_000, 150_000, 1_200 },
        { "KUALA_LUMPUR", "MY", "MYR", 120_000, 30_000, 800 },
    };

    private sealed record Chain(QuoteOffer Offer, string Digest, QuoteCheckoutContract.CheckoutRequest Request,
        PlacementSplit Split, QuoteComputation Computation);

    private static CustomQuoteRequest Request(string market, string country, string currency, long floor, long extras, int taxBp,
        EvidenceStatus evidence = EvidenceStatus.Verified)
    {
        var split = PlacementSettlement.MinimumPlacement(floor, Commission, Policy);
        Assert.True(split.Feasible, split.Refusal);
        var costs = new List<CostLine> { new("CREATOR_PLACEMENT", "Fictional placement", split.PlacementMinor, currency, "fictional:placement", true) };
        if (extras > 0) costs.Add(new("PRODUCTION", "Fictional production", extras, currency, "fictional:production", true));
        return new CustomQuoteRequest(Guid.Parse("11111111-1111-4111-8111-111111111111"), 1, Advertiser, "FICTIONAL-" + market,
            new MarketEvidence(country, currency, Guid.Parse("33333333-3333-4333-8333-333333333333"), evidence, Issued.AddDays(-10)),
            currency, costs, 0, new TaxBasis(country, taxBp, "fictional-tax-ref", true), null, Issued, TimeSpan.FromDays(14));
    }

    private static Chain Issue(string market, string country, string currency, long floor, long extras, int taxBp)
    {
        var request = Request(market, country, currency, floor, extras, taxBp);
        var computation = CustomQuoteCalculator.Compute(request);
        Assert.Equal(QuoteComputationStatus.Ready, computation.Status);
        var offer = QuoteBinding.Issue(request);
        var digest = QuoteBinding.Digest(offer, Key);
        var (checkout, refusal) = QuoteCheckoutContract.Build(offer, digest, Issued.AddHours(1));
        Assert.Null(refusal);
        return new Chain(offer, digest, checkout!, PlacementSettlement.MinimumPlacement(floor, Commission, Policy), computation);
    }

    private static QuoteCheckoutContract.SettlementReadback Readback(QuoteCheckoutContract.CheckoutRequest r, long? amount = null,
        string? currency = null, string status = "paid", bool live = false, IReadOnlyDictionary<string, string>? metadata = null,
        long? received = null)
    {
        var a = amount ?? r.UnitAmountMinor;
        return new(live, "payment", status, currency ?? r.Currency, a, a, a, 1, received ?? a, r.ClientReferenceId, metadata ?? r.Metadata);
    }

    private static ProviderReceipt Receipt(Chain c, long? amount = null, string? currency = null, string status = "paid",
        string? digest = null, DateTimeOffset? paidAt = null, string receiptId = "rcpt_fictional_1") =>
        new(receiptId, status, false, amount ?? c.Offer.AmountMinor, currency ?? c.Request.Currency, c.Offer.QuoteId.ToString("D"),
            c.Offer.VersionNumber, digest ?? c.Digest, "cs_fictional_1", paidAt ?? Issued.AddHours(2));

    private static AcceptanceOutcome Accept(Chain c, string? digest = null, DateTimeOffset? now = null, string? existingKey = null) =>
        QuoteAcceptance.Evaluate(c.Offer, Key, 1, Advertiser, digest ?? c.Digest, now ?? Issued.AddHours(1), "idem-1", existingKey);

    [Theory]
    [MemberData(nameof(PilotMarkets))]
    public void Pilot_market_accept_checkout_settle_and_match_with_zero_delta(string market, string country, string currency,
        long floor, long extras, int taxBp)
    {
        var c = Issue(market, country, currency, floor, extras, taxBp);

        // Currency and minor units: country-native, two-decimal on both the ISO and provider side, no conversion.
        Assert.Equal(currency, c.Offer.CurrencyCode);
        Assert.True(Iso4217.TryExponent(currency, out var exp) && exp == 2);
        Assert.True(StripeCurrencyRules.TryProviderAmount(c.Offer.AmountMinor, currency, out var providerAmount, out var why), why);
        Assert.Equal(c.Offer.AmountMinor, providerAmount);

        // Creator floor and commission, pass-through extras and tax remain intact in the issued total.
        Assert.True(c.Split.CreatorMinor >= floor);
        Assert.Equal(c.Split.PlacementMinor + extras, c.Computation.SubtotalMinor);
        Assert.Equal(0, c.Computation.MarginMinor);
        Assert.Equal(checked(c.Computation.SubtotalMinor!.Value + c.Computation.TaxMinor!.Value), c.Offer.AmountMinor);

        // Stage 4 acceptance, checkout request, settlement equivalence and stage 5 receipt matching.
        Assert.Equal(AcceptanceOutcome.Accepted, Accept(c));
        Assert.Equal(1, c.Request.Quantity);
        Assert.Equal(c.Offer.AmountMinor, c.Request.UnitAmountMinor);
        Assert.Equal(currency.ToLowerInvariant(), c.Request.Currency);
        var eq = QuoteCheckoutContract.Verify(c.Offer, c.Digest, Readback(c.Request));
        Assert.True(eq.Equivalent, eq.Refusal);
        Assert.Equal(0, eq.DeltaMinor);
        Assert.Equal(eq.QuoteMinor, eq.CheckoutMinor);
        Assert.Equal(eq.CheckoutMinor, eq.SettlementMinor);
        Assert.Equal(ReceiptOutcome.Matched, QuoteReceiptMatcher.Match(c.Offer, Key, Issued.AddHours(1), "cs_fictional_1",
            Receipt(c), new HashSet<string>(), false, requireLiveMode: false));
    }

    [Fact]
    public void Wrong_currency_or_amount_is_refused_at_settlement_and_at_receipt_matching()
    {
        var c = Issue("MADRID", "ES", "EUR", 42_000, 15_000, 2_100);
        var wrongCurrency = QuoteCheckoutContract.Verify(c.Offer, c.Digest, Readback(c.Request, currency: "usd"));
        Assert.False(wrongCurrency.Equivalent);
        Assert.Equal(QuoteCheckoutContract.Mismatch, wrongCurrency.Refusal);
        var short1 = QuoteCheckoutContract.Verify(c.Offer, c.Digest, Readback(c.Request, received: c.Offer.AmountMinor - 1));
        Assert.False(short1.Equivalent);
        Assert.Equal(1, short1.DeltaMinor);
        var none = new HashSet<string>();
        var at = Issued.AddHours(1);
        Assert.Equal(ReceiptOutcome.CurrencyMismatch, QuoteReceiptMatcher.Match(c.Offer, Key, at, "cs_fictional_1", Receipt(c, currency: "ron"), none, false, false));
        Assert.Equal(ReceiptOutcome.AmountMismatch, QuoteReceiptMatcher.Match(c.Offer, Key, at, "cs_fictional_1", Receipt(c, amount: c.Offer.AmountMinor + 1), none, false, false));
    }

    [Fact]
    public void Expired_or_tampered_binding_is_refused()
    {
        var c = Issue("BUCHAREST", "RO", "RON", 180_000, 25_000, 1_900);
        var tampered = new string('0', 64);
        Assert.Equal(AcceptanceOutcome.Tampered, Accept(c, digest: tampered));
        Assert.Equal(AcceptanceOutcome.Expired, Accept(c, now: c.Offer.ExpiresAt));
        Assert.Equal(QuoteCheckoutContract.OfferExpired, QuoteCheckoutContract.Build(c.Offer, c.Digest, c.Offer.ExpiresAt).Refusal);
        // A price raised after issuance no longer matches the server-keyed binding.
        var raised = c.Offer with { AmountMinor = c.Offer.AmountMinor + 1 };
        Assert.False(QuoteBinding.Matches(raised, Key, c.Digest));
        Assert.Equal(ReceiptOutcome.DigestMismatch, QuoteReceiptMatcher.Match(c.Offer, Key, Issued.AddHours(1), "cs_fictional_1",
            Receipt(c, digest: tampered), new HashSet<string>(), false, false));
        Assert.Equal(ReceiptOutcome.PaidAfterExpiry, QuoteReceiptMatcher.Match(c.Offer, Key, Issued.AddHours(1), "cs_fictional_1",
            Receipt(c, paidAt: c.Offer.ExpiresAt), new HashSet<string>(), false, false));
    }

    [Fact]
    public void Unpaid_duplicate_and_replayed_payments_never_settle_twice()
    {
        var c = Issue("MANILA", "PH", "PHP", 420_000, 150_000, 1_200);
        Assert.Equal(QuoteCheckoutContract.NotPaid, QuoteCheckoutContract.Verify(c.Offer, c.Digest, Readback(c.Request, status: "unpaid")).Refusal);
        var at = Issued.AddHours(1);
        Assert.Equal(ReceiptOutcome.NotPaid, QuoteReceiptMatcher.Match(c.Offer, Key, at, "cs_fictional_1", Receipt(c, status: "open"), new HashSet<string>(), false, false));
        Assert.Equal(ReceiptOutcome.Duplicate, QuoteReceiptMatcher.Match(c.Offer, Key, at, "cs_fictional_1", Receipt(c),
            new HashSet<string> { "rcpt_fictional_1" }, false, false));
        Assert.Equal(ReceiptOutcome.Duplicate, QuoteReceiptMatcher.Match(c.Offer, Key, at, "cs_fictional_1", Receipt(c, receiptId: "rcpt_fictional_2"),
            new HashSet<string>(), quoteAlreadyPaid: true, false));
        Assert.Equal(ReceiptOutcome.NotAccepted, QuoteReceiptMatcher.Match(c.Offer, Key, null, "cs_fictional_1", Receipt(c), new HashSet<string>(), false, false));
        // Acceptance replay with the same key is idempotent; a different key never re-accepts.
        Assert.Equal(AcceptanceOutcome.Replayed, Accept(c, existingKey: "idem-1"));
        Assert.Equal(AcceptanceOutcome.AlreadyAccepted, Accept(c, existingKey: "idem-other"));
        // The checkout request is identical on replay, so a retry cannot change the amount.
        var (again, _) = QuoteCheckoutContract.Build(c.Offer, c.Digest, Issued.AddHours(3));
        Assert.Equal(c.Request.UnitAmountMinor, again!.UnitAmountMinor);
        Assert.Equal(c.Request.ClientReferenceId, again.ClientReferenceId);
    }

    [Fact]
    public void Live_mode_is_refused_for_test_evidence_and_required_when_configured()
    {
        var c = Issue("KUALA_LUMPUR", "MY", "MYR", 120_000, 30_000, 800);
        Assert.Equal(QuoteCheckoutContract.LiveModeRefused, QuoteCheckoutContract.Verify(c.Offer, c.Digest, Readback(c.Request, live: true)).Refusal);
        Assert.Equal(ReceiptOutcome.TestMode, QuoteReceiptMatcher.Match(c.Offer, Key, Issued.AddHours(1), "cs_fictional_1", Receipt(c),
            new HashSet<string>(), false, requireLiveMode: true));
    }

    [Fact]
    public void Hostile_readbacks_fail_closed_instead_of_throwing()
    {
        var c = Issue("MEDELLIN", "CO", "COP", 52_000_000, 8_000_000, 1_900);
        foreach (var r in new[]
        {
            Readback(c.Request, received: long.MinValue),
            Readback(c.Request, received: -1),
            Readback(c.Request, amount: long.MinValue),
            Readback(c.Request, amount: 0),
            Readback(c.Request, received: long.MaxValue),
            Readback(c.Request) with { Metadata = null! },
            Readback(c.Request, metadata: new Dictionary<string, string>()),
        })
        {
            var eq = QuoteCheckoutContract.Verify(c.Offer, c.Digest, r);
            Assert.False(eq.Equivalent);
            Assert.Equal(QuoteCheckoutContract.Mismatch, eq.Refusal);
        }
    }

    [Fact]
    public void Missing_market_calibration_issues_no_quote_and_acceptance_stays_default_off()
    {
        var request = Request("SANTO_DOMINGO", "DO", "DOP", 2_400_000, 300_000, 1_800, EvidenceStatus.Unverified);
        var computation = CustomQuoteCalculator.Compute(request);
        Assert.Equal(QuoteComputationStatus.InformationRequired, computation.Status);
        Assert.Null(computation.TotalMinor);
        Assert.Throws<InvalidOperationException>(() => QuoteBinding.Issue(request));
        Assert.False(CustomQuoteAcceptance.Enabled(new ConfigurationBuilder().Build()));
        Assert.False(CustomQuoteAcceptance.Enabled(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [CustomQuoteAcceptance.EnabledKey] = "false" }).Build()));
    }
}
