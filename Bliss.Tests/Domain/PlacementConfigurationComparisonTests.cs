using Bliss.Domain.Commercial;
using Bliss.Domain.Economics;
using Xunit;

namespace Bliss.Tests.Domain;

// AGM-015 T03 section 14: continuous vs distributed configurations. All capacities, resources, windows, consents,
// formats, durations, prices, costs, tax bases and effect components are SYNTHETIC_TEST_ONLY caller-supplied values;
// nothing is reserved, written or inferred.
public sealed class PlacementConfigurationComparisonTests
{
    private static readonly Guid A = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    private static readonly PortfolioProduct[] Products = [new(A, 2m, 0.02m), new(B, 1m, 0.04m)];
    private static readonly int[] Durations = [30, 60, 90, 120, 150, 180, 270];
    private static readonly string[] Formats = ["SYNTHETIC_VIDEO"];
    private const string Resource = "R";
    private const string Scope = "SYNTHETIC_EQUIVALENT_UNITS_WINDOW_0_1800";
    private static int slot;

    private static Guid NextSlot() => Guid.Parse($"00000000-0000-4000-8000-{Interlocked.Increment(ref slot):D12}");

    private static ConfigurationPlacement P(int start, params (Guid Id, int Seconds)[] segments)
    {
        var duration = segments.Sum(s => s.Seconds);
        return new(NextSlot(), duration, segments.Select(s => new PortfolioSegment(s.Id, s.Seconds)).ToArray(), duration,
            Resource, start, 0, 1800, true, true, true, "SYNTHETIC_VIDEO", Formats, Durations, 10_000);
    }

    private static Dictionary<string, decimal> Components(decimal exposure) => new()
    {
        [PlacementComparisonComponents.DistributedExposure] = exposure, [PlacementComparisonComponents.Attention] = 0.1m,
        [PlacementComparisonComponents.Fatigue] = -0.2m, [PlacementComparisonComponents.Repetition] = -0.1m,
        [PlacementComparisonComponents.Cost] = -0.3m,
    };

    // Same aggregate allocation (A 120s, B 60s) sold three ways.
    private static PlacementConfiguration OneBy180(Dictionary<string, decimal>? c = null) =>
        new("1x180", [P(0, (A, 120), (B, 60))], c, Scope);
    private static PlacementConfiguration ThreeBy60(Dictionary<string, decimal>? c = null) =>
        new("3x60", [P(0, (A, 60)), P(120, (B, 60)), P(240, (A, 60))], c, Scope);
    private static PlacementConfiguration SixBy30(Dictionary<string, decimal>? c = null) =>
        new("6x30", [P(0, (A, 30)), P(60, (A, 30)), P(120, (B, 30)), P(180, (A, 30)), P(240, (B, 30)), P(300, (A, 30))], c, Scope);

    private static PlacementComparisonResult Compare(params PlacementConfiguration[] configurations) =>
        PlacementConfigurationComparison.Compare(Products, configurations, "PHP");

    private static ConfigurationAssessment Single(PlacementConfiguration configuration) =>
        Assert.Single(Compare(configuration).Configurations);

    [Fact]
    public void One_180_three_60_and_six_30_with_identical_aggregates_have_identical_allocation_utility()
    {
        var result = Compare(OneBy180(), ThreeBy60(), SixBy30());
        Assert.True(result.SameProductAllocation);
        Assert.Equal("PHP", result.CurrencyCode);
        Assert.Equal(2, result.CurrencyExponent);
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
            Assert.True(a.FullObjective);
            Assert.Equal(PlacementComparisonComponents.Default.ToArray(), a.MissingComponents.ToArray());
        });
    }

    [Fact]
    public void Supplied_components_give_a_deterministic_full_ranking_and_money_is_never_in_the_objective()
    {
        var result = Compare(OneBy180(Components(0.0m)), ThreeBy60(Components(0.4m)), SixBy30(Components(0.4m)));
        Assert.Equal(PlacementComparisonStatuses.Available, result.RankingStatus);
        Assert.Equal(PlacementComparisonComponents.Default.ToArray(), result.ObjectiveComponents.ToArray());
        // 3x60 and 6x30 tie on objective; the tie is broken by ordinal id ("3x60" < "6x30").
        Assert.Equal(new[] { "3x60", "6x30", "1x180" }, result.Ranking);
        var one = result.Configurations[0];
        Assert.True(one.FullObjective);
        Assert.Equal((decimal)one.AllocationUtility!.Value + 0.0m + 0.1m - 0.2m - 0.1m - 0.3m, one.Objective);
        Assert.Equal(10_000L, one.Money.PlacementPriceMinor);
        Assert.Equal(60_000L, result.Configurations[2].Money.PlacementPriceMinor);

        var withoutAttention = Components(0.4m);
        withoutAttention.Remove(PlacementComparisonComponents.Attention);
        var partial = Compare(OneBy180(Components(0m)), ThreeBy60(withoutAttention));
        Assert.Equal(PlacementComparisonStatuses.MissingComponent, partial.RankingStatus);
        Assert.Equal(new[] { PlacementComparisonComponents.Attention }, partial.Configurations[1].MissingComponents);
        Assert.Null(partial.Configurations[1].Objective);
    }

    // N19: permuting or repeating the comparison changes nothing.
    [Fact]
    public void Candidate_order_and_repetition_do_not_change_components_status_or_ranking()
    {
        var forward = Compare(OneBy180(Components(0.0m)), ThreeBy60(Components(0.4m)), SixBy30(Components(0.4m)));
        var reverse = Compare(SixBy30(Components(0.4m)), ThreeBy60(Components(0.4m)), OneBy180(Components(0.0m)));
        Assert.Equal(forward.RankingStatus, reverse.RankingStatus);
        Assert.Equal(forward.Ranking, reverse.Ranking);
        foreach (var a in forward.Configurations)
        {
            var b = reverse.Configurations.Single(x => x.Id == a.Id);
            Assert.Equal(a.Objective, b.Objective);
            Assert.Equal(a.AllocationUtility!.Value, b.AllocationUtility!.Value, 12);
        }
    }

    // Item 5: a caller-selected partial or empty component set is a scoped objective, never the full objective.
    [Fact]
    public void A_partial_or_empty_required_component_set_is_labelled_scoped_not_full()
    {
        var configurations = new[] { OneBy180(Components(0.0m)), ThreeBy60(Components(0.4m)) };
        var empty = PlacementConfigurationComparison.Compare(Products, configurations, "PHP", requiredComponents: []);
        Assert.Equal(PlacementComparisonStatuses.ScopedObjectiveOnly, empty.RankingStatus);
        Assert.Empty(empty.ObjectiveComponents);
        Assert.All(empty.Configurations, a => Assert.False(a.FullObjective));
        Assert.Equal(2, empty.Ranking.Count);   // allocation utility only: equal aggregates tie, ordinal id order

        var subset = PlacementConfigurationComparison.Compare(Products, configurations, "PHP",
            requiredComponents: [PlacementComparisonComponents.DistributedExposure]);
        Assert.Equal(PlacementComparisonStatuses.ScopedObjectiveOnly, subset.RankingStatus);
        Assert.Equal(new[] { "3x60", "1x180" }, subset.Ranking);
        Assert.All(subset.Configurations, a => Assert.False(a.FullObjective));

        // Invented component names are refused, both as requirements and as supplied values.
        Assert.Throws<ArgumentException>(() =>
            PlacementConfigurationComparison.Compare(Products, configurations, "PHP", requiredComponents: ["BRAND_LIFT"]));
        var invented = Components(0m);
        invented["BRAND_LIFT"] = 9m;
        Assert.Equal("UNKNOWN_COMPONENT", Single(OneBy180(invented)).Refusal);
    }

    [Fact]
    public void Infeasible_candidates_are_never_ranked_and_keep_their_refusal()
    {
        var bad = new PlacementConfiguration("bad", [P(0, (A, 120), (B, 60)) with { SlotAvailable = false }], Components(9m), Scope);
        var result = Compare(OneBy180(Components(0m)), bad);
        Assert.Equal(PlacementComparisonStatuses.Available, result.RankingStatus);
        Assert.Equal(new[] { "1x180" }, result.Ranking);
        Assert.Equal("SLOT_UNAVAILABLE", result.Configurations[1].Refusal);
    }

    // N15: components measured in different scopes are not ranked against each other.
    [Fact]
    public void Candidates_with_different_or_missing_metric_scopes_are_not_ranked()
    {
        var other = ThreeBy60(Components(0.4m)) with { MetricScope = "OTHER_WINDOW" };
        Assert.Equal(PlacementComparisonStatuses.IncomparableMetric, Compare(OneBy180(Components(0m)), other).RankingStatus);
        var none = ThreeBy60(Components(0.4m)) with { MetricScope = null };
        var result = Compare(OneBy180(Components(0m)) with { MetricScope = null }, none);
        Assert.Equal(PlacementComparisonStatuses.IncomparableMetric, result.RankingStatus);
        Assert.Empty(result.Ranking);
    }

    // N01, N02, N18: the shared duration and count rules apply; inputs are bounded before enumeration.
    [Fact]
    public void Each_sold_placement_is_30_to_300_seconds_the_total_at_most_300_and_inputs_are_bounded()
    {
        Assert.Equal("INVALID_PLACEMENT_CAPACITY", Single(new("short", [P(0, (A, 29)), P(100, (A, 40))])).Refusal);
        Assert.Equal("TOTAL_DURATION_OUT_OF_RANGE", Single(new("long", [P(0, (A, 180)), P(300, (B, 121))])).Refusal);
        Assert.True(Single(new("edge", [P(0, (A, 30)), P(100, (B, 270))])).Eligible);
        var ten = Enumerable.Range(0, 10).Select(i => P(i * 30, (A, 30))).ToArray();
        Assert.True(Single(new("ten", ten)).Eligible);
        Assert.Throws<ArgumentException>(() => Compare(new PlacementConfiguration("eleven", [.. ten, P(300, (B, 30))])));
        Assert.Throws<ArgumentException>(() => PlacementConfigurationComparison.Compare(Products,
            Enumerable.Range(0, 11).Select(i => new PlacementConfiguration("c" + i, [P(0, (A, 60))])).ToArray(), "PHP"));
        var tooManyFormats = P(0, (A, 60)) with { ApprovedFormats = Enumerable.Range(0, 33).Select(i => "F" + i).ToArray() };
        Assert.Equal("INVALID_PLACEMENT_INPUT", Single(new("formats", [tooManyFormats])).Refusal);
    }

    // N03, N04, N05: duplicate slots and supplied capacity; missing capacity is UNKNOWN, never the requested duration.
    [Fact]
    public void Duplicate_slots_and_capacity_overruns_are_refused_and_missing_capacity_is_unknown()
    {
        var p = P(0, (A, 60));
        Assert.Equal("INVALID_PLACEMENT_CAPACITY", Single(new("dup", [p, p with { StartSecond = 100 }])).Refusal);
        Assert.Equal("INVALID_PLACEMENT_CAPACITY", Single(new("cap59", [p with { CapacitySeconds = 59 }])).Refusal);
        Assert.True(Single(new("cap60", [p with { CapacitySeconds = 60 }])).Eligible);
        var missing = Single(new("capnull", [p with { CapacitySeconds = null }]));
        Assert.True(missing.Feasible);
        Assert.False(missing.Eligible);
        Assert.Equal(new[] { "CAPACITY:" + p.SlotId.ToString("D") }, missing.UnknownConstraints);
    }

    // T01-T05, N08, N09, N12: half-open intervals per declared exclusive resource.
    [Fact]
    public void Timing_conflicts_only_on_the_same_declared_resource_with_half_open_intervals()
    {
        Assert.True(Single(new("T01", [P(0, (A, 60)), P(60, (B, 60))])).Eligible);
        Assert.Equal("TIMING_OVERLAP", Single(new("T02", [P(0, (A, 60)), P(59, (B, 60))])).Refusal);
        // N12/T03: identical times on explicitly independent resources are not a conflict.
        Assert.True(Single(new("T03", [P(0, (A, 60)), P(0, (B, 60)) with { ResourceId = "R2" }])).Eligible);
        // N09/T04: distinct slot ids do not erase a conflict on the same resource.
        var t04 = new PlacementConfiguration("T04", [P(0, (A, 60)), P(10, (B, 30))]);
        Assert.Equal("TIMING_OVERLAP", Single(t04).Refusal);
        // T05: [-60,0) does not overlap [0,60), but falls outside the supplied window [0,1800).
        Assert.Equal("OUTSIDE_ELIGIBLE_WINDOW", Single(new("T05", [P(0, (A, 60)), P(-60, (B, 60))])).Refusal);

        var windowed = P(100, (A, 60)) with { WindowStartSecond = 100, WindowEndSecond = 160 };
        Assert.True(Single(new("exact", [windowed])).Eligible);
        Assert.Equal("OUTSIDE_ELIGIBLE_WINDOW", Single(new("late", [windowed with { WindowEndSecond = 159 }])).Refusal);
        Assert.Equal("OUTSIDE_ELIGIBLE_WINDOW", Single(new("early", [windowed with { WindowStartSecond = 101 }])).Refusal);
        Assert.Equal("INVALID_TIMING", Single(new("reversed", [windowed with { WindowStartSecond = 200 }])).Refusal);
    }

    // Item 3: start + duration is computed in 64 bits, so an end past int.MaxValue cannot wrap into the window.
    [Fact]
    public void A_start_near_int_max_cannot_wrap_around_the_window_end()
    {
        var p = P(0, (A, 30)) with { StartSecond = int.MaxValue - 10, WindowStartSecond = 0, WindowEndSecond = int.MaxValue };
        Assert.Equal("OUTSIDE_ELIGIBLE_WINDOW", Single(new("wrap", [p])).Refusal);
        var fits = p with { StartSecond = int.MaxValue - 30 };
        Assert.True(Single(new("fits", [fits])).Eligible);
    }

    // N06, N07, N10, N11: supplied refusals are hard failures; format approval and duration approval are distinct.
    [Fact]
    public void Supplied_refusals_of_availability_consent_exclusivity_format_and_duration_are_hard_failures()
    {
        var p = P(0, (A, 60));
        Assert.Equal("SLOT_UNAVAILABLE", Single(new("u", [p with { SlotAvailable = false }])).Refusal);
        Assert.Equal("CREATOR_CONSENT_REFUSED", Single(new("c", [p with { CreatorConsent = false }])).Refusal);
        Assert.Equal("EXCLUSIVITY_CONFLICT", Single(new("x", [p with { ExclusivityClear = false }])).Refusal);
        Assert.Equal("FORMAT_NOT_APPROVED", Single(new("f", [p with { Format = "SYNTHETIC_AUDIO" }])).Refusal);
        Assert.Equal("DURATION_NOT_APPROVED", Single(new("d", [p with { ApprovedDurations = [30, 180] }])).Refusal);
        // A generous capacity or an approved duration is not format approval.
        var durationOnly = Single(new("durationOnly", [p with { ApprovedFormats = null, CapacitySeconds = 300 }]));
        Assert.Equal(new[] { "APPROVED_FORMAT:" + p.SlotId.ToString("D") }, durationOnly.UnknownConstraints);
    }

    [Fact]
    public void Unknown_constraints_are_reported_not_assumed()
    {
        var p = P(0, (A, 60)) with
        {
            SlotAvailable = null, CreatorConsent = null, ExclusivityClear = null, Format = null, ApprovedDurations = null,
            StartSecond = null,
        };
        var result = Compare(new PlacementConfiguration("unknown", [p], Components(0m), Scope), OneBy180(Components(0m)));
        var unknown = result.Configurations[0];
        Assert.True(unknown.Feasible);
        Assert.False(unknown.Eligible);
        var id = p.SlotId.ToString("D");
        Assert.Equal(new[]
        {
            "SLOT_AVAILABILITY:" + id, "CREATOR_CONSENT:" + id, "EXCLUSIVITY:" + id, "APPROVED_FORMAT:" + id,
            "APPROVED_DURATION:" + id, "TIMING:" + id,
        }, unknown.UnknownConstraints);
        // Different allocations are not compared even though both are feasible.
        Assert.Equal(PlacementComparisonStatuses.AllocationDiffers, result.RankingStatus);

        var window = Single(new("nowindow", [P(0, (A, 60)) with { WindowStartSecond = null }]));
        Assert.Contains(window.UnknownConstraints, u => u.StartsWith("ELIGIBLE_WINDOW:", StringComparison.Ordinal));
        // A timed placement with no declared resource cannot be ruled out of overlap.
        var noResource = P(0, (A, 60)) with { ResourceId = null };
        var r = Single(new("noresource", [P(0, (B, 60)), noResource]));
        Assert.Equal(new[] { "RESOURCE:" + noResource.SlotId.ToString("D") }, r.UnknownConstraints);

        var sameButUnknown = Compare(OneBy180(Components(0m)),
            new PlacementConfiguration("3x60u", ThreeBy60().Placements.Select((x, i) => i == 0 ? x with { ExclusivityClear = null } : x).ToArray(),
                Components(0m), Scope));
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

    // Item 4: every supplied amount is validated, even after a missing or overflowing earlier entry.
    [Fact]
    public void Every_price_and_cost_is_validated_and_missing_or_overflowing_totals_are_not_invented()
    {
        var p = P(0, (A, 60));
        var missing = Single(new("m", [p with { PriceMinor = null }]));
        Assert.Null(missing.Money.PlacementPriceMinor);
        Assert.Equal(PortfolioStatuses.MissingEmpiricalInput, missing.Money.PriceStatus);
        Assert.Equal("INVALID_PRICE:0", Single(new("n", [p with { PriceMinor = -1 }])).Refusal);
        Assert.Equal("INVALID_PRICE:1", Single(new("hidden", [p with { PriceMinor = null }, P(100, (B, 60)) with { PriceMinor = -5 }])).Refusal);
        Assert.Equal("INVALID_PRICE:2", Single(new("afterOverflow",
            [p with { PriceMinor = long.MaxValue }, P(100, (B, 60)) with { PriceMinor = 1 }, P(200, (A, 30)) with { PriceMinor = -1 }])).Refusal);
        var overflow = Single(new("o", [p with { PriceMinor = long.MaxValue }, P(100, (B, 60)) with { PriceMinor = 1 }]));
        Assert.Null(overflow.Money.PlacementPriceMinor);
        Assert.Equal(PortfolioStatuses.OutOfRange, overflow.Money.PriceStatus);
        CostLine Line(long amount) => new("PRODUCTION", "synthetic", amount, "PHP", "SYNTHETIC_TEST_ONLY", true);
        Assert.Equal("INVALID_CONFIGURATION_COST:1",
            Single(new("cost", [p], ConfigurationCosts: [Line(long.MaxValue), Line(-1)])).Refusal);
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
        var infeasible = Compare(new PlacementConfiguration("x", [P(0, (A, 60)) with { SlotAvailable = false }]));
        Assert.Equal(PlacementComparisonStatuses.NoFeasibleConfiguration, infeasible.RankingStatus);
    }
}

// Factory reference 7665776072 (SYNTHETIC_TEST_ONLY): configuration-level money through the existing settlement engine.
public sealed class PlacementConfigurationMoneyTests
{
    private static readonly Guid A = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    private static readonly PortfolioProduct[] Products = [new(A, 8m, 0.0231049060186648436472410707m, 30, 180), new(B, 4m, 0.0231049060186648436472410707m, 30, 90)];
    private static readonly PlacementSettlementTerms Terms = new(2250, new CommissionPolicy(2000, 2500));
    private static readonly TaxBasis Tax = new("PH-SYNTHETIC", 1200, "SYNTHETIC_TEST_ONLY", true);
    private static readonly CostLine[] Shared =
    [
        new("PRODUCTION", "synthetic production", 600, "PHP", "SYNTHETIC_TEST_ONLY", true),
        new("MEDIA", "synthetic external distribution", 120, "PHP", "SYNTHETIC_TEST_ONLY", true),
        new("THIRD_PARTY", "synthetic external fee", 80, "PHP", "SYNTHETIC_TEST_ONLY", true),
    ];

    private static ConfigurationPlacement P(int slot, int start, long price, params (Guid Id, int Seconds)[] segments)
    {
        var duration = segments.Sum(s => s.Seconds);
        return new(Guid.Parse($"00000000-0000-4000-8000-{slot:D12}"), duration,
            segments.Select(s => new PortfolioSegment(s.Id, s.Seconds)).ToArray(), duration, "R", start, 0, 1800,
            true, true, true, "SYNTHETIC_VIDEO", ["SYNTHETIC_VIDEO"], [duration], price);
    }

    private static PlacementConfiguration C180() => new("C180", [P(1, 0, 18_000, (A, 120), (B, 60))], ConfigurationCosts: Shared);
    private static PlacementConfiguration D3x60() => new("D3x60",
        [P(2, 0, 6_000, (A, 60)), P(3, 120, 6_000, (B, 60)), P(4, 240, 6_000, (A, 60))], ConfigurationCosts: Shared);
    private static PlacementConfiguration D6x30() => new("D6x30",
        [P(5, 0, 3_000, (A, 30)), P(6, 60, 3_000, (A, 30)), P(7, 120, 3_000, (B, 30)), P(8, 180, 3_000, (A, 30)),
         P(9, 240, 3_000, (B, 30)), P(10, 300, 3_000, (A, 30))], ConfigurationCosts: Shared);

    // N16: configuration costs are added once; ALPHA is inside placement revenue and not added again.
    [Fact]
    public void Configuration_costs_are_added_once_and_each_placement_is_settled_by_the_existing_engine()
    {
        var result = PlacementConfigurationComparison.Compare(Products, [C180(), D3x60(), D6x30()], "PHP", settlement: Terms, tax: Tax);
        Assert.True(result.SameProductAllocation);
        Assert.All(result.Configurations, a =>
        {
            Assert.True(a.Eligible, a.Refusal);
            var m = a.Money;
            Assert.Equal(18_000L, m.PlacementPriceMinor);
            Assert.Equal(4_050L, m.AlphaMinor);
            Assert.Equal(13_950L, m.CreatorMinor);
            Assert.Equal(PortfolioStatuses.Available, m.SettlementStatus);
            Assert.Equal(800L, m.ConfigurationCostMinor);       // 600 + 120 + 80, never times the placement count
            Assert.Equal(18_800L, m.SubtotalMinor);
            Assert.Equal(2_256L, m.TaxMinor);
            Assert.Equal(21_056L, m.AllInMinor);
            Assert.Equal(PortfolioStatuses.Available, m.AllInStatus);
        });
    }

    // N17: per-placement rounding is retained; the aggregate is never re-settled to force equality.
    [Fact]
    public void Independently_settled_placements_keep_their_own_rounding()
    {
        var one = new PlacementConfiguration("one", [P(11, 0, 102, (A, 120), (B, 60))]);
        var six = new PlacementConfiguration("six",
        [
            P(12, 0, 17, (A, 30)), P(13, 60, 17, (A, 30)), P(14, 120, 17, (B, 30)), P(15, 180, 17, (A, 30)),
            P(16, 240, 17, (B, 30)), P(17, 300, 17, (A, 30)),
        ]);
        var result = PlacementConfigurationComparison.Compare(Products, [one, six], "PHP", settlement: Terms);
        Assert.Equal(102L, result.Configurations[0].Money.PlacementPriceMinor);
        Assert.Equal(22L, result.Configurations[0].Money.AlphaMinor);
        Assert.Equal(80L, result.Configurations[0].Money.CreatorMinor);
        Assert.Equal(102L, result.Configurations[1].Money.PlacementPriceMinor);
        Assert.Equal(24L, result.Configurations[1].Money.AlphaMinor);
        Assert.Equal(78L, result.Configurations[1].Money.CreatorMinor);
    }

    // N15: no exchange-rate conversion; missing or unverified tax and cost evidence leaves totals unavailable.
    [Fact]
    public void Foreign_currency_costs_are_refused_and_unverified_evidence_leaves_the_all_in_total_unavailable()
    {
        var foreign = C180() with { ConfigurationCosts = [Shared[0], Shared[1] with { CurrencyCode = "USD" }] };
        var refused = Assert.Single(PlacementConfigurationComparison.Compare(Products, [foreign], "PHP", settlement: Terms, tax: Tax).Configurations);
        Assert.Equal("CONFIGURATION_COST_CURRENCY_MISMATCH:1", refused.Refusal);

        var noTax = Assert.Single(PlacementConfigurationComparison.Compare(Products, [C180()], "PHP", settlement: Terms).Configurations);
        Assert.Equal(18_800L, noTax.Money.SubtotalMinor);
        Assert.Null(noTax.Money.TaxMinor);
        Assert.Null(noTax.Money.AllInMinor);
        Assert.Equal(PortfolioStatuses.MissingEmpiricalInput, noTax.Money.AllInStatus);

        var unverified = C180() with { ConfigurationCosts = [Shared[0] with { Verified = false }] };
        var u = Assert.Single(PlacementConfigurationComparison.Compare(Products, [unverified], "PHP", settlement: Terms, tax: Tax).Configurations);
        Assert.Null(u.Money.AllInMinor);
        Assert.Equal(PortfolioStatuses.MissingEmpiricalInput, u.Money.AllInStatus);

        var noTerms = Assert.Single(PlacementConfigurationComparison.Compare(Products, [C180()], "PHP", tax: Tax).Configurations);
        Assert.Null(noTerms.Money.AlphaMinor);
        Assert.Equal(PortfolioStatuses.NotSupplied, noTerms.Money.SettlementStatus);
        Assert.Equal(21_056L, noTerms.Money.AllInMinor);
    }

    // Executive 7668136041 / Factory 7668190892: unknown cost scope is not "no costs".
    [Fact]
    public void Omitted_configuration_costs_leave_the_all_in_total_unavailable_but_an_explicit_empty_list_does_not()
    {
        var omitted = C180() with { ConfigurationCosts = null };
        var empty = C180() with { Id = "C180-empty", ConfigurationCosts = [] };
        var result = PlacementConfigurationComparison.Compare(Products, [omitted, empty], "PHP", settlement: Terms, tax: Tax);

        var o = result.Configurations[0].Money;
        Assert.Equal(18_000L, o.PlacementPriceMinor);          // independently known price and split are preserved
        Assert.Equal(4_050L, o.AlphaMinor);
        Assert.Equal(13_950L, o.CreatorMinor);
        Assert.Null(o.ConfigurationCostMinor);
        Assert.Equal(PortfolioStatuses.NotSupplied, o.ConfigurationCostStatus);
        Assert.Null(o.SubtotalMinor);
        Assert.Null(o.TaxMinor);
        Assert.Null(o.AllInMinor);
        Assert.Equal(PortfolioStatuses.NotSupplied, o.AllInStatus);

        var e = result.Configurations[1].Money;
        Assert.Equal(0L, e.ConfigurationCostMinor);
        Assert.Equal(PortfolioStatuses.Available, e.ConfigurationCostStatus);
        Assert.Equal(18_000L, e.SubtotalMinor);
        Assert.Equal(2_160L, e.TaxMinor);                        // 12% of 18,000, half-up
        Assert.Equal(20_160L, e.AllInMinor);
        Assert.Equal(PortfolioStatuses.Available, e.AllInStatus);
    }

    // Placement revenue is already in each placement price; a CREATOR_PLACEMENT cost line would count it twice.
    [Fact]
    public void A_placement_cost_line_at_configuration_level_is_refused_not_counted_twice()
    {
        var duplicate = C180() with
        {
            ConfigurationCosts = [.. Shared, new CostLine("CREATOR_PLACEMENT", "same placement again", 18_000, "PHP", "SYNTHETIC_TEST_ONLY", true)],
        };
        var a = Assert.Single(PlacementConfigurationComparison.Compare(Products, [duplicate], "PHP", settlement: Terms, tax: Tax).Configurations);
        Assert.False(a.Feasible);
        Assert.Equal("PLACEMENT_COST_COUNTED_TWICE:3", a.Refusal);
        Assert.Null(a.Money.AllInMinor);
        // The N16 reference itself is unchanged.
        var reference = Assert.Single(PlacementConfigurationComparison.Compare(Products, [C180()], "PHP", settlement: Terms, tax: Tax).Configurations);
        Assert.Equal(21_056L, reference.Money.AllInMinor);
    }

    [Fact]
    public void An_infeasible_minor_unit_split_is_reported_from_the_existing_engine_not_rounded_away()
    {
        var tiny = new PlacementConfiguration("tiny", [P(18, 0, 1, (A, 120), (B, 60))]);
        var a = Assert.Single(PlacementConfigurationComparison.Compare(Products, [tiny], "PHP", settlement: Terms).Configurations);
        Assert.Equal(PlacementSettlement.CommissionInfeasible, a.Money.SettlementStatus);
        Assert.Null(a.Money.AlphaMinor);
    }
}
