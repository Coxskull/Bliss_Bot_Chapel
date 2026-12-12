using Bliss.Domain.Commercial;
using Bliss.Domain.Economics;
using Xunit;

namespace Bliss.Tests.Domain;

public sealed class DurationAlternativeTests
{
    private static readonly ReferenceDurationCurve Curve = new(20m, 25m);
    private static readonly CommissionPolicy Policy = new(1500, 3000);
    private static readonly DurationAlternativeInput Input =
        new(60, 180, 300, "PHP", 10000, 10000, 8000, 500, 10500, 5000, Guid.NewGuid());

    private static DurationAlternativeResult Evaluate(DurationAlternativeInput input) =>
        DurationAlternative.Evaluate(input, Curve, 2000, Policy);

    [Theory]
    [InlineData(180, 0.6666666667)]
    [InlineData(300, 0.8)]
    public void Time_discount_is_distinct_from_reference_discount(int duration, double expected)
    {
        var result = Evaluate(Input with { OfferedSeconds = duration });
        Assert.True(result.Feasible);
        Assert.InRange(result.NominalTimeDiscount!.Value, (decimal)expected - 0.000000001m, (decimal)expected + 0.000000001m);
        Assert.InRange(result.ReferenceValueDiscount!.Value, 0m, result.NominalTimeDiscount.Value);
        Assert.Equal(10500L, result.AllInMinor);
        Assert.Equal(2, result.CurrencyExponent);
        Assert.Equal(10000L, result.Settlement!.AlphaMinor + result.Settlement.CreatorMinor);
        Assert.Equal(8000L, result.Settlement.CreatorMinor);
    }

    [Fact]
    public void Creator_approval_capacity_discount_floor_and_budget_bound_the_alternative()
    {
        Assert.Equal("CREATOR_APPROVAL_REQUIRED", Evaluate(Input with { CreatorApprovalId = Guid.Empty }).Reason);
        Assert.Equal("INSUFFICIENT_TIME_INVENTORY", Evaluate(Input with { AvailableSeconds = 179 }).Reason);
        Assert.Equal("REFERENCE_DISCOUNT_EXCEEDS_APPROVAL", Evaluate(Input with { MaximumDiscountBasisPoints = 0 }).Reason);
        Assert.Equal(PlacementSettlement.CreatorBelowFloor, Evaluate(Input with { CreatorFloorMinor = 8001 }).Reason);
        Assert.Equal("OVER_CUSTOMER_BUDGET", Evaluate(Input with { BudgetMinor = 10499 }).Reason);
        Assert.Equal("INVALID_DURATION_ALTERNATIVE", Evaluate(Input with { Currency = "INVALID" }).Reason);
        Assert.Equal("ALL_IN_AMOUNT_OUT_OF_RANGE", Evaluate(Input with { OtherCostsMinor = long.MaxValue }).Reason);
    }
}
