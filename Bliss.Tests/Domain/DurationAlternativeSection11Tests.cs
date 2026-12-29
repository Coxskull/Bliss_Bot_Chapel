using Bliss.Domain.Commercial;
using Bliss.Domain.Economics;
using Xunit;

namespace Bliss.Tests.Domain;

// AGM-015 T03 section 11: native adaptation of the Factory SYNTHETIC_TEST_ONLY cases (bridge comment 7664427166).
// Every value here is a synthetic test input: no real rate, capacity, attention report or creator consent.
public sealed class DurationAlternativeSection11Tests
{
    // Flat CPM curve (elasticity 0): the per-impression reference value does not change with duration, so the reference
    // value of any duration at a 10000 reference placement is 10000 (Factory baseline curve30 = curve60 = 20).
    private static readonly ReferenceDurationCurve FlatCurve = new(20m, 20m);
    private static readonly CommissionPolicy Policy = new(2000, 2500);
    private const int Commission = 2000;
    private static readonly DurationAlternativeInput Baseline =
        new(60, 180, 300, "PHP", 10000, 10000, 8000, 500, 10500, 5000, Guid.Parse("00000000-0000-4000-8000-000000000011"));

    private static readonly AttentionExposureEvidence A03Attention =
        new(OfferedEquivalentImpressions: 100000, ReferenceAllInMinor: 10000, ReferenceEquivalentImpressions: 80000,
            EvidenceClass: DurationEvidenceClasses.SyntheticTestOnly);

    private static DurationAlternativeResult Evaluate(DurationAlternativeInput input, AttentionExposureEvidence? attention = null,
        string curveClass = DurationEvidenceClasses.SyntheticTestOnly) =>
        DurationAlternative.Evaluate(input, FlatCurve, Commission, Policy, attention, curveClass);

    private static void Near(decimal expected, decimal? actual) =>
        Assert.InRange(actual!.Value, expected - 0.000000001m, expected + 0.000000001m);

    [Fact]
    public void E01_E02_nominal_180s_and_300s_at_the_60s_price_are_two_thirds_and_four_fifths()
    {
        var e01 = Evaluate(Baseline);
        Assert.True(e01.Feasible);
        Near(2m / 3m, e01.NominalTimeDiscount);
        Assert.Equal(0m, e01.ReferenceValueDiscount);
        Assert.Equal(10500L, e01.AllInMinor);
        Assert.Equal(8000L, e01.Settlement!.CreatorMinor);
        Assert.Equal(60, e01.ReferenceSeconds);

        var e02 = Evaluate(Baseline with { OfferedSeconds = 300 });
        Assert.True(e02.Feasible);
        Assert.Equal(0.8m, e02.NominalTimeDiscount);
        Assert.Equal(10500L, e02.AllInMinor);
        Assert.Equal(10000L, e02.Settlement!.AlphaMinor + e02.Settlement.CreatorMinor);
    }

    [Fact]
    public void E10_E11_reference_discount_cap_is_exact_at_the_boundary()
    {
        var e10 = Evaluate(Baseline with { ApprovedPlacementMinor = 8000, CreatorFloorMinor = 6000, MaximumDiscountBasisPoints = 2000 });
        Assert.True(e10.Feasible);
        Assert.Equal(0.2m, e10.ReferenceValueDiscount);
        Near(11m / 15m, e10.NominalTimeDiscount);
        Assert.Equal(8500L, e10.AllInMinor);
        Assert.Equal(6400L, e10.Settlement!.CreatorMinor);

        Assert.Equal("REFERENCE_DISCOUNT_EXCEEDS_APPROVAL",
            Evaluate(Baseline with { ApprovedPlacementMinor = 7999, CreatorFloorMinor = 6000, MaximumDiscountBasisPoints = 2000 }).Reason);
    }

    [Theory]
    [InlineData("E03", "CREATOR_APPROVAL_REQUIRED")]
    [InlineData("E04", "INSUFFICIENT_TIME_INVENTORY")]
    [InlineData("E05", PlacementSettlement.CreatorBelowFloor)]
    [InlineData("E06", "OVER_CUSTOMER_BUDGET")]
    [InlineData("E07", "INVALID_DURATION_ALTERNATIVE")]
    [InlineData("E08", "INVALID_DURATION_ALTERNATIVE")]
    [InlineData("E09", "ALL_IN_AMOUNT_OUT_OF_RANGE")]
    [InlineData("E12", "INVALID_DURATION_ALTERNATIVE")]
    public void Existing_fail_closed_guards_are_unchanged_and_report_no_research_metric(string id, string reason)
    {
        var input = id switch
        {
            "E03" => Baseline with { CreatorApprovalId = Guid.Empty },
            "E04" => Baseline with { AvailableSeconds = 179 },
            "E05" => Baseline with { CreatorFloorMinor = 8001 },
            "E06" => Baseline with { BudgetMinor = 10499 },
            "E07" => Baseline with { ReferencePlacementMinor = 0 },
            "E08" => Baseline with { ApprovedPlacementMinor = 0 },
            "E09" => Baseline with { OtherCostsMinor = long.MaxValue },
            _ => Baseline with { Currency = "INVALID" },
        };
        var result = Evaluate(input, A03Attention);
        Assert.False(result.Feasible);
        Assert.Equal(reason, result.Reason);
        Assert.Null(result.NominalTimeDiscount);
        Assert.Null(result.ReferenceValueDiscount);
        Assert.Null(result.AttentionDiscount);
        Assert.Equal(AttentionDiscountStatuses.NotEvaluated, result.AttentionStatus);
        Assert.Null(result.Settlement);
    }

    [Fact]
    public void A03_attention_uses_all_in_aacpm_and_stays_distinct_from_reference_and_nominal()
    {
        var result = Evaluate(Baseline, A03Attention);
        Assert.True(result.Feasible);
        Assert.Equal(AttentionDiscountStatuses.Available, result.AttentionStatus);
        // all-in 10500 over 100000 attentive impressions vs reference all-in 10000 over 80000: 1 - 0.105/0.125 = 4/25.
        Assert.Equal(0.16m, result.AttentionDiscount);
        Assert.NotEqual(result.AttentionDiscount, result.NominalTimeDiscount);
        Assert.NotEqual(result.AttentionDiscount, result.ReferenceValueDiscount);
        // The placement-only amount (10000) would give 1 - 0.1/0.125 = 0.2; the all-in amount must be used.
        Assert.NotEqual(0.2m, result.AttentionDiscount);
    }

    [Theory]
    [InlineData("A04", null, 10000L, 80000L)]
    [InlineData("A05", 0L, 10000L, 80000L)]
    [InlineData("A06", 100000L, 10000L, 0L)]
    [InlineData("A12", 100000L, 0L, 80000L)]
    public void Missing_or_zero_attention_denominators_are_unavailable_never_zero_and_keep_other_metrics(
        string id, long? offeredImpressions, long? referenceAllIn, long? referenceImpressions)
    {
        var result = Evaluate(Baseline,
            new(offeredImpressions, referenceAllIn, referenceImpressions, DurationEvidenceClasses.SyntheticTestOnly));
        Assert.True(result.Feasible, id);
        Assert.Null(result.AttentionDiscount);
        Assert.Equal(AttentionDiscountStatuses.MissingOrZeroDenominator, result.AttentionStatus);
        Near(2m / 3m, result.NominalTimeDiscount);
        Assert.Equal(0m, result.ReferenceValueDiscount);
    }

    [Fact]
    public void No_attention_evidence_is_reported_as_unavailable_and_does_not_change_feasibility()
    {
        var result = Evaluate(Baseline);
        Assert.True(result.Feasible);
        Assert.Null(result.AttentionDiscount);
        Assert.Equal(AttentionDiscountStatuses.NoEvidence, result.AttentionStatus);
        Assert.Equal(DurationEvidenceClasses.Unknown, result.AttentionEvidenceClass);
    }

    [Fact]
    public void A07_attention_surcharge_is_reported_as_a_negative_discount_and_negative_counts_are_invalid()
    {
        var (discount, status) = DurationAlternative.AttentionDiscount(20000, A03Attention);
        Assert.Equal(AttentionDiscountStatuses.Available, status);
        Assert.Equal(-0.6m, discount);

        var invalid = DurationAlternative.AttentionDiscount(10500, A03Attention with { OfferedEquivalentImpressions = -1 });
        Assert.Null(invalid.Discount);
        Assert.Equal(AttentionDiscountStatuses.InvalidEvidence, invalid.Status);
    }

    [Theory]
    [InlineData(-10500L)]
    [InlineData(0L)]
    public void Attention_helper_rejects_a_zero_or_negative_offered_amount_instead_of_reporting_over_100_percent(long offered)
    {
        var (discount, status) = DurationAlternative.AttentionDiscount(offered, A03Attention);
        Assert.Null(discount);
        Assert.Equal(AttentionDiscountStatuses.InvalidOfferedAmount, status);
    }

    [Fact]
    public void Qualified_flag_is_a_caller_label_check_only_and_is_false_when_refused()
    {
        var qualifiedAttention = A03Attention with { EvidenceClass = DurationEvidenceClasses.QualifiedEmpirical };
        // Labels alone flip the flag even for these synthetic numbers: it inspects nothing, so it is label-only.
        Assert.True(Evaluate(Baseline, qualifiedAttention, DurationEvidenceClasses.QualifiedEmpirical).CallerLabelsAllQualifiedEmpirical);
        Assert.False(Evaluate(Baseline with { BudgetMinor = 10499 }, qualifiedAttention,
            DurationEvidenceClasses.QualifiedEmpirical).CallerLabelsAllQualifiedEmpirical);
        // Qualified curve with no attention evidence: only the inputs actually used are considered.
        Assert.True(Evaluate(Baseline, null, DurationEvidenceClasses.QualifiedEmpirical).CallerLabelsAllQualifiedEmpirical);
    }

    [Fact]
    public void Selector_skips_a_commission_infeasibility_hole_above_a_lower_floor_minimum()
    {
        var policy = new CommissionPolicy(2000, 2500);
        // Floor 0: the global floor minimum is 4, below the proposal 6. 6 and 7 have no integer commission in
        // [ceil(0.20P), floor(0.25P)]; 8 is the smallest accepted amount at or above the proposal.
        Assert.Equal(4L, PlacementSettlement.MinimumPlacement(0, 2000, policy).PlacementMinor);
        Assert.False(PlacementSettlement.Settle(6, 2000, 0, policy).Feasible);
        Assert.False(PlacementSettlement.Settle(7, 2000, 0, policy).Feasible);
        var selected = DurationAlternative.SelectMinimumPlacement(6, 0, 2000, policy);
        Assert.True(selected.Feasible);
        Assert.Equal(8L, selected.PlacementMinor);
        Assert.Equal(8L, selected.AlphaMinor + selected.CreatorMinor);
    }

    [Fact]
    public void Selector_returns_the_smallest_accepted_amount_at_or_above_every_proposal_in_a_sweep()
    {
        foreach (var policy in new[] { new CommissionPolicy(2000, 2500), new CommissionPolicy(2500, 2500), new CommissionPolicy(1500, 3000) })
        foreach (var b in new[] { policy.MinimumBasisPoints, policy.MaximumBasisPoints })
        foreach (var floor in new long[] { 0, 1, 7, 8000 })
        for (long proposed = 1; proposed <= 60; proposed++)
        {
            var selected = DurationAlternative.SelectMinimumPlacement(proposed, floor, b, policy);
            long? expected = null;
            for (var p = proposed; p <= proposed + 20000 && expected is null; p++)
                if (PlacementSettlement.Settle(p, b, floor, policy).Feasible) expected = p;
            Assert.True(expected is not null, $"oracle found none for {policy} b={b} F={floor} P={proposed}");
            Assert.True(selected.Feasible, $"{policy} b={b} F={floor} P={proposed}: {selected.Refusal}");
            Assert.Equal(expected, selected.PlacementMinor);
        }
    }

    [Fact]
    public void Evidence_classes_are_echoed_never_promoted_and_synthetic_inputs_do_not_support_an_empirical_claim()
    {
        var synthetic = Evaluate(Baseline, A03Attention);
        Assert.Equal(DurationEvidenceClasses.SyntheticTestOnly, synthetic.CurveEvidenceClass);
        Assert.Equal(DurationEvidenceClasses.SyntheticTestOnly, synthetic.AttentionEvidenceClass);
        Assert.False(synthetic.CallerLabelsAllQualifiedEmpirical);

        var defaulted = DurationAlternative.Evaluate(Baseline, FlatCurve, Commission, Policy);
        Assert.Equal(DurationEvidenceClasses.Unknown, defaulted.CurveEvidenceClass);
        Assert.False(defaulted.CallerLabelsAllQualifiedEmpirical);

        var unrecognised = Evaluate(Baseline, A03Attention with { EvidenceClass = "VERIFIED" }, curveClass: "VERIFIED");
        Assert.Equal(DurationEvidenceClasses.Unknown, unrecognised.CurveEvidenceClass);
        Assert.Equal(DurationEvidenceClasses.Unknown, unrecognised.AttentionEvidenceClass);
        Assert.False(unrecognised.CallerLabelsAllQualifiedEmpirical);

        // Mixed: qualified curve but synthetic attention still cannot support an empirical attention claim.
        var mixed = Evaluate(Baseline, A03Attention, DurationEvidenceClasses.QualifiedEmpirical);
        Assert.False(mixed.CallerLabelsAllQualifiedEmpirical);
        var qualified = Evaluate(Baseline, A03Attention with { EvidenceClass = DurationEvidenceClasses.QualifiedEmpirical },
            DurationEvidenceClasses.QualifiedEmpirical);
        Assert.True(qualified.CallerLabelsAllQualifiedEmpirical);
    }

    [Fact]
    public void S03_selector_uses_the_existing_exact_floor_search_and_never_reprices_an_approved_amount()
    {
        var policy = new CommissionPolicy(2000, 2500);
        // Proposed discounted reference 10000 (half of 20000); b = 2500; creator floor 8000.
        var selected = DurationAlternative.SelectMinimumPlacement(10000, 8000, 2500, policy);
        Assert.True(selected.Feasible);
        // The exact minimum is 10666 (alpha 2666, creator 8000); the closed form ceil(10000*8000/7500) = 10667 is not minimal.
        Assert.Equal(10666L, selected.PlacementMinor);
        Assert.True(selected.CreatorMinor >= 8000);
        Assert.Equal(selected.PlacementMinor, selected.AlphaMinor + selected.CreatorMinor);
        Assert.False(PlacementSettlement.Settle(10665, 2500, 8000, policy).Feasible);
        Assert.True(selected.PlacementMinor <= (10000L * 8000 + 7500 - 1) / 7500);

        // A proposal already above the floor minimum is returned unchanged.
        Assert.Equal(12000L, DurationAlternative.SelectMinimumPlacement(12000, 8000, 2500, policy).PlacementMinor);
        Assert.False(DurationAlternative.SelectMinimumPlacement(0, 8000, 2500, policy).Feasible);
        Assert.False(DurationAlternative.SelectMinimumPlacement(long.MaxValue, 8000, 2500, policy).Feasible);

        // Validation is separate: an approved amount below the floor is refused, not silently raised.
        var approvedTooLow = DurationAlternative.Evaluate(Baseline, FlatCurve, 2500, policy);
        Assert.False(approvedTooLow.Feasible);
        Assert.Equal(PlacementSettlement.CreatorBelowFloor, approvedTooLow.Reason);
    }

    [Fact]
    public void S05_repeated_evaluation_is_deterministic()
    {
        Assert.Equal(Evaluate(Baseline, A03Attention), Evaluate(Baseline, A03Attention));
    }

    [Fact]
    public void Reference_comparison_is_generic_not_fixed_at_60_seconds()
    {
        var result = Evaluate(Baseline with { ReferenceSeconds = 30, OfferedSeconds = 90 });
        Assert.True(result.Feasible);
        Assert.Equal(30, result.ReferenceSeconds);
        Near(2m / 3m, result.NominalTimeDiscount);
    }
}
