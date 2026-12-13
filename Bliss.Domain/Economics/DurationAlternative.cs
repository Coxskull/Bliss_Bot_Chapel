using Bliss.Domain.Commercial;

namespace Bliss.Domain.Economics;

/// <summary>Creator-approved duration alternative for planning only. The approval and
/// current capacity must be resolved from existing authoritative records by the caller.
/// Does not reserve inventory or issue a price, quote or payment.</summary>
public sealed record DurationAlternativeInput(
    int ReferenceSeconds, int OfferedSeconds, int AvailableSeconds,
    string Currency, long ReferencePlacementMinor, long ApprovedPlacementMinor,
    long CreatorFloorMinor, long OtherCostsMinor, long BudgetMinor,
    int MaximumDiscountBasisPoints, Guid CreatorApprovalId);

public sealed record DurationAlternativeResult(
    bool Feasible, string? Reason, string Currency, int CurrencyExponent,
    decimal? NominalTimeDiscount, decimal? ReferenceValueDiscount,
    long? AllInMinor, PlacementSplit? Settlement)
{
    /// <summary>The caller-supplied reference duration both comparisons are made against (generic, not fixed at 60s).</summary>
    public int ReferenceSeconds { get; init; }
    /// <summary>All-in attentive-exposure discount, 1 - AACPM(offered) / AACPM(reference). Null unless
    /// <see cref="AttentionStatus"/> is <see cref="AttentionDiscountStatuses.Available"/>; never substituted with zero.</summary>
    public decimal? AttentionDiscount { get; init; }
    public string AttentionStatus { get; init; } = AttentionDiscountStatuses.NotEvaluated;
    /// <summary>Echo of the caller's classification of the curve anchors. This primitive never qualifies evidence.</summary>
    public string CurveEvidenceClass { get; init; } = DurationEvidenceClasses.Unknown;
    /// <summary>Echo of the caller's classification of the attention evidence, or UNKNOWN when none was supplied.</summary>
    public string AttentionEvidenceClass { get; init; } = DurationEvidenceClasses.Unknown;
    /// <summary>Label check only: true when the alternative is feasible and the caller labelled every evidence input it
    /// used as QUALIFIED_EMPIRICAL. It does not inspect, authenticate or qualify any evidence and is not by itself
    /// grounds for an empirical claim; anything else (synthetic, unknown, unrecognised) keeps the output illustrative.</summary>
    public bool CallerLabelsAllQualifiedEmpirical =>
        Feasible && CurveEvidenceClass == DurationEvidenceClasses.QualifiedEmpirical &&
        (AttentionStatus != AttentionDiscountStatuses.Available ||
         AttentionEvidenceClass == DurationEvidenceClasses.QualifiedEmpirical);
}

/// <summary>Provenance labels for evidence feeding a duration alternative. QUALIFIED_EMPIRICAL must come from evidence
/// already accepted elsewhere (for example a reviewed benchmark profile); passing the label here does not qualify
/// anything and grants no quote, rate or measurement authority.</summary>
public static class DurationEvidenceClasses
{
    public const string Unknown = "UNKNOWN";
    public const string SyntheticTestOnly = "SYNTHETIC_TEST_ONLY";
    public const string QualifiedEmpirical = "QUALIFIED_EMPIRICAL";
    public static bool IsKnown(string? value) => value is Unknown or SyntheticTestOnly or QualifiedEmpirical;
}

public static class AttentionDiscountStatuses
{
    public const string Available = "AVAILABLE";
    /// <summary>The alternative itself was refused, so no research metric is reported.</summary>
    public const string NotEvaluated = "NOT_EVALUATED";
    public const string NoEvidence = "UNAVAILABLE_NO_EVIDENCE";
    public const string MissingOrZeroDenominator = "UNAVAILABLE_MISSING_OR_ZERO_DENOMINATOR";
    public const string InvalidEvidence = "UNAVAILABLE_INVALID_EVIDENCE";
    public const string OutOfRange = "UNAVAILABLE_OUT_OF_RANGE";
    /// <summary>The offered all-in amount passed to the public helper was zero or negative.</summary>
    public const string InvalidOfferedAmount = "UNAVAILABLE_INVALID_OFFERED_AMOUNT";
}

/// <summary>Authorized attentive (equivalent) impression counts for the offered alternative and for the reference
/// placement, plus the reference all-in amount. The offered all-in amount is the evaluated all-in, so the two AACPMs
/// are like for like (all-in, not placement-only). Missing counts stay null; they are never assumed.
/// Caller prerequisites, not checked or established here (and not established by <see cref="EvidenceClass"/>): the
/// reference all-in is in the same currency and minor-unit exponent as the evaluated input; both impression counts use
/// the same equivalent-impression definition; both cover a comparable scope and measurement window; and the caller is
/// authorized to use them. The label is echoed for provenance only.</summary>
public sealed record AttentionExposureEvidence(
    long? OfferedEquivalentImpressions, long? ReferenceAllInMinor, long? ReferenceEquivalentImpressions,
    string EvidenceClass);

public static class DurationAlternative
{
    public static DurationAlternativeResult Evaluate(
        DurationAlternativeInput input, ReferenceDurationCurve curve,
        int commissionBasisPoints, CommissionPolicy commissionPolicy,
        AttentionExposureEvidence? attention = null,
        string curveEvidenceClass = DurationEvidenceClasses.Unknown)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(curve);
        var knownCurrency = Iso4217.TryExponent(input.Currency, out var exponent);
        var curveClass = DurationEvidenceClasses.IsKnown(curveEvidenceClass) ? curveEvidenceClass : DurationEvidenceClasses.Unknown;
        var attentionClass = attention is not null && DurationEvidenceClasses.IsKnown(attention.EvidenceClass)
            ? attention.EvidenceClass : DurationEvidenceClasses.Unknown;
        DurationAlternativeResult Refuse(string reason) =>
            new(false, reason, input.Currency, knownCurrency ? exponent : -1, null, null, null, null)
            {
                ReferenceSeconds = input.ReferenceSeconds, CurveEvidenceClass = curveClass, AttentionEvidenceClass = attentionClass,
            };
        if (!knownCurrency || input.ReferenceSeconds is < 1 or > 86400 ||
            input.OfferedSeconds < input.ReferenceSeconds || input.OfferedSeconds > 86400 ||
            input.AvailableSeconds < 0 || input.ReferencePlacementMinor <= 0 ||
            input.ApprovedPlacementMinor <= 0 || input.CreatorFloorMinor < 0 ||
            input.OtherCostsMinor < 0 || input.BudgetMinor <= 0 ||
            input.MaximumDiscountBasisPoints is < 0 or > 10000)
            return Refuse("INVALID_DURATION_ALTERNATIVE");
        if (input.CreatorApprovalId == Guid.Empty) return Refuse("CREATOR_APPROVAL_REQUIRED");
        if (input.OfferedSeconds > input.AvailableSeconds) return Refuse("INSUFFICIENT_TIME_INVENTORY");

        // Keep time-equivalent discount and nonlinear reference-value discount distinct.
        // The latter is comparable only for the same eligible exposure denominator.
        var timeEquivalent = (decimal)input.ReferencePlacementMinor * input.OfferedSeconds / input.ReferenceSeconds;
        var nominal = 1m - input.ApprovedPlacementMinor / timeEquivalent;
        // Use the existing calibrated curve, not a second duration model.
        decimal referenceValue;
        try
        {
            referenceValue = input.ReferencePlacementMinor *
                (curve.ReferenceCpm(input.OfferedSeconds) / curve.ReferenceCpm(input.ReferenceSeconds));
        }
        catch (ArithmeticException) { return Refuse("REFERENCE_VALUE_OUT_OF_RANGE"); }
        if (referenceValue <= 0) return Refuse("REFERENCE_VALUE_OUT_OF_RANGE");
        var referenceDiscount = 1m - input.ApprovedPlacementMinor / referenceValue;
        if (referenceDiscount > input.MaximumDiscountBasisPoints / 10000m)
            return Refuse("REFERENCE_DISCOUNT_EXCEEDS_APPROVAL");
        if (input.ApprovedPlacementMinor > long.MaxValue - input.OtherCostsMinor)
            return Refuse("ALL_IN_AMOUNT_OUT_OF_RANGE");
        var allIn = input.ApprovedPlacementMinor + input.OtherCostsMinor;
        if (allIn > input.BudgetMinor) return Refuse("OVER_CUSTOMER_BUDGET");
        var settlement = PlacementSettlement.Settle(input.ApprovedPlacementMinor,
            commissionBasisPoints, input.CreatorFloorMinor, commissionPolicy);
        if (!settlement.Feasible) return Refuse(settlement.Refusal ?? "SETTLEMENT_INFEASIBLE");
        var (attentionDiscount, attentionStatus) = AttentionDiscount(allIn, attention);
        return new(true, null, input.Currency, exponent, nominal, referenceDiscount, allIn, settlement)
        {
            ReferenceSeconds = input.ReferenceSeconds, AttentionDiscount = attentionDiscount, AttentionStatus = attentionStatus,
            CurveEvidenceClass = curveClass, AttentionEvidenceClass = attentionClass,
        };
    }

    /// <summary>1 - AACPM(offered) / AACPM(reference), with AACPM = 1000 * all-in / equivalent impressions. Unavailable
    /// evidence leaves the metric null without affecting feasibility or the other two discounts. Negative values are
    /// surcharges and are reported as computed.</summary>
    public static (decimal? Discount, string Status) AttentionDiscount(long offeredAllInMinor, AttentionExposureEvidence? evidence)
    {
        if (evidence is null) return (null, AttentionDiscountStatuses.NoEvidence);
        if (offeredAllInMinor <= 0) return (null, AttentionDiscountStatuses.InvalidOfferedAmount);
        if (evidence.OfferedEquivalentImpressions is null || evidence.ReferenceEquivalentImpressions is null ||
            evidence.ReferenceAllInMinor is null || evidence.OfferedEquivalentImpressions == 0 ||
            evidence.ReferenceEquivalentImpressions == 0 || evidence.ReferenceAllInMinor == 0)
            return (null, AttentionDiscountStatuses.MissingOrZeroDenominator);
        if (evidence.OfferedEquivalentImpressions < 0 || evidence.ReferenceEquivalentImpressions < 0 ||
            evidence.ReferenceAllInMinor < 0)
            return (null, AttentionDiscountStatuses.InvalidEvidence);
        try
        {
            // offeredAACPM / referenceAACPM = (allIn * refImpressions) / (offeredImpressions * refAllIn); the 1000 cancels.
            var ratio = (decimal)offeredAllInMinor * evidence.ReferenceEquivalentImpressions.Value /
                ((decimal)evidence.OfferedEquivalentImpressions.Value * evidence.ReferenceAllInMinor.Value);
            return (1m - ratio, AttentionDiscountStatuses.Available);
        }
        catch (OverflowException) { return (null, AttentionDiscountStatuses.OutOfRange); }
    }

    /// <summary>Planning selector, separate from validation: the smallest placement amount P >= the proposed discounted
    /// reference amount whose exact split is accepted by <see cref="PlacementSettlement.Settle"/> for this creator floor
    /// and commission. Reuses the existing exact search: when the proposal is below the verified floor minimum
    /// (<see cref="PlacementSettlement.MinimumPlacement"/>) that minimum is returned; otherwise the proposal and the
    /// following amounts are settled in order until one is accepted. The scan is bounded by 10000 steps: with
    /// min &lt; max every P >= ceil(10000/(max-min)) &lt;= 10000 has a feasible commission, and with min == max a feasible
    /// P recurs at least every 10000 units. If none is found within that bound or the 64-bit limit, the result is a
    /// fail-closed refusal. It proposes only: it never lowers or raises an amount already approved, and the result
    /// must still be approved and passed through <see cref="Evaluate"/>.</summary>
    public static PlacementSplit SelectMinimumPlacement(
        long proposedPlacementMinor, long creatorFloorMinor, int commissionBasisPoints, CommissionPolicy commissionPolicy)
    {
        const long limit = long.MaxValue / CommissionPolicy.Denominator;
        if (proposedPlacementMinor <= 0 || proposedPlacementMinor > limit)
            return new(false, PlacementSettlement.InvalidAmount, proposedPlacementMinor, 0, 0, commissionBasisPoints);
        var floor = PlacementSettlement.MinimumPlacement(creatorFloorMinor, commissionBasisPoints, commissionPolicy);
        if (!floor.Feasible) return floor;
        if (floor.PlacementMinor >= proposedPlacementMinor) return floor;
        var end = Math.Min(limit, proposedPlacementMinor + CommissionPolicy.Denominator);
        for (var p = proposedPlacementMinor; p <= end; p++)
        {
            var split = PlacementSettlement.Settle(p, commissionBasisPoints, creatorFloorMinor, commissionPolicy);
            if (split.Feasible) return split;
        }
        return new(false, PlacementSettlement.NoPlacementWithinLimit, proposedPlacementMinor, 0, 0, commissionBasisPoints);
    }
}
