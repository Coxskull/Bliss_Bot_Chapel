using Bliss.Domain.Economics;
using Xunit;

namespace Bliss.Tests.Domain;

// AGM-015 T03 section 14: continuous vs distributed configurations. All capacities, windows, consents, formats,
// costs and effect components are SYNTHETIC_TEST_ONLY caller-supplied values; nothing is reserved or inferred.
public sealed class PlacementConfigurationComparisonTests
{
    private static readonly Guid A = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    private static readonly PortfolioProduct[] Products = [new(A, 2m, 0.02m), new(B, 1m, 0.04m)];
    private static readonly int[] Formats = [30, 60, 90, 120, 150, 180, 270];
    private static int slot;

    private static Guid NextSlot() => Guid.Parse($"00000000-0000-4000-8000-{Interlocked.Increment(ref slot):D12}");

    private static ConfigurationPlacement P(int start, params (Guid Id, int Seconds)[] segments)
    {
        var duration = segments.Sum(s => s.Seconds);
        return new(new PortfolioPlacement(NextSlot(), duration, duration, segments.Select(s => new PortfolioSegment(s.Id, s.Seconds)).ToArray()),
            start, 0, 600, true, true, Formats, 10_000);
    }

    private static Dictionary<string, decimal> Components(decimal exposure) => new()
    {
        [PlacementComparisonComponents.DistributedExposure] = exposure, [PlacementComparisonComponents.Attention] = 0.1m,
        [PlacementComparisonComponents.Fatigue] = -0.2m, [PlacementComparisonComponents.Repetition] = -0.1m,
        [PlacementComparisonComponents.Cost] = -0.3m,
    };

    // Same aggregate allocation (A 120s, B 60s) sold three ways.
    private static PlacementConfiguration OneBy180(Dictionary<string, decimal>? c = null) => new("1x180", [P(0, (A, 120), (B, 60))], c);
    private static PlacementConfiguration ThreeBy60(Dictionary<string, decimal>? c = null) =>
        new("3x60", [P(0, (A, 60)), P(200, (B, 60)), P(400, (A, 60))], c);
    private static PlacementConfiguration SixBy30(Dictionary<string, decimal>? c = null) =>
        new("6x30", [P(0, (A, 30)), P(100, (B, 30)), P(200, (A, 30)), P(300, (B, 30)), P(400, (A, 30)), P(500, (A, 30))], c);

    private static PlacementComparisonResult Compare(params PlacementConfiguration[] configurations) =>
        PlacementConfigurationComparison.Compare(Products, configurations, "PHP");

    private static ConfigurationAssessment Single(PlacementConfiguration configuration) =>
        Assert.Single(Compare(configuration).Configurations);

    [Fact]
    public void One_180_three_60_and_six_30_with_identical_aggregates_have_identical_allocation_utility()
    {
        var result = Compare(OneBy180(), ThreeBy60(), SixBy30());
        Assert.True(result.SameProductAllocation);
        Assert.All(result.Configurations, a =>
        {
            Assert.True(a.Eligible, a.Refusal);
            Assert.Equal(180, a.TotalSeconds);
            Assert.Equal(120, a.ProductSeconds![A]);
            Assert.Equal(60, a.ProductSeconds[B]);
        });
        Assert.Equal(new[] { 1, 3, 6 }, result.Configurations.Select(a => a.PlacementCount));
        var utilities = result.Configurations.Select(a => a.AllocationUtility!.Value).ToArray();
        Assert.Equal(utilities[0], utilities[1], 12);
        Assert.Equal(utilities[0], utilities[2], 12);
    }

    [Fact]
    public void Without_supplied_effect_components_the_complete_objective_and_ranking_are_unavailable()
    {
        var result = Compare(OneBy180(), ThreeBy60(), SixBy30());
        Assert.Equal(PlacementComparisonStatuses.MissingComponent, result.RankingStatus);
        Assert.Empty(result.Ranking);
        Assert.All(result.Configurations, a =>
        {
            Assert.Null(a.Objective);
            Assert.Equal(PlacementComparisonComponents.Default.ToArray(), a.MissingComponents.ToArray());
        });
    }

    [Fact]
    public void Supplied_components_give_a_deterministic_ranking_and_cost_is_never_double_counted()
    {
        var result = Compare(OneBy180(Components(0.0m)), ThreeBy60(Components(0.4m)), SixBy30(Components(0.4m)));
        Assert.Equal(PlacementComparisonStatuses.Available, result.RankingStatus);
        // 3x60 and 6x30 tie on objective; the tie is broken by ordinal id ("3x60" < "6x30").
        Assert.Equal(new[] { "3x60", "6x30", "1x180" }, result.Ranking);
        var one = result.Configurations[0];
        Assert.Equal((decimal)one.AllocationUtility!.Value + 0.0m + 0.1m - 0.2m - 0.1m - 0.3m, one.Objective);
        Assert.Equal(10_000L, one.TotalCostMinor);                         // money reported separately, not in the objective
        Assert.Equal(60_000L, result.Configurations[2].TotalCostMinor);   // six placements x 10,000 minor units

        var withoutAttention = Components(0.4m);
        withoutAttention.Remove(PlacementComparisonComponents.Attention);
        var partial = Compare(OneBy180(Components(0m)), ThreeBy60(withoutAttention));
        Assert.Equal(PlacementComparisonStatuses.MissingComponent, partial.RankingStatus);
        Assert.Equal(new[] { PlacementComparisonComponents.Attention }, partial.Configurations[1].MissingComponents);
        Assert.Null(partial.Configurations[1].Objective);
    }

    [Fact]
    public void Each_sold_placement_must_be_at_least_30_seconds_and_the_total_at_most_300()
    {
        Assert.Equal("INVALID_PLACEMENT_CAPACITY", Single(new("short", [P(0, (A, 20)), P(100, (A, 40))])).Refusal);
        Assert.Equal("TOTAL_DURATION_OUT_OF_RANGE",
            Single(new("long", [P(0, (A, 180)), P(300, (B, 150))])).Refusal);
        Assert.True(Single(new("edge", [P(0, (A, 30)), P(100, (B, 270))])).Eligible);
    }

    [Fact]
    public void Duplicate_slots_and_supplied_capacity_overruns_are_refused()
    {
        var p = P(0, (A, 60));
        Assert.Equal("INVALID_PLACEMENT_CAPACITY", Single(new("dup", [p, p with { StartSecond = 100 }])).Refusal);
        var over = p with { Placement = p.Placement with { ApprovedSeconds = 59 } };
        Assert.Equal("INVALID_PLACEMENT_CAPACITY", Single(new("cap", [over])).Refusal);
    }

    [Fact]
    public void Timing_uses_half_open_intervals_and_supplied_eligible_windows()
    {
        Assert.True(Single(new("touch", [P(0, (A, 60)), P(60, (B, 60))])).Eligible);
        Assert.Equal("TIMING_OVERLAP", Single(new("overlap", [P(0, (A, 60)), P(59, (B, 60))])).Refusal);
        var windowed = P(100, (A, 60)) with { WindowStartSecond = 100, WindowEndSecond = 160 };
        Assert.True(Single(new("exact", [windowed])).Eligible);
        Assert.Equal("OUTSIDE_ELIGIBLE_WINDOW", Single(new("late", [windowed with { WindowEndSecond = 159 }])).Refusal);
        Assert.Equal("OUTSIDE_ELIGIBLE_WINDOW", Single(new("early", [windowed with { WindowStartSecond = 101 }])).Refusal);
        Assert.Equal("INVALID_TIMING", Single(new("bad", [windowed with { WindowStartSecond = 200 }])).Refusal);
    }

    [Fact]
    public void Supplied_refusals_of_availability_consent_and_format_are_hard_failures()
    {
        var p = P(0, (A, 60));
        Assert.Equal("SLOT_UNAVAILABLE", Single(new("u", [p with { SlotAvailable = false }])).Refusal);
        Assert.Equal("CREATOR_CONSENT_REFUSED", Single(new("c", [p with { CreatorConsent = false }])).Refusal);
        Assert.Equal("FORMAT_NOT_APPROVED", Single(new("f", [p with { ApprovedDurations = [30, 180] }])).Refusal);
    }

    [Fact]
    public void Unknown_availability_consent_format_and_timing_are_reported_not_assumed()
    {
        var p = P(0, (A, 60)) with { SlotAvailable = null, CreatorConsent = null, ApprovedDurations = null, StartSecond = null };
        var result = Compare(new PlacementConfiguration("unknown", [p], Components(0m)), OneBy180(Components(0m)));
        var unknown = result.Configurations[0];
        Assert.True(unknown.Feasible);
        Assert.False(unknown.Eligible);
        var id = p.Placement.SlotId.ToString("D");
        Assert.Equal(new[] { "SLOT_AVAILABILITY:" + id, "CREATOR_CONSENT:" + id, "APPROVED_FORMAT:" + id, "TIMING:" + id },
            unknown.UnknownConstraints);
        // Different allocations are not compared even though both are feasible.
        Assert.Equal(PlacementComparisonStatuses.AllocationDiffers, result.RankingStatus);
        var window = Single(new("nowindow", [P(0, (A, 60)) with { WindowStartSecond = null }]));
        Assert.Contains(window.UnknownConstraints, u => u.StartsWith("ELIGIBLE_WINDOW:", StringComparison.Ordinal));

        var sameButUnknown = Compare(OneBy180(Components(0m)),
            new PlacementConfiguration("3x60u", ThreeBy60().Placements.Select((x, i) => i == 0 ? x with { CreatorConsent = null } : x).ToArray(), Components(0m)));
        Assert.Equal(PlacementComparisonStatuses.UnknownConstraint, sameButUnknown.RankingStatus);
        Assert.Empty(sameButUnknown.Ranking);
    }

    [Fact]
    public void Supplied_product_conflicts_refuse_configurations_containing_both_products()
    {
        var result = PlacementConfigurationComparison.Compare(Products, [OneBy180(), new("aOnly", [P(0, (A, 60))])], "PHP", [new(A, B)]);
        Assert.Equal("PRODUCT_CONFLICT", result.Configurations[0].Refusal);
        Assert.True(result.Configurations[1].Eligible);
        Assert.Throws<ArgumentException>(() => PlacementConfigurationComparison.Compare(Products, [OneBy180()], "PHP", [new(A, A)]));
    }

    [Fact]
    public void Costs_are_exact_integers_and_missing_negative_or_overflowing_costs_are_not_invented()
    {
        var p = P(0, (A, 60));
        var missing = Single(new("m", [p with { CostMinor = null }]));
        Assert.Null(missing.TotalCostMinor);
        Assert.Equal(PortfolioStatuses.MissingEmpiricalInput, missing.CostStatus);
        Assert.Equal("INVALID_COST", Single(new("n", [p with { CostMinor = -1 }])).Refusal);
        var overflow = Single(new("o", [p with { CostMinor = long.MaxValue }, P(100, (B, 60)) with { CostMinor = 1 }]));
        Assert.Null(overflow.TotalCostMinor);
        Assert.Equal(PortfolioStatuses.OutOfRange, overflow.CostStatus);
    }

    [Fact]
    public void Repeated_products_across_distributed_placements_aggregate_before_diminishing_returns()
    {
        var once = Single(new("once", [P(0, (A, 90))]));
        var split = Single(new("split", [P(0, (A, 30)), P(100, (A, 30)), P(200, (A, 30))]));
        Assert.Equal(90, split.ProductSeconds![A]);
        Assert.Equal(once.AllocationUtility!.Value, split.AllocationUtility!.Value, 12);
    }

    [Fact]
    public void Invalid_comparisons_are_refused()
    {
        Assert.Throws<ArgumentException>(() => PlacementConfigurationComparison.Compare(Products, [OneBy180()], "XXX"));
        Assert.Throws<ArgumentException>(() => PlacementConfigurationComparison.Compare(Products, [OneBy180(), OneBy180()], "PHP"));
        Assert.Throws<ArgumentException>(() => PlacementConfigurationComparison.Compare(Products, [], "PHP"));
        Assert.Throws<ArgumentException>(() => PlacementConfigurationComparison.Compare(Products,
            Enumerable.Range(0, 11).Select(i => new PlacementConfiguration("c" + i, [P(0, (A, 60))])).ToArray(), "PHP"));
        var infeasible = Compare(new PlacementConfiguration("x", [P(0, (A, 60)) with { SlotAvailable = false }]));
        Assert.Equal(PlacementComparisonStatuses.NoFeasibleConfiguration, infeasible.RankingStatus);
    }
}
