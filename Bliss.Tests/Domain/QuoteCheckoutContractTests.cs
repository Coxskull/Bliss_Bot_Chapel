using Bliss.Domain.Commercial;

namespace Bliss.Tests.Domain;

// AGM-DYNAMIC-PRICING-INTEGRATION-CLOSURE. Every market, creator floor, cost and tax rate below is FICTIONAL test
// evidence chosen only to exercise the money contract in each pilot currency. None of it is an ALPHA price, rate or offer.
public sealed class QuoteCheckoutContractTests
{
    private static readonly DateTimeOffset Issued = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly CommissionPolicy Policy = new(2000, 2500);
    private const int Reference = 2250;
    private static readonly string Digest = new('a', 64);

    // Commission-mode composition exactly as CustomQuoteDesk.Compose does it: the creator floor F is settled into the
    // smallest placement P whose split pays the creator >= F at the requested commission; extras pass through at cost;
    // margin 0; tax on the taxable base.
    private static (QuoteOffer Offer, PlacementSplit Split, QuoteComputation Computation) Offer(string country, string currency,
        long creatorFloorMinor, long extrasMinor, int taxBp, long? budgetMinor = null, EvidenceStatus market = EvidenceStatus.Verified)
    {
        var split = PlacementSettlement.MinimumPlacement(creatorFloorMinor, Reference, Policy);
        Assert.True(split.Feasible, split.Refusal);
        var costs = new List<CostLine> { new("CREATOR_PLACEMENT", "Fictional placement", split.PlacementMinor, currency, "fictional:placement", true) };
        if (extrasMinor > 0) costs.Add(new("PRODUCTION", "Fictional production", extrasMinor, currency, "fictional:production", true));
        var request = new CustomQuoteRequest(Guid.Parse("11111111-1111-4111-8111-111111111111"), 1,
            Guid.Parse("22222222-2222-4222-8222-222222222222"), "FICTIONAL-" + country,
            new MarketEvidence(country, currency, Guid.Parse("33333333-3333-4333-8333-333333333333"), market, Issued.AddDays(-10)),
            currency, costs, 0, new TaxBasis(country, taxBp, "fictional-tax-ref", true), budgetMinor, Issued, TimeSpan.FromDays(14));
        var c = CustomQuoteCalculator.Compute(request);
        return (c.Status == QuoteComputationStatus.Ready ? QuoteBinding.Issue(request) : null!, split, c);
    }

    private static QuoteCheckoutContract.SettlementReadback Paid(QuoteCheckoutContract.CheckoutRequest r, long? amount = null,
        string? currency = null, int quantity = 1, bool live = false, string status = "paid", IReadOnlyDictionary<string, string>? metadata = null)
    {
        var a = amount ?? r.UnitAmountMinor;
        return new(live, "payment", status, currency ?? r.Currency, a, a, a, quantity, a, r.ClientReferenceId, metadata ?? r.Metadata);
    }

    public static TheoryData<string, string, long, long, int> PilotMarkets => new()
    {
        { "ES", "EUR", 42_000, 15_000, 2_100 },       // Madrid
        { "PT", "EUR", 38_500, 0, 2_300 },            // Lisbon
        { "RO", "RON", 180_000, 25_000, 1_900 },      // Bucharest
        { "LT", "EUR", 33_000, 9_900, 2_100 },        // Vilnius
        { "CO", "COP", 52_000_000, 8_000_000, 1_900 }, // Medellin
        { "DO", "DOP", 2_400_000, 300_000, 1_800 },   // Santo Domingo
        { "PH", "PHP", 420_000, 150_000, 1_200 },     // Manila
        { "MY", "MYR", 120_000, 30_000, 800 },        // Kuala Lumpur
    };

    [Theory]
    [MemberData(nameof(PilotMarkets))]
    public void Pilot_market_quote_checkout_and_settlement_are_exactly_equal(string country, string currency, long floor, long extras, int taxBp)
    {
        var (offer, split, c) = Offer(country, currency, floor, extras, taxBp);
        // Settlement invariants (AGM-BP-007): alpha + creator = P, commission within policy, creator floor met.
        Assert.Equal(split.PlacementMinor, split.AlphaMinor + split.CreatorMinor);
        Assert.InRange(10_000m * split.AlphaMinor / split.PlacementMinor, 2_000m, 2_500m);
        Assert.True(split.CreatorMinor >= floor);
        // Quote total = placement + extras (no markup) + tax on that base; same integer minor units as the offer.
        Assert.Equal(split.PlacementMinor + extras, c.SubtotalMinor);
        Assert.Equal(0, c.MarginMinor);
        Assert.Equal(c.SubtotalMinor + c.TaxMinor, offer.AmountMinor);
        Assert.Equal(currency, offer.CurrencyCode);

        var (req, refusal) = QuoteCheckoutContract.Build(offer, Digest, Issued.AddHours(1));
        Assert.Null(refusal);
        Assert.Equal(offer.AmountMinor, req!.UnitAmountMinor);
        Assert.Equal(1, req.Quantity);
        Assert.Equal(currency.ToLowerInvariant(), req.Currency);

        var e = QuoteCheckoutContract.Verify(offer, Digest, Paid(req));
        Assert.True(e.Equivalent, e.Refusal);
        Assert.Equal(0, e.DeltaMinor);
        Assert.Equal(offer.AmountMinor, e.SettlementMinor);
    }

    [Fact]
    public void No_universal_minimum_a_small_viable_quote_issues_and_settles_exactly()
    {
        // A small fictional creator floor (PHP 50.00) still yields a valid, exact quote: nothing is floored to a package price.
        var (offer, split, _) = Offer("PH", "PHP", 5_000, 0, 1_200);
        Assert.True(split.Feasible);
        Assert.True(offer.AmountMinor < 14_900 * 50);   // far below any former fixed-package equivalent; no floor applied
        var (req, _) = QuoteCheckoutContract.Build(offer, Digest, Issued.AddMinutes(5));
        Assert.True(QuoteCheckoutContract.Verify(offer, Digest, Paid(req!)).Equivalent);
    }

    [Fact]
    public void High_value_quote_settles_exactly_without_overflow()
    {
        var (offer, _, _) = Offer("CO", "COP", 9_000_000_000, 1_500_000_000, 1_900);
        var (req, _) = QuoteCheckoutContract.Build(offer, Digest, Issued.AddMinutes(5));
        var e = QuoteCheckoutContract.Verify(offer, Digest, Paid(req!));
        Assert.True(e.Equivalent);
        Assert.Equal(0, e.DeltaMinor);
    }

    [Fact]
    public void Any_money_or_binding_difference_is_refused_with_the_exact_delta()
    {
        var (offer, _, _) = Offer("ES", "EUR", 42_000, 15_000, 2_100);
        var (req, _) = QuoteCheckoutContract.Build(offer, Digest, Issued.AddMinutes(5));
        var off = QuoteCheckoutContract.Verify(offer, Digest, Paid(req!, amount: offer.AmountMinor + 1));
        Assert.False(off.Equivalent);
        Assert.Equal(QuoteCheckoutContract.Mismatch, off.Refusal);
        Assert.Equal(1, off.DeltaMinor);   // |q - c| + |c - s| = 1 + 0 with c = s = q + 1
        // Checkout at the quote but settlement one minor unit short: Delta = 0 + 1.
        var shortPaid = Paid(req!) with { AmountReceived = offer.AmountMinor - 1 };
        var sp = QuoteCheckoutContract.Verify(offer, Digest, shortPaid);
        Assert.False(sp.Equivalent);
        Assert.Equal(1, sp.DeltaMinor);
        Assert.Equal(QuoteCheckoutContract.Mismatch, QuoteCheckoutContract.Verify(offer, Digest, Paid(req!, currency: "usd")).Refusal);
        Assert.Equal(QuoteCheckoutContract.Mismatch, QuoteCheckoutContract.Verify(offer, Digest, Paid(req!, quantity: 2)).Refusal);
        var tampered = new Dictionary<string, string>(req!.Metadata) { ["alpha_binding_digest"] = new string('b', 64) };
        var t = QuoteCheckoutContract.Verify(offer, Digest, Paid(req, metadata: tampered));
        Assert.False(t.Equivalent);
        Assert.Equal(0, t.DeltaMinor);   // money equal, binding not: still refused
        Assert.Equal(QuoteCheckoutContract.NotPaid, QuoteCheckoutContract.Verify(offer, Digest, Paid(req, status: "unpaid")).Refusal);
        Assert.Equal(QuoteCheckoutContract.LiveModeRefused, QuoteCheckoutContract.Verify(offer, Digest, Paid(req, live: true)).Refusal);
    }

    [Fact]
    public void Malformed_settlement_readbacks_fail_closed_without_throwing()
    {
        var (offer, _, _) = Offer("ES", "EUR", 42_000, 15_000, 2_100);
        var (req, _) = QuoteCheckoutContract.Build(offer, Digest, Issued.AddMinutes(5));
        var paid = Paid(req!);
        foreach (var bad in new[]
        {
            paid with { AmountReceived = long.MinValue },
            paid with { AmountReceived = -1 },
            paid with { Metadata = null! },
            paid with { LineItemUnitAmount = long.MaxValue, AmountReceived = 0 }
        })
        {
            var result = QuoteCheckoutContract.Verify(offer, Digest, bad);
            Assert.False(result.Equivalent);
            Assert.Equal(QuoteCheckoutContract.Mismatch, result.Refusal);
            Assert.Equal(-1L, result.DeltaMinor);
        }
        var validGap = QuoteCheckoutContract.Verify(offer, Digest, paid with { AmountReceived = long.MaxValue });
        Assert.False(validGap.Equivalent);
        Assert.Equal(long.MaxValue - offer.AmountMinor, validGap.DeltaMinor);
    }

    [Fact]
    public void Checkout_creation_refuses_expired_offers_unsupported_currencies_and_missing_binding()
    {
        var (offer, _, _) = Offer("MY", "MYR", 120_000, 30_000, 800);
        Assert.Equal(QuoteCheckoutContract.OfferExpired, QuoteCheckoutContract.Build(offer, Digest, offer.ExpiresAt).Refusal);
        Assert.Equal(QuoteCheckoutContract.OfferExpired, QuoteCheckoutContract.Build(offer, Digest, offer.IssuedAt.AddSeconds(-1)).Refusal);
        Assert.Equal(QuoteCheckoutContract.BindingRequired, QuoteCheckoutContract.Build(offer, "not-a-digest", Issued.AddMinutes(1)).Refusal);
        foreach (var code in new[] { "JPY", "ISK", "KWD", "IDR" })
            Assert.Equal(QuoteCheckoutContract.CurrencyNotSupported,
                QuoteCheckoutContract.Build(offer with { CurrencyCode = code }, Digest, Issued.AddMinutes(1)).Refusal);
        // A completed payment is verified on money and binding, not on whether "now" is past the offer expiry.
        var (req, _) = QuoteCheckoutContract.Build(offer, Digest, Issued.AddMinutes(1));
        Assert.True(QuoteCheckoutContract.Verify(offer, Digest, Paid(req!)).Equivalent);
    }

    [Fact]
    public void Replay_builds_the_identical_request()
    {
        var (offer, _, _) = Offer("DO", "DOP", 2_400_000, 300_000, 1_800);
        var a = QuoteCheckoutContract.Build(offer, Digest, Issued.AddMinutes(1)).Request!;
        var b = QuoteCheckoutContract.Build(offer, Digest, Issued.AddMinutes(30)).Request!;
        Assert.Equal(a.ClientReferenceId, b.ClientReferenceId);
        Assert.Equal(a.UnitAmountMinor, b.UnitAmountMinor);
        Assert.Equal(a.Metadata, b.Metadata);
    }

    [Fact]
    public void Budget_infeasibility_is_reported_and_never_changes_the_price()
    {
        var within = Offer("RO", "RON", 180_000, 25_000, 1_900);
        var exceeds = Offer("RO", "RON", 180_000, 25_000, 1_900, budgetMinor: within.Offer.AmountMinor - 1);
        Assert.Equal(BudgetFit.ExceedsBudget, exceeds.Computation.BudgetFit);
        Assert.Equal(within.Offer.AmountMinor, exceeds.Offer.AmountMinor);
    }

    [Fact]
    public void Missing_market_calibration_issues_nothing_rather_than_a_fabricated_price()
    {
        var (_, _, c) = Offer("LT", "EUR", 33_000, 9_900, 2_100, market: EvidenceStatus.Unverified);
        Assert.Equal(QuoteComputationStatus.InformationRequired, c.Status);
        Assert.Null(c.TotalMinor);
        Assert.Contains("VERIFIED_MARKET_EVIDENCE_REQUIRED", c.Missing);
    }

    [Fact]
    public void Historical_usd_offer_shape_still_verifies_without_issuing_anything_new()
    {
        // Compatibility only: an already-issued USD offer verifies by the same contract. Nothing here issues a fixed price.
        var historical = new QuoteOffer(Guid.Parse("44444444-4444-4444-8444-444444444444"), 1, Guid.Parse("22222222-2222-4222-8222-222222222222"),
            "FICTIONAL-HISTORICAL", 14_900, "USD", Issued, Issued.AddDays(14));
        var (req, refusal) = QuoteCheckoutContract.Build(historical, Digest, Issued.AddMinutes(1));
        Assert.Null(refusal);
        Assert.True(QuoteCheckoutContract.Verify(historical, Digest, Paid(req!)).Equivalent);
    }
}
