using Bliss.Domain.Commercial;
using Xunit;

namespace Bliss.Tests.Domain;

// Policies here are illustrative test bounds, not business configuration.
public sealed class PlacementSettlementTests
{
    private static readonly CommissionPolicy[] Policies =
    [
        new(1500, 3000), new(1800, 2700), new(1000, 1001), new(2400, 2400), new(1, 9999), new(3333, 3334), new(500, 9000)
    ];

    private static IEnumerable<int> RequestedFor(CommissionPolicy p) =>
        new[] { p.MinimumBasisPoints, p.MaximumBasisPoints, (p.MinimumBasisPoints + p.MaximumBasisPoints) / 2 }.Distinct();

    private static long CeilDiv(long a, long b) => (a + b - 1) / b;

    // Exhaustive oracle: the first P from 1 that Settle accepts (cap from the proven sufficient upper bound).
    private static long? Oracle(long floor, int bps, CommissionPolicy policy)
    {
        var cap = CeilDiv(10_000 * (floor + 1), 10_000 - bps) + 20_000;
        for (long p = 1; p <= cap; p++)
            if (PlacementSettlement.Settle(p, bps, floor, policy).Feasible) return p;
        return null;
    }

    [Fact]
    public void Every_accepted_split_conserves_the_amount_and_stays_within_the_policy_bounds()
    {
        foreach (var policy in Policies)
        foreach (var bps in RequestedFor(policy))
        for (long p = 1; p <= 20_000; p++)
        {
            var s = PlacementSettlement.Settle(p, bps, 0, policy);
            if (!s.Feasible)
            {
                Assert.Equal(PlacementSettlement.CommissionInfeasible, s.Refusal);
                Assert.True(CeilDiv(policy.MinimumBasisPoints * p, 10_000) > policy.MaximumBasisPoints * p / 10_000);
                continue;
            }
            Assert.Equal(p, s.AlphaMinor + s.CreatorMinor);
            Assert.InRange(10_000 * s.AlphaMinor, (long)policy.MinimumBasisPoints * p, (long)policy.MaximumBasisPoints * p);
            Assert.Equal(bps, s.RequestedBasisPoints);
            Assert.Equal((s.AlphaMinor, p), s.RealizedRatio);
        }
    }

    [Fact]
    public void Commission_is_infeasible_only_for_amounts_too_small_to_hold_an_integer_inside_the_bounds()
    {
        var policy = new CommissionPolicy(1800, 2700);
        var infeasible = Enumerable.Range(1, 5000).Where(p => !PlacementSettlement.Settle(p, 2200, 0, policy).Feasible).ToArray();
        Assert.All(infeasible, p => Assert.True(p < CeilDiv(10_000, 2700 - 1800)));   // always feasible from 10000/(max-min)
        Assert.Contains(1, infeasible);
    }

    [Fact]
    public void Requested_and_realized_commission_are_distinct_when_rounding_clamps()
    {
        var policy = new CommissionPolicy(1800, 2700);
        var s = PlacementSettlement.Settle(13, 1800, 0, policy);    // floor(0.18*13)=2 < ceil(0.18*13)=3
        Assert.True(s.Feasible);
        Assert.Equal((3L, 13L), s.RealizedRatio);
        Assert.Equal(1800, s.RequestedBasisPoints);
    }

    [Fact]
    public void Minimum_placement_equals_the_exhaustive_oracle_for_every_floor_policy_and_rate()
    {
        foreach (var policy in Policies)
        foreach (var bps in RequestedFor(policy))
        {
            var floors = bps > 9000 ? 40 : 1200;
            for (long floor = 0; floor < floors; floor++)
            {
                var got = PlacementSettlement.MinimumPlacement(floor, bps, policy);
                var want = Oracle(floor, bps, policy);
                Assert.Equal(want, got.Feasible ? got.PlacementMinor : null);
                if (got.Feasible) Assert.True(got.CreatorMinor >= floor);
            }
        }
    }

    [Fact]
    public void Minimum_placement_is_minimal_and_feasible_for_large_amounts_without_overflow()
    {
        var random = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            var min = random.Next(1, 9000);
            var policy = new CommissionPolicy(min, random.Next(min, 9999));
            var bps = random.Next(policy.MinimumBasisPoints, policy.MaximumBasisPoints + 1);
            var floor = random.NextInt64(0, 100_000_000_000);   // max rate <= 9998 bps keeps every minimum below the 64-bit-safe limit
            var m = PlacementSettlement.MinimumPlacement(floor, bps, policy);
            Assert.True(m.Feasible, $"{min}/{policy.MaximumBasisPoints}/{bps}/{floor}");
            Assert.True(m.CreatorMinor >= floor);
            Assert.False(PlacementSettlement.Settle(m.PlacementMinor - 1, bps, floor, policy).Feasible);
        }
    }

    [Fact]
    public void The_closed_form_floor_price_is_never_short_but_not_always_minimal()
    {
        var policy = new CommissionPolicy(1800, 2700);
        var notMinimal = 0;
        for (long floor = 1; floor < 3000; floor++)
        {
            var closedForm = CeilDiv(10_000 * floor, 10_000 - 2200);
            var atClosedForm = PlacementSettlement.Settle(closedForm, 2200, floor, policy);
            if (atClosedForm.Feasible) Assert.True(atClosedForm.CreatorMinor >= floor);
            else Assert.Equal(PlacementSettlement.CommissionInfeasible, atClosedForm.Refusal);
            if (PlacementSettlement.MinimumPlacement(floor, 2200, policy).PlacementMinor < closedForm) notMinimal++;
        }
        Assert.True(notMinimal > 0);   // the search beats the closed form for some floors
    }

    [Theory]
    [InlineData(0, 2000)]          // invalid policy minimum
    [InlineData(3000, 2000)]       // minimum above maximum
    [InlineData(1000, 10_000)]     // maximum must leave the creator a share
    public void Invalid_policies_are_refused(int min, int max)
    {
        var policy = new CommissionPolicy(min, max);
        Assert.Equal(PlacementSettlement.PolicyInvalid, PlacementSettlement.Settle(10_000, 1500, 0, policy).Refusal);
        Assert.Equal(PlacementSettlement.PolicyInvalid, PlacementSettlement.MinimumPlacement(100, 1500, policy).Refusal);
    }

    [Fact]
    public void Out_of_policy_rates_invalid_amounts_floors_and_limits_are_refused()
    {
        var policy = new CommissionPolicy(1800, 2700);
        Assert.Equal(PlacementSettlement.CommissionOutsidePolicy, PlacementSettlement.Settle(10_000, 1799, 0, policy).Refusal);
        Assert.Equal(PlacementSettlement.CommissionOutsidePolicy, PlacementSettlement.Settle(10_000, 2701, 0, policy).Refusal);
        Assert.Equal(PlacementSettlement.InvalidAmount, PlacementSettlement.Settle(0, 2200, 0, policy).Refusal);
        Assert.Equal(PlacementSettlement.InvalidAmount, PlacementSettlement.Settle(10_000, 2200, -1, policy).Refusal);
        Assert.Equal(PlacementSettlement.CreatorBelowFloor, PlacementSettlement.Settle(10_000, 2200, 7_801, policy).Refusal);
        Assert.True(PlacementSettlement.Settle(10_000, 2200, 7_800, policy).Feasible);
        Assert.Equal(PlacementSettlement.NoPlacementWithinLimit, PlacementSettlement.MinimumPlacement(1_000, 2200, policy, maximumPlacementMinor: 1_200).Refusal);
        Assert.Equal(PlacementSettlement.NoPlacementWithinLimit, PlacementSettlement.MinimumPlacement(long.MaxValue, 2200, policy).Refusal);
        Assert.Equal(PlacementSettlement.InvalidAmount, PlacementSettlement.MinimumPlacement(100, 2200, policy, maximumPlacementMinor: long.MaxValue).Refusal);
    }

    // Same independent, enumerated oracle digest as the actual browser module regression.
    // Canonical row: rate,placement,alpha (alpha=-1 when infeasible), LF; rate 2000..2500, placement 0..400.
    [Fact]
    public void Owner_policy_grid_matches_the_browser_commission_oracle()
    {
        var policy = new CommissionPolicy(2000, 2500);
        var rows = new System.Text.StringBuilder();
        int total = 0, infeasible = 0;
        for (var rate = 2000; rate <= 2500; rate++)
        for (long placement = 0; placement <= 400; placement++)
        {
            var split = PlacementSettlement.Settle(placement, rate, 0, policy);
            var alpha = split.Feasible ? split.AlphaMinor : -1L;
            if (split.Feasible)
            {
                Assert.Equal(placement, split.AlphaMinor + split.CreatorMinor);
                Assert.Equal(rate, split.RequestedBasisPoints);
                Assert.InRange(10_000 * split.AlphaMinor, 2000 * placement, 2500 * placement);
            }
            else
            {
                Assert.Equal(placement == 0 ? PlacementSettlement.InvalidAmount : PlacementSettlement.CommissionInfeasible, split.Refusal);
                infeasible++;
            }
            rows.Append(FormattableString.Invariant($"{rate},{placement},{alpha}")).Append('\n');
            total++;
        }
        Assert.Equal(200901, total);
        Assert.Equal(3507, infeasible);
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(rows.ToString()))).ToLowerInvariant();
        Assert.Equal("5c86f02ac4f1cec473633e94d8810ce599e6e01e1ee8878b8760216494f5f1fb", digest);
        foreach (var rate in new[] { 2000, 2333, 2500 })
        {
            const long placement = 9_007_199_254_740_991;
            var split = PlacementSettlement.Settle(placement, rate, 0, policy);
            Assert.True(split.Feasible);
            var expected = (long)(((Int128)rate * placement + (rate == 2000 ? 9_999 : 0)) / 10_000);
            Assert.Equal(expected, split.AlphaMinor);
            Assert.Equal(placement, split.AlphaMinor + split.CreatorMinor);
        }
    }
}
