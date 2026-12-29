using Bliss.Domain.Commercial;
using Xunit;

namespace Bliss.Tests.Domain;

// AGM-015 T03 section 12: exact integer settlement at the approved policy reference 2000-2500 bps. Reuses the existing
// PlacementSettlement primitive (no second engine). The policy here is a test reference value, not activated configuration.
public sealed class ExactSettlementSection12Tests
{
    private static readonly CommissionPolicy Policy = new(2000, 2500);
    private static readonly int[] Rates = [2000, 2250, 2500];
    private static readonly DateTimeOffset Issued = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Every_accepted_split_conserves_the_amount_and_keeps_the_commission_inside_2000_to_2500_bps()
    {
        foreach (var b in Rates)
        for (long p = 1; p <= 5000; p++)
        {
            var s = PlacementSettlement.Settle(p, b, 0, Policy);
            if (!s.Feasible) { Assert.Equal(PlacementSettlement.CommissionInfeasible, s.Refusal); continue; }
            Assert.Equal(p, s.AlphaMinor + s.CreatorMinor);
            Assert.InRange(10_000 * s.AlphaMinor, 2000 * p, 2500 * p);
        }
    }

    [Fact]
    public void Tiny_amounts_are_infeasible_exactly_when_no_integer_commission_fits_and_never_from_20_minor_units_up()
    {
        var infeasible = new List<long>();
        for (long p = 1; p <= 2000; p++)
            if (!PlacementSettlement.Settle(p, 2250, 0, Policy).Feasible) infeasible.Add(p);
        // ceil(0.20P) > floor(0.25P) only for these amounts; every P >= ceil(10000/(2500-2000)) = 20 is feasible.
        Assert.Equal(new long[] { 1, 2, 3, 6, 7, 11 }, infeasible);
    }

    [Fact]
    public void Minimum_placement_matches_an_exhaustive_oracle_at_the_policy_reference()
    {
        foreach (var b in Rates)
        for (long floor = 0; floor <= 400; floor++)
        {
            var expected = 1L;
            while (!PlacementSettlement.Settle(expected, b, floor, Policy).Feasible) expected++;
            var min = PlacementSettlement.MinimumPlacement(floor, b, Policy);
            Assert.True(min.Feasible);
            Assert.Equal(expected, min.PlacementMinor);
            Assert.True(min.CreatorMinor >= floor);
        }
        // Floor 10000 at b 2500: the exact minimum is 13333 (alpha 3333, creator 10000), one unit below the
        // conservative closed form ceil(10000*10000/7500) = 13334, which also pays the floor but is not minimal.
        var reference = PlacementSettlement.MinimumPlacement(10_000, 2500, Policy);
        Assert.Equal((13_333L, 3_333L, 10_000L), (reference.PlacementMinor, reference.AlphaMinor, reference.CreatorMinor));
        Assert.False(PlacementSettlement.Settle(13_332, 2500, 10_000, Policy).Feasible);
    }

    [Fact]
    public void Large_amounts_stay_exact_and_bounded_without_overflow()
    {
        var huge = PlacementSettlement.Settle(long.MaxValue, 2500, 0, Policy);
        Assert.True(huge.Feasible);
        Assert.Equal(long.MaxValue, huge.AlphaMinor + huge.CreatorMinor);
        Assert.InRange((Int128)10_000 * huge.AlphaMinor, (Int128)2000 * long.MaxValue, (Int128)2500 * long.MaxValue);

        const long limit = long.MaxValue / 10_000;
        Assert.Equal(PlacementSettlement.NoPlacementWithinLimit, PlacementSettlement.MinimumPlacement(limit, 2500, Policy).Refusal);
        Assert.Equal(PlacementSettlement.InvalidAmount, PlacementSettlement.MinimumPlacement(0, 2500, Policy, limit + 1).Refusal);
        var nearLimit = PlacementSettlement.MinimumPlacement(limit / 2, 2500, Policy);
        Assert.True(nearLimit.Feasible);
        Assert.Equal(nearLimit.PlacementMinor, nearLimit.AlphaMinor + nearLimit.CreatorMinor);
        Assert.True(nearLimit.CreatorMinor >= limit / 2);
    }

    [Theory]
    [InlineData(1999)]
    [InlineData(2501)]
    public void Rates_outside_the_policy_reference_are_refused(int rate)
    {
        Assert.Equal(PlacementSettlement.CommissionOutsidePolicy, PlacementSettlement.Settle(10_000, rate, 0, Policy).Refusal);
        Assert.Equal(PlacementSettlement.CommissionOutsidePolicy, PlacementSettlement.MinimumPlacement(10_000, rate, Policy).Refusal);
    }

    private static CustomQuoteRequest Request(IReadOnlyList<long> costs, int marginBp, int taxBp) =>
        new(Guid.Parse("11111111-1111-4111-8111-111111111111"), 1, Guid.Parse("22222222-2222-4222-8222-222222222222"),
            "FICTIONAL-ORDER-12", new MarketEvidence("PH", "PHP", Guid.Parse("33333333-3333-4333-8333-333333333333"),
                EvidenceStatus.Verified, Issued.AddDays(-10)), "PHP",
            costs.Select((c, i) => new CostLine("CREATOR_PLACEMENT", "Fictional line " + i, c, "PHP", "fictional-evidence:" + i, true)).ToList(),
            marginBp, new TaxBasis("PH", taxBp, "fictional-tax-ref", true), null, Issued, TimeSpan.FromDays(14));

    [Theory]
    [InlineData(new[] { long.MaxValue, 1L }, 0, 0)]                     // subtotal overflow
    [InlineData(new[] { long.MaxValue - 10 }, 100, 0)]                  // subtotal + margin overflow
    [InlineData(new[] { long.MaxValue / 2 + 1 }, 0, 10_000)]            // taxable + tax overflow
    public void Quote_totals_that_cannot_be_represented_are_refused_not_thrown(long[] costs, int marginBp, int taxBp)
    {
        var c = CustomQuoteCalculator.Compute(Request(costs, marginBp, taxBp));
        Assert.Equal(QuoteComputationStatus.InformationRequired, c.Status);
        Assert.Equal(new[] { CustomQuoteCalculator.AmountOutOfRange }, c.Missing);
        Assert.Null(c.SubtotalMinor);
        Assert.Null(c.TotalMinor);
    }

    [Fact]
    public void Representable_totals_at_the_boundary_are_still_computed_exactly()
    {
        var c = CustomQuoteCalculator.Compute(Request([long.MaxValue - 1, 1], 0, 0));
        Assert.Equal(QuoteComputationStatus.Ready, c.Status);
        Assert.Equal(long.MaxValue, c.TotalMinor);
    }
}
