using Bliss.Domain.Commercial;

namespace Bliss.Tests.Domain;

// Issue #891 stage 1. Every market, cost, tax and margin below is FICTIONAL test evidence chosen only to exercise
// distinct economic assumptions and currency minor units. None of it is an ALPHA price, rate or offer.
public sealed class CustomQuoteContractTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly DateTimeOffset Issued = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    private static CustomQuoteRequest Request(string country, string currency, IReadOnlyList<CostLine> costs,
        int marginBp, TaxBasis? tax, long? budget = null, EvidenceStatus market = EvidenceStatus.Verified, string? localCurrency = null) =>
        new(Guid.Parse("11111111-1111-4111-8111-111111111111"), 1, Guid.Parse("22222222-2222-4222-8222-222222222222"),
            "FICTIONAL-ORDER-1", new MarketEvidence(country, localCurrency ?? currency, Guid.Parse("33333333-3333-4333-8333-333333333333"),
                market, Issued.AddDays(-10)), currency, costs, marginBp, tax, budget, Issued, TimeSpan.FromDays(14));

    private static CostLine Cost(string kind, long minor, string currency, bool verified = true) =>
        new(kind, "Fictional " + kind.ToLowerInvariant(), minor, currency, "fictional-evidence:" + kind, verified);

    // Market 1 (fictional assumptions): two-decimal currency, local production + creator placement, 12% tax.
    [Fact]
    public void Fictional_market_PH_two_decimal_currency_exact_minor_unit_arithmetic()
    {
        var r = Request("PH", "PHP", [Cost("PRODUCTION", 1_500_000, "PHP"), Cost("CREATOR_PLACEMENT", 850_050, "PHP")],
            marginBp: 2_500, tax: new TaxBasis("PH", 1_200, "fictional-tax-ref", true), budget: 4_000_000);
        var c = CustomQuoteCalculator.Compute(r);
        Assert.Equal(QuoteComputationStatus.Ready, c.Status);
        Assert.Equal(2_350_050, c.SubtotalMinor);
        Assert.Equal(587_513, c.MarginMinor);          // 587,512.5 rounds half-up
        Assert.Equal(352_508, c.TaxMinor);             // 12% of 2,937,563 = 352,507.56 rounds half-up
        Assert.Equal(3_290_071, c.TotalMinor);
        Assert.Equal(BudgetFit.WithinBudget, c.BudgetFit);
        Assert.Equal(Issued.AddDays(14), c.ExpiresAt);
    }

    // Market 2 (fictional assumptions): zero-decimal currency, media + coordination, 10% tax, budget exceeded.
    [Fact]
    public void Fictional_market_JP_zero_decimal_currency_and_budget_exceeded_is_flagged_not_hidden()
    {
        var r = Request("JP", "JPY", [Cost("MEDIA", 180_000, "JPY"), Cost("COORDINATION", 45_001, "JPY")],
            marginBp: 1_800, tax: new TaxBasis("JP", 1_000, "fictional-tax-ref", true), budget: 250_000);
        var c = CustomQuoteCalculator.Compute(r);
        Assert.Equal(QuoteComputationStatus.Ready, c.Status);
        Assert.Equal(225_001, c.SubtotalMinor);
        Assert.Equal(40_500, c.MarginMinor);           // 40,500.18
        Assert.Equal(26_550, c.TaxMinor);              // 10% of 265,501 = 26,550.1
        Assert.Equal(292_051, c.TotalMinor);
        Assert.Equal(BudgetFit.ExceedsBudget, c.BudgetFit);
        Assert.Equal("292051 JPY", Iso4217.Format(c.TotalMinor!.Value, "JPY"));
    }

    // Market 3 (fictional assumptions): three-decimal currency, verified tax exemption (0 bp), no budget given.
    [Fact]
    public void Fictional_market_KW_three_decimal_currency_with_verified_zero_tax()
    {
        var r = Request("KW", "KWD", [Cost("PRODUCTION", 95_250, "KWD"), Cost("THIRD_PARTY", 4_750, "KWD")],
            marginBp: 3_000, tax: new TaxBasis("KW", 0, "fictional-exemption-ref", true));
        var c = CustomQuoteCalculator.Compute(r);
        Assert.Equal(QuoteComputationStatus.Ready, c.Status);
        Assert.Equal(100_000, c.SubtotalMinor);
        Assert.Equal(30_000, c.MarginMinor);
        Assert.Equal(0, c.TaxMinor);
        Assert.Equal(130_000, c.TotalMinor);
        Assert.Equal(BudgetFit.NotProvided, c.BudgetFit);
        Assert.Equal("130.000 KWD", Iso4217.Format(130_000, "KWD"));
        Assert.Equal("23500.50 PHP", Iso4217.Format(2_350_050, "PHP"));
    }

    [Fact]
    public void Missing_or_unverified_evidence_requests_information_and_never_invents_an_amount()
    {
        var r = Request("CO", "COP", [Cost("PRODUCTION", 2_000_000_00, "COP", verified: false)],
            marginBp: 2_000, tax: null, market: EvidenceStatus.Unverified);
        var c = CustomQuoteCalculator.Compute(r);
        Assert.Equal(QuoteComputationStatus.InformationRequired, c.Status);
        Assert.Contains("VERIFIED_MARKET_EVIDENCE_REQUIRED", c.Missing);
        Assert.Contains("VERIFIED_COST_EVIDENCE_REQUIRED:0", c.Missing);
        Assert.Contains("TAX_BASIS_REQUIRED", c.Missing);
        Assert.Null(c.TotalMinor);
        Assert.Null(c.ExpiresAt);
        Assert.Throws<InvalidOperationException>(() => QuoteBinding.Issue(r));

        var none = CustomQuoteCalculator.Compute(Request("CO", "COP", [], 2_000, new TaxBasis("CO", 1_900, "ref", true),
            market: EvidenceStatus.Missing));
        Assert.Contains("MARKET_EVIDENCE_REQUIRED", none.Missing);
        Assert.Contains("SCOPE_COST_REQUIRED", none.Missing);
    }

    [Fact]
    public void No_exchange_rate_restatement_foreign_costs_and_unknown_currencies_are_refused()
    {
        var foreign = CustomQuoteCalculator.Compute(Request("PH", "PHP",
            [Cost("PRODUCTION", 100_000, "PHP"), Cost("MEDIA", 50_000, "USD")], 2_000, new TaxBasis("PH", 1_200, "ref", true)));
        Assert.Contains("LOCAL_CURRENCY_COST_REQUIRED:1", foreign.Missing);

        var mismatchedMarket = CustomQuoteCalculator.Compute(Request("PH", "USD",
            [Cost("PRODUCTION", 100_000, "USD")], 2_000, new TaxBasis("PH", 1_200, "ref", true), localCurrency: "PHP"));
        Assert.Contains("LOCAL_CURRENCY_REQUIRED", mismatchedMarket.Missing);

        var unknown = CustomQuoteCalculator.Compute(Request("XX", "XXX", [Cost("PRODUCTION", 1, "XXX")], 0,
            new TaxBasis("XX", 0, "ref", true)));
        Assert.Contains("SUPPORTED_CURRENCY_REQUIRED", unknown.Missing);
        Assert.False(Iso4217.TryExponent("usd", out _));
    }

    [Fact]
    public void Margin_is_a_staff_decision_with_no_floor_but_must_be_in_range()
    {
        var zero = CustomQuoteCalculator.Compute(Request("PH", "PHP", [Cost("PRODUCTION", 100_000, "PHP")], 0,
            new TaxBasis("PH", 0, "ref", true)));
        Assert.Equal(QuoteComputationStatus.Ready, zero.Status);
        Assert.Equal(100_000, zero.TotalMinor);
        var bad = CustomQuoteCalculator.Compute(Request("PH", "PHP", [Cost("PRODUCTION", 100_000, "PHP")], -1,
            new TaxBasis("PH", 0, "ref", true)));
        Assert.Contains("STAFF_MARGIN_DECISION_REQUIRED", bad.Missing);
    }

    private static QuoteOffer Offer(long amount = 292_051, string currency = "JPY", int version = 1) =>
        new(Guid.Parse("11111111-1111-4111-8111-111111111111"), version, Guid.Parse("22222222-2222-4222-8222-222222222222"),
            "FICTIONAL-ORDER-1", amount, currency, Issued, Issued.AddDays(14));

    [Fact]
    public void Binding_digest_is_stable_and_changes_with_every_bound_field()
    {
        var d = QuoteBinding.Digest(Offer(), Key);
        Assert.Equal(64, d.Length);
        Assert.Equal(d, QuoteBinding.Digest(Offer(), Key));
        Assert.NotEqual(d, QuoteBinding.Digest(Offer(amount: 292_050), Key));
        Assert.NotEqual(d, QuoteBinding.Digest(Offer(currency: "USD"), Key));
        Assert.NotEqual(d, QuoteBinding.Digest(Offer(version: 2), Key));
        Assert.NotEqual(d, QuoteBinding.Digest(Offer() with { AdvertiserId = Guid.NewGuid() }, Key));
        Assert.NotEqual(d, QuoteBinding.Digest(Offer() with { ExpiresAt = Issued.AddDays(15) }, Key));
        Assert.NotEqual(d, QuoteBinding.Digest(Offer(), Enumerable.Repeat((byte)7, 32).ToArray()));
        Assert.Throws<ArgumentException>(() => QuoteBinding.Digest(Offer(), new byte[16]));
    }

    [Fact]
    public void Acceptance_requires_current_unexpired_untampered_offer_for_its_own_customer_once()
    {
        var o = Offer(); var d = QuoteBinding.Digest(o, Key); var now = Issued.AddDays(1);
        Assert.Equal(AcceptanceOutcome.Accepted, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, d, now, "k1", null));
        Assert.Equal(AcceptanceOutcome.Replayed, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, d, now, "k1", "k1"));
        Assert.Equal(AcceptanceOutcome.AlreadyAccepted, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, d, now, "k2", "k1"));
        Assert.Equal(AcceptanceOutcome.Expired, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, d, o.ExpiresAt, "k1", null));
        Assert.Equal(AcceptanceOutcome.NotCurrentVersion, QuoteAcceptance.Evaluate(o, Key, 2, o.AdvertiserId, d, now, "k1", null));
        Assert.Equal(AcceptanceOutcome.WrongCustomer, QuoteAcceptance.Evaluate(o, Key, 1, Guid.NewGuid(), d, now, "k1", null));
        var tampered = QuoteBinding.Digest(o with { AmountMinor = 1 }, Key);
        Assert.Equal(AcceptanceOutcome.Tampered, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, tampered, now, "k1", null));
        Assert.Equal(AcceptanceOutcome.Tampered, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, null, now, "k1", null));
        Assert.Equal(AcceptanceOutcome.InvalidRequest, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, d, now, " ", null));
    }

    [Fact]
    public void Replays_are_checked_for_identity_and_integrity_first_and_survive_expiry_only_for_the_same_key()
    {
        var o = Offer(); var d = QuoteBinding.Digest(o, Key); var afterExpiry = o.ExpiresAt.AddDays(1);
        // A foreign or tampered request never learns that an acceptance exists.
        Assert.Equal(AcceptanceOutcome.WrongCustomer, QuoteAcceptance.Evaluate(o, Key, 1, Guid.NewGuid(), d, Issued, "k1", "k1"));
        Assert.Equal(AcceptanceOutcome.Tampered, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId,
            QuoteBinding.Digest(o with { CurrencyCode = "USD" }, Key), Issued, "k1", "k1"));
        Assert.Equal(AcceptanceOutcome.InvalidRequest, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, d, Issued, "", "k1"));
        // The legitimate customer's same-key retry after expiry is still a replay; a new key is not.
        Assert.Equal(AcceptanceOutcome.Replayed, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, d, afterExpiry, "k1", "k1"));
        Assert.Equal(AcceptanceOutcome.AlreadyAccepted, QuoteAcceptance.Evaluate(o, Key, 1, o.AdvertiserId, d, afterExpiry, "k9", "k1"));
    }

    private const string PaymentRef = "cs_fictional_checkout_1";
    private static readonly DateTimeOffset Accepted = Issued.AddDays(1);

    private static ProviderReceipt Receipt(QuoteOffer o, string? digest = null, long? amount = null, string currency = "jpy",
        string status = "paid", bool live = true, int? version = null, string id = "rcpt_fictional_1",
        string? paymentRef = PaymentRef, DateTimeOffset? paidAt = null, bool noPaidAt = false) =>
        new(id, status, live, amount ?? o.AmountMinor, currency, o.QuoteId.ToString("D"), version ?? o.VersionNumber,
            digest ?? QuoteBinding.Digest(o, Key), paymentRef, noPaidAt ? null : paidAt ?? Issued.AddDays(2));

    private static ReceiptOutcome M(QuoteOffer o, ProviderReceipt r, DateTimeOffset? accepted = null, string? expectedRef = PaymentRef,
        IReadOnlySet<string>? processed = null, bool alreadyPaid = false) =>
        QuoteReceiptMatcher.Match(o, Key, accepted ?? Accepted, expectedRef, r, processed ?? new HashSet<string>(), alreadyPaid, true);

    [Fact]
    public void Receipt_settles_only_an_exact_accepted_quote_once()
    {
        var o = Offer();
        Assert.Equal(ReceiptOutcome.Matched, M(o, Receipt(o)));
        Assert.Equal(ReceiptOutcome.AmountMismatch, M(o, Receipt(o, amount: o.AmountMinor - 1)));
        Assert.Equal(ReceiptOutcome.CurrencyMismatch, M(o, Receipt(o, currency: "usd")));
        Assert.Equal(ReceiptOutcome.DigestMismatch, M(o, Receipt(o, digest: QuoteBinding.Digest(o with { AmountMinor = 1 }, Key))));
        Assert.Equal(ReceiptOutcome.QuoteMismatch, M(o, Receipt(o, version: 2)));
        Assert.Equal(ReceiptOutcome.NotAccepted, QuoteReceiptMatcher.Match(o, Key, null, PaymentRef, Receipt(o), new HashSet<string>(), false, true));
        Assert.Equal(ReceiptOutcome.NotPaid, M(o, Receipt(o, status: "unpaid")));
        Assert.Equal(ReceiptOutcome.TestMode, M(o, Receipt(o, live: false)));
        Assert.Equal(ReceiptOutcome.Duplicate, M(o, Receipt(o), processed: new HashSet<string> { "rcpt_fictional_1" }));
        Assert.Equal(ReceiptOutcome.Duplicate, M(o, Receipt(o, id: "rcpt_fictional_2"), alreadyPaid: true));
    }

    [Fact]
    public void Settlement_time_and_provider_payment_identity_are_authoritative()
    {
        var o = Offer();
        // Checkout opened before expiry but actually paid after it must not settle.
        Assert.Equal(ReceiptOutcome.PaidAfterExpiry, M(o, Receipt(o, paidAt: o.ExpiresAt)));
        Assert.Equal(ReceiptOutcome.PaidAfterExpiry, M(o, Receipt(o, paidAt: o.ExpiresAt.AddHours(3))));
        Assert.Equal(ReceiptOutcome.PaidAtMissing, M(o, Receipt(o, noPaidAt: true)));
        Assert.Equal(ReceiptOutcome.PaidBeforeAcceptance, M(o, Receipt(o, paidAt: Accepted.AddSeconds(-1))));
        Assert.Equal(ReceiptOutcome.Matched, M(o, Receipt(o, paidAt: Accepted)));
        Assert.Equal(ReceiptOutcome.PaymentReferenceMismatch, M(o, Receipt(o, paymentRef: "cs_other_checkout")));
        Assert.Equal(ReceiptOutcome.PaymentReferenceMismatch, M(o, Receipt(o, paymentRef: null)));
        Assert.Equal(ReceiptOutcome.PaymentReferenceMismatch, M(o, Receipt(o), expectedRef: null));
    }

    [Fact]
    public void Binding_timestamps_are_normalized_to_whole_seconds_at_issuance_and_refused_otherwise()
    {
        var precise = new DateTimeOffset(2026, 12, 11, 8, 30, 15, 789, TimeSpan.FromHours(8));
        var r = Request("PH", "PHP", [Cost("PRODUCTION", 100_000, "PHP")], 1_000, new TaxBasis("PH", 1_200, "ref", true))
            with { IssuedAt = precise };
        var offer = QuoteBinding.Issue(r);
        Assert.Equal(precise.ToUnixTimeSeconds(), offer.IssuedAt.ToUnixTimeSeconds());
        Assert.Equal(0, offer.IssuedAt.Millisecond);
        Assert.Equal(offer.IssuedAt + TimeSpan.FromDays(14), offer.ExpiresAt);
        Assert.Equal(64, QuoteBinding.Digest(offer, Key).Length);
        Assert.Throws<ArgumentException>(() => QuoteBinding.Digest(offer with { IssuedAt = precise }, Key));
        Assert.Equal(123_200, offer.AmountMinor); // 100,000 + 10% margin (10,000) + 12% tax on 110,000 (13,200)
    }

    [Fact]
    public void All_seven_current_markets_have_iso_and_reviewed_provider_rules()
    {
        // PH, RO, ID, MY, CO, PA (USD), DO plus EUR for ES/PT/LT.
        foreach (var currency in new[] { "PHP", "RON", "IDR", "MYR", "COP", "USD", "DOP", "EUR" })
        {
            Assert.True(Iso4217.TryExponent(currency, out var e), currency);
            Assert.Equal(2, e);
            Assert.Contains(currency, StripeCurrencyRules.ConfiguredCurrencies);
            Assert.True(StripeCurrencyRules.TryProviderAmount(12_345, currency, out var amount, out var reason), currency + reason);
            Assert.Equal(12_345, amount);
        }
        Assert.Equal("1234.56 DOP", Iso4217.Format(123_456, "DOP"));
        // Provider maximum digits differ from ISO: IDR 12, COP 10, others 8.
        Assert.True(StripeCurrencyRules.TryProviderAmount(999_999_999_999, "IDR", out _, out _));
        Assert.False(StripeCurrencyRules.TryProviderAmount(9_999_999_999, "PHP", out _, out var phpReason));
        Assert.Equal("PROVIDER_MAXIMUM_EXCEEDED", phpReason);
        Assert.True(StripeCurrencyRules.TryProviderAmount(9_999_999_999, "COP", out _, out _));
        // ISO-valid but not reviewed for the provider (ISK/UGX need provider-specific two-decimal handling).
        Assert.False(StripeCurrencyRules.TryProviderAmount(500, "UGX", out _, out var ugx));
        Assert.Equal("PROVIDER_CURRENCY_NOT_CONFIGURED", ugx);
        Assert.False(StripeCurrencyRules.TryProviderAmount(500, "XXX", out _, out var unknown));
        Assert.Equal("UNSUPPORTED_CURRENCY", unknown);
    }

    [Fact]
    public void Reports_group_by_currency_and_never_sum_across_currencies()
    {
        var totals = CommercialReporting.GroupByCurrency([("PHP", 2_350_050L), ("JPY", 292_051L), ("PHP", 100_000L), ("KWD", 130_000L)]);
        Assert.Equal(new[] { "JPY", "KWD", "PHP" }, totals.Select(t => t.CurrencyCode).ToArray());
        Assert.Equal(2_450_050, totals.Single(t => t.CurrencyCode == "PHP").AmountMinor);
        Assert.Equal(2, totals.Single(t => t.CurrencyCode == "PHP").Count);
        Assert.DoesNotContain(typeof(CurrencyTotal).GetProperties(), p => p.Name.Contains("Grand", StringComparison.OrdinalIgnoreCase));
    }
}
