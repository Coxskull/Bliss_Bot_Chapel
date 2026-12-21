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
    long? AllInMinor, PlacementSplit? Settlement);

public static class DurationAlternative
{
    public static DurationAlternativeResult Evaluate(
        DurationAlternativeInput input, ReferenceDurationCurve curve,
        int commissionBasisPoints, CommissionPolicy commissionPolicy)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(curve);
        var knownCurrency = Iso4217.TryExponent(input.Currency, out var exponent);
        DurationAlternativeResult Refuse(string reason) =>
            new(false, reason, input.Currency, knownCurrency ? exponent : -1, null, null, null, null);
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
        return new(true, null, input.Currency, exponent, nominal, referenceDiscount, allIn, settlement);
    }
}
