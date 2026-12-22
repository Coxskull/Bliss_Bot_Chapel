using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// Issue #891 stage 3: the composer derives every amount, currency, market, advertiser and approval from server records,
// reports missing evidence as information to request, and is default-off with issuance behind a second switch.
public sealed class CustomQuoteDeskTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 6, 0, 0, TimeSpan.Zero);

    internal static CustomQuoteDesk.DeskSnapshot Snapshot(Guid? quoteId = null, string status = "APPROVED", bool sameVersionApproval = true,
        Guid? advertiser = null, string marketCountry = "PH", string marketCurrency = "PHP", string versionCurrency = "PHP",
        string? profileVerification = "VERIFIED", bool evidenceCurrent = true, decimal amount = 10000.00m,
        string plan = "1111111111111111111111111111111111111111111111111111111111111111", int profileVersion = 3,
        string[]? eligibilityFailures = null, string approvalSource = StaffPlacementQuoteController.ReviewSource,
        string reviewer = "reviewer-subject", string requestedBy = "author-subject")
    {
        var version = Guid.Parse("11111111-1111-4111-8111-111111111111");
        return new CustomQuoteDesk.DeskSnapshot(quoteId ?? Guid.Parse("22222222-2222-4222-8222-222222222222"), status,
            StaffPlacementQuoteController.Source, version, versionCurrency, "author-subject",
            Guid.Parse("33333333-3333-4333-8333-333333333333"), "APPROVED", sameVersionApproval ? version : Guid.NewGuid(),
            approvalSource, reviewer, requestedBy,
            advertiser ?? Guid.Parse("44444444-4444-4444-8444-444444444444"), "PH",
            Guid.Parse("55555555-5555-4555-8555-555555555555"), marketCountry, marketCurrency, true,
            profileVerification is null ? null : Guid.Parse("66666666-6666-4666-8666-666666666666"), profileVerification,
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), profileVerification is null ? null : profileVersion,
            [new CustomQuoteDesk.DeskLine(Guid.Parse("77777777-7777-4777-8777-777777777777"), Guid.Parse("88888888-8888-4888-8888-888888888888"),
                "Creator placement", amount, versionCurrency, evidenceCurrent, plan)],
            eligibilityFailures ?? []);
    }

    internal static CustomQuoteDesk.DeskInput Input(int margin = 2000, bool taxVerified = true, int days = 14) =>
        new(margin, "PH", 1200, "BIR VAT 12% (staff-verified reference)", taxVerified, days);

    [Fact]
    public void Desk_and_issuance_are_off_unless_both_switches_are_set()
    {
        IConfiguration Config(params (string, string)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();
        Assert.False(CustomQuoteDesk.DeskEnabled(Config()));
        Assert.False(CustomQuoteDesk.IssuanceEnabled(Config()));
        Assert.False(CustomQuoteDesk.IssuanceEnabled(Config((CustomQuoteDesk.IssuanceEnabledKey, "true"))));
        Assert.True(CustomQuoteDesk.DeskEnabled(Config((CustomQuoteDesk.EnabledKey, "true"))));
        Assert.False(CustomQuoteDesk.IssuanceEnabled(Config((CustomQuoteDesk.EnabledKey, "true"))));
        Assert.True(CustomQuoteDesk.IssuanceEnabled(Config((CustomQuoteDesk.EnabledKey, "true"), (CustomQuoteDesk.IssuanceEnabledKey, "true"))));

        Assert.Null(CustomQuoteDesk.BindingKey(Config()));
        Assert.Null(CustomQuoteDesk.BindingKey(Config((CustomQuoteDesk.BindingKeySetting, "not base64!"))));
        Assert.Null(CustomQuoteDesk.BindingKey(Config((CustomQuoteDesk.BindingKeySetting, Convert.ToBase64String(new byte[31])))));
        Assert.Equal(32, CustomQuoteDesk.BindingKey(Config((CustomQuoteDesk.BindingKeySetting, Convert.ToBase64String(new byte[32]))))!.Length);
    }

    [Theory]
    [InlineData("1234.50", "PHP", true, 123450)]
    [InlineData("1234.505", "PHP", false, 0)]
    [InlineData("1500", "JPY", true, 1500)]
    [InlineData("1500.5", "JPY", false, 0)]
    [InlineData("1.234", "KWD", true, 1234)]
    [InlineData("10.00", "XXX", false, 0)]
    [InlineData("0", "PHP", false, 0)]
    [InlineData("-5", "PHP", false, 0)]
    public void Stored_amounts_convert_to_minor_units_exactly_or_not_at_all(string amount, string currency, bool ok, long minor)
    {
        Assert.Equal(ok, CustomQuoteDesk.TryMinorUnits(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), currency, out var result));
        Assert.Equal(minor, result);
    }

    [Fact]
    public void Approved_verified_placement_composes_a_country_native_offer()
    {
        var c = CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now);
        Assert.Empty(c.Missing);
        Assert.NotNull(c.Request);
        Assert.Equal((1_000_000L, 200_000L, 144_000L, 1_344_000L), (c.Computation!.SubtotalMinor!.Value, c.Computation.MarginMinor!.Value,
            c.Computation.TaxMinor!.Value, c.Computation.TotalMinor!.Value));
        Assert.Equal("PHP", c.Request!.CurrencyCode);
        Assert.Equal("AQ-222222222222-V1", c.Request.OrderReference);
        Assert.Equal(Now.AddDays(14), c.Computation.ExpiresAt);
        Assert.Matches("^[0-9a-f]{64}$", c.PreviewSha256);
        Assert.Contains("rate-recommendation:88888888-8888-4888-8888-888888888888", c.Request.Costs.Single().EvidenceReference);
        Assert.Contains("\"PROVENANCE\"", c.CostEvidenceJson);
    }

    [Fact]
    public void Missing_or_unverified_evidence_becomes_information_to_request()
    {
        string[] Missing(CustomQuoteDesk.DeskSnapshot s, CustomQuoteDesk.DeskInput? i = null) =>
            CustomQuoteDesk.Compose(s, i ?? Input(), 1, Now).Missing.ToArray();
        Assert.Contains("APPROVED_PLACEMENT_QUOTE_REQUIRED", Missing(Snapshot(status: "DRAFT")));
        Assert.Contains("APPROVED_PLACEMENT_QUOTE_REQUIRED", Missing(Snapshot(sameVersionApproval: false)));
        Assert.Contains("ADVERTISER_IDENTITY_REQUIRED", Missing(Snapshot(advertiser: Guid.Empty)));
        // A generic (non placement-desk) approval, or a same-person approval, never composes.
        Assert.Contains("PLACEMENT_APPROVAL_SOURCE_REQUIRED", Missing(Snapshot(approvalSource: "BLISS_GENERIC_APPROVAL")));
        Assert.Contains("INDEPENDENT_REVIEWER_REQUIRED", Missing(Snapshot(reviewer: "author-subject")));
        Assert.Contains("INDEPENDENT_REVIEWER_REQUIRED", Missing(Snapshot(reviewer: "requester-subject", requestedBy: "requester-subject")));
        Assert.Contains("INDEPENDENT_REVIEWER_REQUIRED", Missing(Snapshot(reviewer: " ")));
        Assert.Null(CustomQuoteDesk.Compose(Snapshot(approvalSource: "BLISS_GENERIC_APPROVAL", reviewer: "author-subject"), Input(), 1, Now).Request);
        Assert.Contains("MARKET_COUNTRY_MISMATCH", Missing(Snapshot(marketCountry: "RO", marketCurrency: "RON", versionCurrency: "RON")));
        Assert.Contains("MARKET_EVIDENCE_REQUIRED", Missing(Snapshot(profileVerification: null)));
        Assert.Contains("VERIFIED_MARKET_EVIDENCE_REQUIRED", Missing(Snapshot(profileVerification: "ESTIMATED")));
        Assert.Contains("LOCAL_CURRENCY_REQUIRED", Missing(Snapshot(versionCurrency: "USD")));
        Assert.Contains("VERIFIED_COST_EVIDENCE_REQUIRED:0", Missing(Snapshot(evidenceCurrent: false)));
        Assert.Contains("COST_AMOUNT_NOT_EXACT_MINOR_UNITS:0", Missing(Snapshot(amount: 10.005m)));
        Assert.Contains("TAX_BASIS_STAFF_VERIFICATION_REQUIRED", Missing(Snapshot(), Input(taxVerified: false)));
        foreach (var failure in new[] { "PLACEMENT_SINGLE_LINE_REQUIRED", "CURRENT_APPROVED_MATCH_REQUIRED", "PLAN_EVIDENCE_CHANGED",
                     "OPPORTUNITY_MARKET_REQUIRED", "INVENTORY_UNAVAILABLE", "QUOTED_AMOUNT_NOT_RECOMMENDATION" })
            Assert.Contains("CURRENT_PLACEMENT_ELIGIBILITY_REQUIRED:" + failure, Missing(Snapshot(eligibilityFailures: [failure])));
        Assert.Contains("VALIDITY_PERIOD_REQUIRED", Missing(Snapshot(), Input(days: 31)));
        Assert.Contains("STAFF_MARGIN_DECISION_REQUIRED", Missing(Snapshot(), Input(margin: 10_001)));
        Assert.Null(CustomQuoteDesk.Compose(Snapshot(status: "DRAFT"), Input(), 1, Now).Request);
    }

    [Fact]
    public void Preview_digest_binds_the_reviewed_terms_but_not_the_clock()
    {
        var a = CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now).PreviewSha256;
        Assert.Equal(a, CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now.AddMinutes(7)).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(), Input(margin: 2100), 1, Now).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(), Input(days: 15), 1, Now).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(), Input(), 2, Now).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(amount: 10000.01m), Input(), 1, Now).PreviewSha256);
        // Mutable evidence: a changed recommendation (plan digest) or a new market profile version changes the preview.
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(plan: new string('2', 64)), Input(), 1, Now).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(profileVersion: 4), Input(), 1, Now).PreviewSha256);
    }

    [Fact]
    public void Input_digest_is_stored_with_the_offer_and_tracks_every_typed_field()
    {
        var quote = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var a = CustomQuoteDesk.InputSha256(quote, Input());
        Assert.Equal(a, CustomQuoteDesk.InputSha256(quote, Input()));
        Assert.NotEqual(a, CustomQuoteDesk.InputSha256(quote, Input(margin: 2001)));
        Assert.NotEqual(a, CustomQuoteDesk.InputSha256(quote, Input(days: 13)));
        Assert.NotEqual(a, CustomQuoteDesk.InputSha256(quote, Input(taxVerified: false)));
        Assert.NotEqual(a, CustomQuoteDesk.InputSha256(Guid.NewGuid(), Input()));
        Assert.Contains("\"inputSha256\":\"" + a + "\"", CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now).CostEvidenceJson);
    }

    [Fact]
    public void Requests_carry_no_client_amount_currency_identity_or_timestamp()
    {
        foreach (var type in new[] { typeof(StaffCustomQuoteDeskController.PreviewRequest), typeof(StaffCustomQuoteDeskController.IssueRequest) })
        {
            var names = type.GetProperties().Select(p => p.Name).ToArray();
            Assert.DoesNotContain(names, n => n.Contains("Amount") || n.Contains("Minor") || n.Contains("Price") || n.Contains("Currency")
                || n.Contains("Advertiser") || n.Contains("Market") || n.EndsWith("At", StringComparison.Ordinal) || n.Contains("Budget"));
        }
    }

    // ---- Stage 3b: evidence-backed extra costs and the customer's stated budget ----

    private static readonly Guid Benchmark = Guid.Parse("99999999-9999-4999-8999-999999999999");

    private static CustomQuoteDesk.BenchmarkEvidence Evidence(string verification = "VERIFIED", bool approved = true, string currency = "PHP",
        Guid? market = null, decimal? value = 5000m, int ageDays = 30) =>
        new(Benchmark, market ?? Guid.Parse("55555555-5555-4555-8555-555555555555"), currency, value, 4000m, 6000m, verification, approved,
            Now.UtcDateTime.AddDays(-ageDays), "video_production_day_rate", Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));

    private static CustomQuoteDesk.DeskInput WithExtras(int quantity = 2, string kind = "PRODUCTION", Guid? benchmark = null) =>
        Input() with { ExtraCosts = [new CustomQuoteDesk.ExtraCostInput(kind, "Two production days", benchmark ?? Benchmark, quantity)] };

    private static CustomQuoteDesk.CustomerBudget Budget(decimal amount, string currency = "PHP") =>
        new(Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), amount, currency, "Customer brief submitted 2026-12-10");

    [Fact]
    public void Extra_cost_lines_carry_no_client_amount_currency_or_budget()
    {
        var names = typeof(CustomQuoteDesk.ExtraCostInput).GetProperties().Select(p => p.Name).ToArray();
        Assert.DoesNotContain(names, n => n.Contains("Amount") || n.Contains("Minor") || n.Contains("Price") || n.Contains("Currency")
            || n.Contains("Market") || n.Contains("Budget") || n.EndsWith("At", StringComparison.Ordinal));
        Assert.DoesNotContain(typeof(CustomQuoteDesk.DeskInput).GetProperties(), p => p.Name.Contains("Budget"));
    }

    [Fact]
    public void Without_extras_every_digest_and_the_terms_are_unchanged()
    {
        var snapshot = Snapshot();
        var plain = CustomQuoteDesk.Compose(snapshot, Input(), 1, Now);
        var emptyExtras = CustomQuoteDesk.Compose(snapshot with { Benchmarks = [Evidence()] }, Input() with { ExtraCosts = [] }, 1, Now);
        Assert.Equal(plain.PreviewSha256, emptyExtras.PreviewSha256);
        Assert.Equal(plain.TermsSha256, emptyExtras.TermsSha256);
        Assert.Equal(CustomQuoteDesk.InputSha256(snapshot.QuoteId, Input()), CustomQuoteDesk.InputSha256(snapshot.QuoteId, Input() with { ExtraCosts = [] }));
        Assert.Contains("\"scope\":\"SINGLE_PLACEMENT_ONLY\"", plain.TermsJson);
        Assert.Equal("NOT_EVALUATED", CustomQuoteDesk.BudgetFitCode(plain, snapshot));
    }

    [Fact]
    public void Extra_costs_are_priced_at_the_verified_local_benchmark_value_and_compose_into_the_terms()
    {
        var snapshot = Snapshot() with { Benchmarks = [Evidence()] };
        var c = CustomQuoteDesk.Compose(snapshot, WithExtras(), 1, Now);
        Assert.Empty(c.Missing);
        Assert.Equal(1_000_000 + 2 * 500_000, c.Computation!.SubtotalMinor);                 // placement + 2 x 5,000.00 PHP
        Assert.Equal(400_000, c.Computation.MarginMinor);                                     // 20%
        Assert.Equal(288_000, c.Computation.TaxMinor);                                        // 12% of 2,400,000
        Assert.Equal(2_688_000, c.Computation.TotalMinor);
        Assert.Contains("\"scope\":\"PLACEMENT_AND_SERVICES\"", c.TermsJson);
        Assert.Contains("\"kind\":\"PRODUCTION\",\"description\":\"Two production days\"", c.TermsJson);
        Assert.Contains("\"benchmarkObservationId\":\"" + Benchmark.ToString("D") + "\"", c.CostEvidenceJson);
        Assert.NotEqual(CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now).PreviewSha256, c.PreviewSha256);
        Assert.NotEqual(CustomQuoteDesk.InputSha256(snapshot.QuoteId, Input()), CustomQuoteDesk.InputSha256(snapshot.QuoteId, WithExtras()));
        Assert.NotEqual(CustomQuoteDesk.InputSha256(snapshot.QuoteId, WithExtras(quantity: 2)), CustomQuoteDesk.InputSha256(snapshot.QuoteId, WithExtras(quantity: 3)));
    }

    [Theory]
    [InlineData("RANGE_ONLY")]
    [InlineData("UNVERIFIED")]
    [InlineData("SOURCE_NOT_APPROVED")]
    [InlineData("OTHER_MARKET")]
    [InlineData("OTHER_CURRENCY")]
    [InlineData("STALE")]
    [InlineData("FUTURE")]
    [InlineData("UNKNOWN_BENCHMARK")]
    [InlineData("BAD_KIND")]
    [InlineData("ZERO_QUANTITY")]
    [InlineData("FRACTIONAL_MINOR")]
    public void An_extra_cost_without_qualifying_evidence_leaves_the_whole_quote_unpriced(string variant)
    {
        var (evidence, input, code) = variant switch
        {
            "RANGE_ONLY" => (Evidence(value: null), WithExtras(), "EXTRA_COST_POINT_VALUE_REQUIRED:0"),
            "UNVERIFIED" => (Evidence(verification: "UNVERIFIED"), WithExtras(), "EXTRA_COST_VERIFIED_EVIDENCE_REQUIRED:0"),
            "SOURCE_NOT_APPROVED" => (Evidence(approved: false), WithExtras(), "EXTRA_COST_VERIFIED_EVIDENCE_REQUIRED:0"),
            "OTHER_MARKET" => (Evidence(market: Guid.NewGuid()), WithExtras(), "EXTRA_COST_MARKET_MISMATCH:0"),
            "OTHER_CURRENCY" => (Evidence(currency: "USD"), WithExtras(), "EXTRA_COST_LOCAL_CURRENCY_REQUIRED:0"),
            "STALE" => (Evidence(ageDays: 400), WithExtras(), "EXTRA_COST_EVIDENCE_STALE:0"),
            "FUTURE" => (Evidence(ageDays: -1), WithExtras(), "EXTRA_COST_EVIDENCE_STALE:0"),
            "UNKNOWN_BENCHMARK" => (Evidence(), WithExtras(benchmark: Guid.NewGuid()), "EXTRA_COST_EVIDENCE_REQUIRED:0"),
            "BAD_KIND" => (Evidence(), WithExtras(kind: "CREATOR_PLACEMENT"), "EXTRA_COST_KIND_REQUIRED:0"),
            "ZERO_QUANTITY" => (Evidence(), WithExtras(quantity: 0), "EXTRA_COST_QUANTITY_REQUIRED:0"),
            _ => (Evidence(value: 5000.005m), WithExtras(), "COST_AMOUNT_NOT_EXACT_MINOR_UNITS:extra:0"),
        };
        var c = CustomQuoteDesk.Compose(Snapshot() with { Benchmarks = [evidence] }, input, 1, Now);
        Assert.Contains(code, c.Missing);
        Assert.Null(c.Request);
        // Never a partial total that silently leaves the requested cost out.
        Assert.Equal(QuoteComputationStatus.InformationRequired, c.Computation!.Status);
        Assert.Null(c.Computation.SubtotalMinor);
        Assert.Null(c.Computation.TotalMinor);
    }

    [Fact]
    public void The_customer_budget_record_is_evaluated_in_the_quote_currency_and_bound_to_the_preview()
    {
        var snapshot = Snapshot() with { Benchmarks = [Evidence()] };
        var within = CustomQuoteDesk.Compose(snapshot with { Budget = Budget(30000m) }, WithExtras(), 1, Now);
        var exceeds = CustomQuoteDesk.Compose(snapshot with { Budget = Budget(20000m) }, WithExtras(), 1, Now);
        var none = CustomQuoteDesk.Compose(snapshot, WithExtras(), 1, Now);
        Assert.Empty(within.Missing);
        Assert.Equal("WITHIN_BUDGET", CustomQuoteDesk.BudgetFitCode(within, snapshot with { Budget = Budget(30000m) }));
        Assert.Equal("EXCEEDS_BUDGET", CustomQuoteDesk.BudgetFitCode(exceeds, snapshot with { Budget = Budget(20000m) }));
        Assert.Equal(within.Computation!.TotalMinor, exceeds.Computation!.TotalMinor);    // a budget never changes the price
        Assert.Equal(none.TermsSha256, within.TermsSha256);                               // nor the customer terms
        Assert.NotEqual(none.PreviewSha256, within.PreviewSha256);
        Assert.NotEqual(within.PreviewSha256, exceeds.PreviewSha256);
        Assert.Contains("\"kind\":\"CUSTOMER_BUDGET\"", within.CostEvidenceJson);
        Assert.Contains("CUSTOMER_BUDGET_CURRENCY_MISMATCH", CustomQuoteDesk.Compose(snapshot with { Budget = Budget(500m, "USD") }, WithExtras(), 1, Now).Missing);
        Assert.Contains("CUSTOMER_BUDGET_INVALID", CustomQuoteDesk.Compose(snapshot with { Budget = Budget(0m) }, WithExtras(), 1, Now).Missing);
        Assert.Contains("CUSTOMER_BUDGET_INVALID", CustomQuoteDesk.Compose(snapshot with { Budget = Budget(100.001m) }, WithExtras(), 1, Now).Missing);
    }

    [Fact]
    public void Staff_review_terms_are_the_exact_stored_document_bound_by_the_preview()
    {
        var c = CustomQuoteDesk.Compose(Snapshot() with { Benchmarks = [Evidence()] }, WithExtras(), 1, Now);
        Assert.Empty(c.Missing);
        Assert.Equal(c.TermsSha256, ControlledAiService.Hash(c.TermsJson));
        Assert.Contains("\"termsSha256\":\"" + c.TermsSha256 + "\"", c.CostEvidenceJson);              // stored with the offer
        var otherTerms = CustomQuoteDesk.Compose(Snapshot() with { Benchmarks = [Evidence()] }, WithExtras(quantity: 3), 1, Now);
        Assert.NotEqual(c.TermsSha256, otherTerms.TermsSha256);
        Assert.NotEqual(c.PreviewSha256, otherTerms.PreviewSha256);                                         // preview binds the terms
    }

    // ---- Commission policy mode (illustrative test bounds, not business configuration) ----

    private static readonly CommissionPolicy TestPolicy = new(1800, 2700);

    private static CustomQuoteDesk.DeskInput Commissioned(int? rate = 2200, int margin = 0) =>
        Input(margin) with { CommissionBasisPoints = rate };

    [Fact]
    public void Commission_policy_is_read_only_from_configuration_and_must_be_valid()
    {
        IConfiguration Config(params (string, string)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();
        Assert.Null(CustomQuoteDesk.Commission(Config()));
        Assert.Null(CustomQuoteDesk.Commission(Config((CustomQuoteDesk.CommissionMinimumKey, "1800"))));
        Assert.Null(CustomQuoteDesk.Commission(Config((CustomQuoteDesk.CommissionMinimumKey, "2700"), (CustomQuoteDesk.CommissionMaximumKey, "1800"))));
        Assert.Null(CustomQuoteDesk.Commission(Config((CustomQuoteDesk.CommissionMinimumKey, "1800"), (CustomQuoteDesk.CommissionMaximumKey, "10000"))));
        Assert.Equal(TestPolicy, CustomQuoteDesk.Commission(Config((CustomQuoteDesk.CommissionMinimumKey, "1800"), (CustomQuoteDesk.CommissionMaximumKey, "2700"))));
    }

    [Fact]
    public void Commission_mode_prices_each_placement_at_the_minimum_exact_split_that_pays_the_creator_floor()
    {
        var c = CustomQuoteDesk.Compose(Snapshot(), Commissioned(), 1, Now, TestPolicy);
        Assert.Empty(c.Missing);
        var split = Assert.Single(c.CommissionSplits!);
        const long floor = 1_000_000;                                                     // the approved creator rate, 10,000.00 PHP
        Assert.True(split.CreatorMinor >= floor);
        Assert.Equal(split.PlacementMinor, split.AlphaMinor + split.CreatorMinor);
        Assert.InRange(10_000 * split.AlphaMinor, 1800 * split.PlacementMinor, 2700 * split.PlacementMinor);
        Assert.False(PlacementSettlement.Settle(split.PlacementMinor - 1, 2200, floor, TestPolicy).Feasible);   // minimal
        Assert.Equal(split.PlacementMinor, c.Computation!.SubtotalMinor);               // the price is the placement amount
        Assert.Equal(0, c.Computation.MarginMinor);                                       // no cost-plus markup
        Assert.Contains("\"creatorFloorMinor\":1000000", c.CostEvidenceJson);
        Assert.Contains("\"alphaMinor\":" + split.AlphaMinor, c.CostEvidenceJson);
    }

    [Fact]
    public void Commission_mode_passes_extra_costs_through_at_evidence_cost_without_markup()
    {
        var snapshot = Snapshot() with { Benchmarks = [Evidence()] };
        var c = CustomQuoteDesk.Compose(snapshot, WithExtras() with { MarginBasisPoints = 0, CommissionBasisPoints = 2200 }, 1, Now, TestPolicy);
        Assert.Empty(c.Missing);
        var split = Assert.Single(c.CommissionSplits!);
        Assert.Equal(split.PlacementMinor + 2 * 500_000, c.Computation!.SubtotalMinor);  // production 2 x 5,000.00 at cost
        Assert.Equal(0, c.Computation.MarginMinor);
    }

    [Theory]
    [InlineData(null, 0, "COMMISSION_RATE_REQUIRED")]
    [InlineData(1799, 0, "COMMISSION_RATE_REQUIRED")]
    [InlineData(2701, 0, "COMMISSION_RATE_REQUIRED")]
    [InlineData(2200, 2000, "MARGIN_NOT_PERMITTED_UNDER_COMMISSION_POLICY")]
    public void Commission_mode_refuses_rates_outside_the_policy_and_any_cost_plus_margin(int? rate, int margin, string code)
    {
        var c = CustomQuoteDesk.Compose(Snapshot(), Commissioned(rate, margin), 1, Now, TestPolicy);
        Assert.Contains(code, c.Missing);
        Assert.Null(c.Request);
        if (code == "COMMISSION_RATE_REQUIRED") Assert.Null(c.Computation!.TotalMinor);   // never a partial, unpriced-placement total
    }

    [Fact]
    public void Without_a_policy_the_legacy_composition_and_digests_are_unchanged_and_a_rate_is_refused()
    {
        var legacy = CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now);
        var explicitNull = CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now, null);
        Assert.Equal(legacy.PreviewSha256, explicitNull.PreviewSha256);
        Assert.Null(legacy.CommissionSplits);
        Assert.Equal(CustomQuoteDesk.InputSha256(Snapshot().QuoteId, Input()), CustomQuoteDesk.InputSha256(Snapshot().QuoteId, Input() with { CommissionBasisPoints = null }));
        Assert.Contains("COMMISSION_POLICY_NOT_CONFIGURED", CustomQuoteDesk.Compose(Snapshot(), Input() with { CommissionBasisPoints = 2200 }, 1, Now).Missing);
    }

    [Fact]
    public void The_commission_rate_policy_and_exact_splits_are_bound_to_the_preview_and_input_digests()
    {
        var a = CustomQuoteDesk.Compose(Snapshot(), Commissioned(2200), 1, Now, TestPolicy);
        var b = CustomQuoteDesk.Compose(Snapshot(), Commissioned(2400), 1, Now, TestPolicy);
        Assert.NotEqual(a.PreviewSha256, b.PreviewSha256);
        Assert.NotEqual(a.Computation!.TotalMinor, b.Computation!.TotalMinor);
        Assert.NotEqual(CustomQuoteDesk.InputSha256(Snapshot().QuoteId, Commissioned(2200)), CustomQuoteDesk.InputSha256(Snapshot().QuoteId, Commissioned(2400)));
        Assert.NotEqual(CustomQuoteDesk.Compose(Snapshot(), Input(0), 1, Now).PreviewSha256, a.PreviewSha256);
        var otherPolicy = CustomQuoteDesk.Compose(Snapshot(), Commissioned(2200), 1, Now, new CommissionPolicy(1800, 2600));
        Assert.NotEqual(a.PreviewSha256, otherPolicy.PreviewSha256);                       // the policy itself is bound
    }

    [Fact]
    public void Owner_policy_configuration_and_actual_composer_preserve_the_creator_floor_and_pass_through_costs()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [CustomQuoteDesk.CommissionMinimumKey] = "2000",
            [CustomQuoteDesk.CommissionMaximumKey] = "2500"
        }).Build();
        var policy = CustomQuoteDesk.Commission(config);
        Assert.Equal(new CommissionPolicy(2000, 2500), policy);
        var snapshot = Snapshot() with { Benchmarks = [Evidence()] };
        foreach (var rate in new[] { 2000, 2250, 2500 })
        {
            var composed = CustomQuoteDesk.Compose(snapshot,
                WithExtras() with { MarginBasisPoints = 0, CommissionBasisPoints = rate }, 1, Now, policy);
            Assert.Empty(composed.Missing);
            Assert.NotNull(composed.Request);
            var split = Assert.Single(composed.CommissionSplits!);
            const long floor = 1_000_000;
            Assert.True(split.CreatorMinor >= floor);
            Assert.Equal(split.PlacementMinor, split.AlphaMinor + split.CreatorMinor);
            Assert.InRange(10_000 * split.AlphaMinor, 2000 * split.PlacementMinor, 2500 * split.PlacementMinor);
            Assert.False(PlacementSettlement.Settle(split.PlacementMinor - 1, rate, floor, policy!).Feasible);
            Assert.Equal(split.PlacementMinor + 2 * 500_000, composed.Computation!.SubtotalMinor);
            Assert.Equal(0, composed.Computation.MarginMinor);
        }
        foreach (var rate in new int?[] { null, 1999, 2501 })
        {
            var refused = CustomQuoteDesk.Compose(Snapshot(), Commissioned(rate), 1, Now, policy);
            Assert.Contains("COMMISSION_RATE_REQUIRED", refused.Missing);
            Assert.Null(refused.Request);
        }
        Assert.Null(CustomQuoteDesk.Commission(new ConfigurationBuilder().Build()));
    }
}
