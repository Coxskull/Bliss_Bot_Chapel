using Bliss.Domain.Commercial;
using Bliss.Domain.Economics;
using Xunit;

namespace Bliss.Tests.Domain;

// AGM-015 T03 section 15: bounded finite temporal inventory planning. Every resource, window, commitment, price,
// floor, score and shadow price is SYNTHETIC_TEST_ONLY caller-supplied input; nothing is reserved or written.
public sealed class InventoryPlannerTests
{
    private static readonly PlacementSettlementTerms Terms = new(2250, new CommissionPolicy(2000, 2500));
    private const string Scope = "SYNTHETIC_UTILITY";
    private static readonly TaxBasis NoTax = new("SYNTHETIC", 0, "SYNTHETIC_TEST_ONLY", true);

    private static Guid Slot(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:D12}");

    private static InventoryCandidate C(string id, int slot, int start, int duration, long price, decimal score,
        string resource = "R", long floor = 0) =>
        new(id, Slot(slot), resource, start, duration, true, true, true, price, floor, score, false, 300, true);

    private static InventoryWindow W(int? eligible = 1800, string resource = "R", IReadOnlyList<CommittedInterval>? commitments = null,
        decimal? shadow = null, string? shadowScope = Scope, int start = 0, int end = 1800) =>
        new(resource, start, end, eligible, commitments ?? [], shadow, shadowScope);

    private static InventoryPlanResult Plan(IReadOnlyList<InventoryCandidate> candidates, IReadOnlyList<InventoryWindow>? windows = null,
        long? budget = 1_000_000, TaxBasis? tax = null, PlacementSettlementTerms? terms = null, int exactLimit = InventoryPlanner.MaximumExactCandidates) =>
        InventoryPlanner.Plan(candidates, windows ?? [W()], "PHP", budget, terms ?? Terms, Scope, tax ?? NoTax, exactLimit);

    [Fact]
    public void Exact_capacity_boundary_is_inclusive_and_one_second_less_drops_a_candidate()
    {
        var both = new[] { C("a", 1, 0, 60, 10_000, 5m), C("b", 2, 100, 60, 10_000, 4m) };
        var at = Plan(both, [W(120)]);
        Assert.Equal(InventoryPlanStatuses.Planned, at.Status);
        Assert.Equal(InventoryPlanMethods.Exact, at.Method);
        Assert.Equal(new[] { "a", "b" }, at.Selected);
        Assert.Equal(9m, at.Objective);

        var under = Plan(both, [W(119)]);
        Assert.Equal(new[] { "a" }, under.Selected);
        Assert.Equal(5m, under.Objective);
    }

    [Fact]
    public void Existing_commitments_reduce_available_seconds_and_block_overlapping_candidates()
    {
        var commitment = new CommittedInterval(0, 60);
        var candidates = new[] { C("overlap", 1, 30, 60, 10_000, 9m), C("a", 2, 100, 60, 10_000, 5m), C("b", 3, 200, 60, 10_000, 4m) };
        var result = Plan(candidates, [W(180, commitments: [commitment])]);
        Assert.Equal("OVERLAPS_EXISTING_COMMITMENT", result.Candidates.Single(c => c.CandidateId == "overlap").Refusal);
        // 180 eligible - 60 committed = 120 available: both 60s candidates fit, a third would not.
        Assert.Equal(new[] { "a", "b" }, result.Selected);
        var tight = Plan(candidates, [W(179, commitments: [commitment])]);
        Assert.Equal(new[] { "a" }, tight.Selected);
        var overlappingCommitments = Plan([C("a", 1, 300, 60, 10_000, 5m)], [W(1800, commitments: [new(0, 60), new(30, 90)])]);
        Assert.Equal("INVALID_COMMITMENT", overlappingCommitments.Candidates[0].Refusal);
    }

    [Fact]
    public void Alternative_candidates_for_one_slot_select_at_most_one()
    {
        var result = Plan([C("s1-30", 1, 0, 30, 5_000, 3m), C("s1-60", 1, 0, 60, 9_000, 5m), C("s1-60-late", 1, 300, 60, 9_000, 4m)]);
        Assert.Equal(new[] { "s1-60" }, result.Selected);
    }

    [Fact]
    public void Overlap_is_refused_on_the_same_resource_and_allowed_on_independent_resources()
    {
        var same = Plan([C("a", 1, 0, 60, 10_000, 5m), C("b", 2, 59, 60, 10_000, 4m)]);
        Assert.Equal(new[] { "a" }, same.Selected);
        var touching = Plan([C("a", 1, 0, 60, 10_000, 5m), C("b", 2, 60, 60, 10_000, 4m)]);
        Assert.Equal(new[] { "a", "b" }, touching.Selected);
        var independent = Plan([C("a", 1, 0, 60, 10_000, 5m), C("b", 2, 0, 60, 10_000, 4m, resource: "R2")], [W(), W(resource: "R2")]);
        Assert.Equal(new[] { "a", "b" }, independent.Selected);
    }

    [Fact]
    public void Budget_is_exact_and_creator_floors_are_enforced_by_the_existing_settlement_engine()
    {
        var candidates = new[] { C("a", 1, 0, 60, 10_000, 5m), C("b", 2, 100, 60, 10_000, 4m) };
        Assert.Equal(new[] { "a", "b" }, Plan(candidates, budget: 20_000).Selected);
        var oneShort = Plan(candidates, budget: 19_999);
        Assert.Equal(new[] { "a" }, oneShort.Selected);
        Assert.Equal(9_999L, oneShort.BudgetRemainingMinor);
        Assert.Equal(InventoryPlanStatuses.NoFeasibleSelection, Plan(candidates, budget: 9_999).Status);
        Assert.Equal(InventoryPlanStatuses.NoFeasibleSelection, Plan(candidates, budget: 0).Status);

        // 10,000 at 22.5% leaves the creator 7,750: a 7,751 floor is refused, 7,750 is the boundary.
        var floor = Plan([C("f", 1, 0, 60, 10_000, 5m, floor: 7_751), C("ok", 2, 100, 60, 10_000, 4m, floor: 7_750)]);
        Assert.Equal(PlacementSettlement.CreatorBelowFloor, floor.Candidates.Single(c => c.CandidateId == "f").Refusal);
        Assert.Equal(new[] { "ok" }, floor.Selected);
        Assert.Equal(2_250L, floor.AlphaMinor);
        Assert.Equal(7_750L, floor.CreatorMinor);
    }

    [Fact]
    public void Each_selected_placement_keeps_its_own_settlement_rounding()
    {
        var single = Plan([C("one", 1, 0, 180, 102, 6m)]);
        Assert.Equal(22L, single.AlphaMinor);
        Assert.Equal(80L, single.CreatorMinor);
        var six = Plan(Enumerable.Range(0, 6).Select(i => C("p" + i, 10 + i, i * 60, 30, 17, 1m)).ToArray());
        Assert.Equal(6, six.Selected.Count);
        Assert.Equal(102L, six.TotalPriceMinor);
        Assert.Equal(24L, six.AlphaMinor);   // 6 x 4, never re-settled as one 102
        Assert.Equal(78L, six.CreatorMinor);
    }

    [Fact]
    public void Unknown_inputs_are_distinct_from_no_feasible_selection_and_from_zero_value()
    {
        Assert.Equal(InventoryPlanStatuses.MissingBudget, Plan([C("a", 1, 0, 60, 10_000, 5m)], budget: null).Status);

        var unknownConsent = C("u", 1, 0, 60, 10_000, 5m) with { CreatorConsent = null };
        var unknown = Plan([unknownConsent]);
        Assert.Equal(InventoryPlanStatuses.UnknownInput, unknown.Status);
        Assert.Null(unknown.Objective);
        Assert.Equal(new[] { "CREATOR_CONSENT" }, unknown.Candidates[0].Unknown);

        var refused = Plan([C("x", 1, 0, 60, 10_000, 5m) with { CreatorConsent = false }]);
        Assert.Equal(InventoryPlanStatuses.NoFeasibleSelection, refused.Status);

        var mixed = Plan([unknownConsent, C("k", 2, 100, 60, 10_000, 4m)]);
        Assert.Equal(InventoryPlanStatuses.PlannedExcludingUnknown, mixed.Status);
        Assert.Equal(new[] { "k" }, mixed.Selected);

        var zero = Plan([C("z", 1, 0, 60, 10_000, 0m)]);
        Assert.Equal(InventoryPlanStatuses.EmptyNoPositiveValue, zero.Status);
        Assert.Equal(0m, zero.Objective);
        Assert.Empty(zero.Selected);

        var unknownCapacity = Plan([C("a", 1, 0, 60, 10_000, 5m)], [W(null)]);
        Assert.Equal(new[] { "WINDOW_CAPACITY" }, unknownCapacity.Candidates[0].Unknown);
        var unknownCommitments = Plan([C("a", 1, 0, 60, 10_000, 5m)], [new InventoryWindow("R", 0, 1800, 1800, null)]);
        Assert.Equal(new[] { "COMMITMENTS" }, unknownCommitments.Candidates[0].Unknown);
        var unknownFloorScorePrice = Plan([C("a", 1, 0, 60, 10_000, 5m) with { CreatorFloorMinor = null, Score = null, PriceMinor = null }]);
        Assert.Equal(new[] { "PRICE", "CREATOR_FLOOR", "SCORE" }, unknownFloorScorePrice.Candidates[0].Unknown);
    }

    [Fact]
    public void Ties_break_by_lower_price_then_ordinal_ids_and_input_order_is_irrelevant()
    {
        var cheaper = Plan([C("b", 1, 0, 60, 9_000, 5m), C("a", 2, 0, 60, 10_000, 5m)]);
        Assert.Equal(new[] { "b" }, cheaper.Selected);
        var samePrice = Plan([C("b", 1, 0, 60, 10_000, 5m), C("a", 2, 0, 60, 10_000, 5m)]);
        Assert.Equal(new[] { "a" }, samePrice.Selected);

        var set = Fixture();
        var forward = Plan(set, Windows());
        var reversed = Plan(Enumerable.Reverse(set).ToArray(), Enumerable.Reverse(Windows()).ToArray());
        Assert.Equal(forward.Selected, reversed.Selected);
        Assert.Equal(forward.Objective, reversed.Objective);
        Assert.Equal(forward.Candidates.Select(c => (c.CandidateId, c.NetScore)), reversed.Candidates.Select(c => (c.CandidateId, c.NetScore)));
    }

    [Fact]
    public void A_compatible_shadow_price_is_subtracted_once_and_never_from_a_score_that_already_includes_it()
    {
        var window = W(shadow: 0.01m);
        var plain = Plan([C("a", 1, 0, 60, 10_000, 5m)], [window]);
        Assert.Equal(0.60m, plain.Candidates[0].OpportunityCost);
        Assert.Equal(4.40m, plain.Candidates[0].NetScore);
        Assert.Equal(4.40m, plain.Objective);

        var included = Plan([C("a", 1, 0, 60, 10_000, 5m) with { ScoreIncludesOpportunityCost = true }], [window]);
        Assert.Null(included.Candidates[0].OpportunityCost);
        Assert.Equal(5m, included.Objective);

        // A shadow price in another unit is not converted; the candidate is unknown, not silently unpenalised.
        var incompatible = Plan([C("a", 1, 0, 60, 10_000, 5m)], [W(shadow: 0.01m, shadowScope: "OTHER_UNIT")]);
        Assert.Equal(new[] { "SHADOW_PRICE_SCOPE" }, incompatible.Candidates[0].Unknown);
        Assert.Equal(InventoryPlanStatuses.UnknownInput, incompatible.Status);

        // A shadow price large enough to outweigh the score removes the candidate from the plan.
        var costly = Plan([C("a", 1, 0, 60, 10_000, 5m)], [W(shadow: 0.1m)]);
        Assert.Equal(InventoryPlanStatuses.EmptyNoPositiveValue, costly.Status);
    }

    [Fact]
    public void Exhaustive_search_matches_an_independent_brute_force_oracle()
    {
        var candidates = Fixture();
        var windows = Windows();
        foreach (var budget in new long[] { 0, 9_000, 20_000, 35_000, 60_000, 1_000_000 })
        {
            var plan = Plan(candidates, windows, budget);
            var (ids, objective) = Oracle(candidates, windows, budget);
            Assert.Equal(InventoryPlanMethods.Exact, plan.Method == InventoryPlanMethods.None ? InventoryPlanMethods.Exact : plan.Method);
            Assert.Equal(ids, plan.Selected);
            if (ids.Count > 0) Assert.Equal(objective, plan.Objective);
            if (ids.Count > 0) AssertFeasible(candidates, windows, budget, plan);
        }
    }

    [Fact]
    public void Above_the_exact_bound_the_fallback_is_feasible_deterministic_and_labelled_not_proven_optimal()
    {
        var many = Enumerable.Range(0, 20).Select(i => C("c" + i.ToString("D2"), i + 1, i * 50, 60, 10_000 + i * 100, 1m + i % 5)).ToArray();
        var plan = Plan(many, [W(600)], budget: 70_000);
        Assert.Equal(InventoryPlanMethods.BoundedFallback, plan.Method);
        Assert.Equal(InventoryPlanStatuses.Planned, plan.Status);
        Assert.NotEmpty(plan.Selected);
        AssertFeasible(many, [W(600)], 70_000, plan);
        Assert.Equal(plan.Selected, Plan(Enumerable.Reverse(many).ToArray(), [W(600)], budget: 70_000).Selected);
    }

    // Factory 7669243165 hand-derived fixtures: the budget is compared with the all-in amount at a verified tax basis.
    [Fact]
    public void The_budget_is_compared_with_the_all_in_amount_and_a_missing_tax_basis_plans_nothing()
    {
        var terms = new PlacementSettlementTerms(2000, new CommissionPolicy(2000, 2500));
        var tax = new TaxBasis("SYNTHETIC", 1250, "SYNTHETIC_TEST_ONLY", true);
        var candidate = C("p", 1, 0, 60, 1_004, 5m, floor: 803);
        // Settle 1,004 at 20.00% within [20.00%, 25.00%]: alpha ceil(200.8) = 201, creator 803.
        var fits = Plan([candidate], tax: tax, terms: terms, budget: 1_130);
        Assert.Equal(new[] { "p" }, fits.Selected);
        Assert.Equal(201L, fits.AlphaMinor);
        Assert.Equal(803L, fits.CreatorMinor);
        Assert.Equal(1_004L, fits.TotalPriceMinor);
        Assert.Equal(126L, fits.TaxMinor);       // 12.5% of 1,004 = 125.5, half-up
        Assert.Equal(1_130L, fits.AllInMinor);
        Assert.Equal(0L, fits.BudgetRemainingMinor);
        Assert.Equal(InventoryPlanStatuses.NoFeasibleSelection, Plan([candidate], tax: tax, terms: terms, budget: 1_129).Status);
        Assert.Equal(PlacementSettlement.CreatorBelowFloor,
            Plan([candidate with { CreatorFloorMinor = 804 }], tax: tax, terms: terms).Candidates[0].Refusal);

        var missing = InventoryPlanner.Plan([candidate], [W()], "PHP", 10_000, terms, Scope);
        Assert.Equal(InventoryPlanStatuses.MissingTax, missing.Status);
        Assert.Empty(missing.Selected);
        var unverified = Plan([candidate], tax: tax with { Verified = false }, terms: terms);
        Assert.Equal(InventoryPlanStatuses.MissingTax, unverified.Status);
    }

    // Factory 7669243165 knapsack: the exact search finds B + C = 12; greedy picks A = 10 and says so.
    [Fact]
    public void A_knapsack_where_greedy_is_suboptimal_is_solved_exactly_and_the_fallback_is_labelled()
    {
        var items = new[] { C("A", 1, 0, 60, 60, 10m), C("B", 2, 100, 60, 50, 6m), C("C", 3, 200, 60, 50, 6m) };
        var exact = Plan(items, budget: 100);
        Assert.Equal(InventoryPlanMethods.Exact, exact.Method);
        Assert.Equal(new[] { "B", "C" }, exact.Selected);
        Assert.Equal(12m, exact.Objective);
        var fallback = Plan(items, budget: 100, exactLimit: 0);
        Assert.Equal(InventoryPlanMethods.BoundedFallback, fallback.Method);
        Assert.Equal(new[] { "A" }, fallback.Selected);
        Assert.Equal(10m, fallback.Objective);
    }

    // Factory 7669243165: a four-way tie selects the same candidate under every permutation.
    [Fact]
    public void A_four_way_tie_selects_the_same_candidate_in_all_24_permutations()
    {
        var tied = new[] { C("A", 1, 0, 60, 1_000, 5m), C("B", 2, 0, 60, 1_000, 5m), C("C", 3, 0, 60, 1_000, 5m), C("D", 4, 0, 60, 1_000, 5m) };
        static IEnumerable<InventoryCandidate[]> Permute(InventoryCandidate[] xs) => xs.Length <= 1 ? new[] { xs }
            : xs.SelectMany((x, i) => Permute(xs.Where((_, j) => j != i).ToArray()).Select(rest => new[] { x }.Concat(rest).ToArray()));
        var permutations = Permute(tied).ToArray();
        Assert.Equal(24, permutations.Length);
        Assert.All(permutations, p => Assert.Equal(new[] { "A" }, Plan(p).Selected));
    }

    // alpha7auto AGM-BRIDGE-EXECUTION-001 (7669372641) and executive 7669444602 item 3: adjacent half-open intervals on both
    // sides of an existing commitment, at the exact available-seconds boundary of one resource window.
    [Fact]
    public void Candidates_touching_an_existing_commitment_fit_exactly_at_the_window_capacity_boundary()
    {
        var commitment = new CommittedInterval(60, 120);
        var before = C("before", 1, 0, 60, 10_000, 5m);     // [0,60) ends where the commitment starts
        var after = C("after", 2, 120, 60, 10_000, 4m);     // [120,180) starts where it ends
        var both = Plan([before, after], [W(180, commitments: [commitment])]);
        Assert.Equal(new[] { "after", "before" }, both.Selected);   // 180 gross - 60 committed = 120 = 60 + 60
        Assert.Equal(InventoryPlanMethods.Exact, both.Method);
        Assert.Equal(new[] { "before" }, Plan([before, after], [W(179, commitments: [commitment])]).Selected);
        Assert.Equal(new[] { "before" }, Plan([before, after], [W(120, commitments: [commitment])]).Selected);   // 60 left: one fits exactly
        var overlapping = Plan([C("into", 1, 1, 60, 10_000, 5m)], [W(180, commitments: [commitment])]);
        Assert.Equal("OVERLAPS_EXISTING_COMMITMENT", overlapping.Candidates[0].Refusal);
    }

    // Executive 7669444602 item 1: commitment lengths and sums are 64-bit; an overcommitted window admits nothing.
    [Fact]
    public void Commitment_arithmetic_cannot_wrap_and_an_overcommitted_window_admits_nothing()
    {
        // int arithmetic would compute 1 - int.MinValue as negative and admit 60s into a window with zero capacity.
        var witness = Plan([C("x", 1, 1, 60, 10_000, 5m)],
            [W(0, commitments: [new(int.MinValue, 1)], start: int.MinValue, end: 100)]);
        Assert.Equal("WINDOW_OVERCOMMITTED", witness.Candidates[0].Refusal);
        Assert.Equal(InventoryPlanStatuses.NoFeasibleSelection, witness.Status);

        // Two commitments whose total exceeds int.MaxValue.
        var aggregate = Plan([C("y", 1, int.MaxValue - 100, 60, 10_000, 5m)],
            [W(int.MaxValue, commitments: [new(int.MinValue, 0), new(0, int.MaxValue - 200)], start: int.MinValue, end: int.MaxValue)]);
        Assert.Equal("WINDOW_OVERCOMMITTED", aggregate.Candidates[0].Refusal);

        // Gross capacity larger than the window span is invalid input.
        Assert.Throws<ArgumentException>(() => Plan([C("z", 1, 0, 60, 10_000, 5m)], [W(1801)]));
    }

    // Executive 7669444602 items 2 and 4: an empty or exact result over the known subset says so.
    [Fact]
    public void Empty_or_exact_results_over_the_known_subset_do_not_claim_more_than_they_establish()
    {
        var unknown = C("u", 1, 0, 60, 10_000, 9m) with { CreatorConsent = null };
        var emptyKnown = Plan([unknown, C("z", 2, 100, 60, 10_000, 0m)]);
        Assert.Equal(InventoryPlanStatuses.EmptyAmongKnown, emptyKnown.Status);
        Assert.Equal(InventoryPlanMethods.ExactAmongKnown, emptyKnown.Method);

        var partial = Plan([unknown, C("k", 2, 100, 60, 10_000, 4m)]);
        Assert.Equal(InventoryPlanStatuses.PlannedExcludingUnknown, partial.Status);
        Assert.Equal(InventoryPlanMethods.ExactAmongKnown, partial.Method);

        var complete = Plan([C("k", 2, 100, 60, 10_000, 4m)]);
        Assert.Equal(InventoryPlanMethods.Exact, complete.Method);
        Assert.Equal(InventoryPlanner.BudgetBasis, complete.BudgetBasis);
        Assert.Equal("PLACEMENT_PRICE_PLUS_TAX_EXCLUDING_SHARED_COSTS", complete.BudgetBasis);
    }

    // Executive 7669444602 item 3: slot capacity and format/duration approval are explicit, never inferred.
    [Fact]
    public void Slot_capacity_and_format_duration_approval_are_explicit_inputs()
    {
        var c = C("c", 1, 0, 60, 10_000, 5m);
        Assert.Equal("EXCEEDS_SLOT_CAPACITY", Plan([c with { SlotCapacitySeconds = 59 }]).Candidates[0].Refusal);
        Assert.Equal(new[] { "c" }, Plan([c with { SlotCapacitySeconds = 60 }]).Selected);
        Assert.Equal("FORMAT_OR_DURATION_NOT_APPROVED", Plan([c with { FormatAndDurationApproved = false }]).Candidates[0].Refusal);
        var unknown = Plan([c with { SlotCapacitySeconds = null, FormatAndDurationApproved = null }]);
        Assert.Equal(new[] { "SLOT_CAPACITY", "FORMAT_AND_DURATION_APPROVAL" }, unknown.Candidates[0].Unknown);
        // Invalid or contradictory slot capacity is invalid input, not a duration refusal (Factory 7669680423).
        Assert.Throws<ArgumentException>(() => Plan([c with { SlotCapacitySeconds = 0 }]));
        Assert.Throws<ArgumentException>(() => Plan([c with { SlotCapacitySeconds = 120 }, C("c2", 1, 300, 30, 5_000, 2m) with { SlotCapacitySeconds = 90 }]));
        // Slot capacity binds even when the resource window has room: a 90s alternative exceeds a 60s slot.
        var alternatives = Plan([c with { SlotCapacitySeconds = 60 }, C("c90", 1, 300, 90, 12_000, 9m) with { SlotCapacitySeconds = 60 }], [W(1800)]);
        Assert.Equal("EXCEEDS_SLOT_CAPACITY", alternatives.Candidates.Single(x => x.CandidateId == "c90").Refusal);
        Assert.Equal(new[] { "c" }, alternatives.Selected);
        // A large resource window does not stand in for slot capacity.
        Assert.Equal(InventoryPlanStatuses.UnknownInput, Plan([c with { SlotCapacitySeconds = null }], [W(1800)]).Status);
    }

    // Executive 7670337597: optional minimum coverage is a constraint of the exact search, checked against brute force.
    [Fact]
    public void A_minimum_coverage_constrains_the_exact_search_and_matches_brute_force()
    {
        var candidates = Fixture();
        var coverage = candidates.Select((c, i) => (c.CandidateId, (long)(i * 37 % 11 + 1))).ToDictionary(x => x.CandidateId, x => x.Item2);
        foreach (var minimum in new long[] { 0, 10, 20, 30, 45 })
        {
            var plan = InventoryPlanner.Plan(candidates, Windows(), "PHP", 60_000, Terms, Scope, NoTax, coverage: coverage, minimumCoverage: minimum);
            var sorted = candidates.OrderBy(c => c.CandidateId, StringComparer.Ordinal).ToArray();
            decimal? bestObjective = null;
            for (var mask = 0; mask < 1 << sorted.Length; mask++)
            {
                var pick = sorted.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
                if (!Feasible(pick, Windows(), 60_000) || pick.Sum(c => coverage[c.CandidateId]) < minimum) continue;
                var objective = pick.Sum(c => c.Score!.Value - (c.ResourceId == "R" ? 0.005m * c.DurationSeconds : 0m));
                if (bestObjective is null || objective > bestObjective) bestObjective = objective;
            }
            if (bestObjective is null)
            {
                Assert.Equal(InventoryPlanStatuses.MinimumCoverageInfeasible, plan.Status);
                continue;
            }
            Assert.Equal(bestObjective, plan.Objective);
            Assert.True(plan.Coverage >= minimum);
            AssertFeasible(candidates, Windows(), 60_000, plan);
        }
        Assert.Throws<ArgumentException>(() => InventoryPlanner.Plan(candidates, Windows(), "PHP", 60_000, Terms, Scope, NoTax, minimumCoverage: 1));
        Assert.Throws<ArgumentException>(() => InventoryPlanner.Plan(candidates, Windows(), "PHP", 60_000, Terms, Scope, NoTax,
            coverage: new Dictionary<string, long> { ["a1"] = 1 }, minimumCoverage: 1));
    }

    [Fact]
    public void Invalid_requests_are_refused_and_inputs_are_bounded()
    {
        var a = C("a", 1, 0, 60, 10_000, 5m);
        Assert.Throws<ArgumentException>(() => InventoryPlanner.Plan([a], [W()], "XXX", 1, Terms));
        Assert.Throws<ArgumentException>(() => InventoryPlanner.Plan([a], [W()], "PHP", -1, Terms));
        Assert.Throws<ArgumentException>(() => InventoryPlanner.Plan([a, a], [W()], "PHP", 1, Terms));
        Assert.Throws<ArgumentException>(() => InventoryPlanner.Plan([a], [W(start: 0, end: 100), W(start: 99, end: 200)], "PHP", 1, Terms));
        Assert.Throws<ArgumentException>(() => InventoryPlanner.Plan(
            Enumerable.Range(0, 65).Select(i => C("c" + i, i + 1, 0, 60, 1, 1m)).ToArray(), [W()], "PHP", 1, Terms));
        Assert.Equal("INVALID_PLACEMENT_DURATION", Plan([C("short", 1, 0, 29, 10_000, 5m)]).Candidates[0].Refusal);
        Assert.Equal("OUTSIDE_ELIGIBLE_WINDOW", Plan([C("late", 1, 1790, 30, 10_000, 5m)]).Candidates[0].Refusal);
        var wrap = C("wrap", 1, int.MaxValue - 10, 30, 10_000, 5m);
        Assert.Equal("OUTSIDE_ELIGIBLE_WINDOW", Plan([wrap], [W(start: 0, end: int.MaxValue)]).Candidates[0].Refusal);
    }

    // Twelve candidates on two resources with alternatives, overlaps, a commitment and a shadow price.
    private static InventoryCandidate[] Fixture() =>
    [
        C("a1", 1, 0, 60, 10_000, 6m), C("a2", 1, 0, 30, 6_000, 4m), C("b1", 2, 50, 60, 9_000, 5m),
        C("c1", 3, 120, 90, 14_000, 7m), C("d1", 4, 200, 60, 8_000, 3m), C("e1", 5, 300, 30, 4_000, 2.5m),
        C("f1", 6, 0, 60, 11_000, 6.5m, resource: "R2"), C("g1", 7, 30, 60, 7_000, 4.5m, resource: "R2"),
        C("h1", 8, 100, 120, 15_000, 8m, resource: "R2"), C("h2", 8, 100, 60, 9_000, 5m, resource: "R2"),
        C("i1", 9, 260, 30, 3_000, 1.5m, resource: "R2"), C("j1", 10, 400, 60, 10_000, -1m),
    ];

    private static InventoryWindow[] Windows() =>
        [W(240, commitments: [new(500, 560)], shadow: 0.005m, end: 600), W(200, resource: "R2", end: 600)];

    // Independent oracle: enumerate every subset and apply the constraints directly to the supplied inputs.
    private static (IReadOnlyList<string> Ids, decimal Objective) Oracle(InventoryCandidate[] all, InventoryWindow[] windows, long budget)
    {
        var sorted = all.OrderBy(c => c.CandidateId, StringComparer.Ordinal).ToArray();
        decimal Net(InventoryCandidate c)
        {
            var w = windows.Single(x => x.ResourceId == c.ResourceId);
            return c.Score!.Value - (w.ShadowPricePerSecond ?? 0m) * c.DurationSeconds;
        }
        (IReadOnlyList<string> Ids, decimal Objective, long Price) best = ([], 0m, 0);
        for (var mask = 0; mask < 1 << sorted.Length; mask++)
        {
            var pick = sorted.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
            if (!Feasible(pick, windows, budget)) continue;
            var objective = pick.Sum(c => Net(c));
            var price = pick.Sum(c => c.PriceMinor!.Value);
            var ids = pick.Select(c => c.CandidateId).ToArray();
            var better = objective > best.Objective || objective == best.Objective &&
                (price < best.Price || price == best.Price && string.CompareOrdinal(string.Join("\u0001", ids), string.Join("\u0001", best.Ids)) < 0 && ids.Length > 0);
            if (better) best = (ids, objective, price);
        }
        return (best.Ids, best.Objective);
    }

    private static bool Feasible(InventoryCandidate[] pick, InventoryWindow[] windows, long budget)
    {
        if (pick.Sum(c => c.PriceMinor!.Value) > budget) return false;
        if (pick.Select(c => c.SlotId).Distinct().Count() != pick.Length) return false;
        foreach (var x in pick)
            foreach (var y in pick)
                if (!ReferenceEquals(x, y) && x.ResourceId == y.ResourceId &&
                    x.StartSecond < y.StartSecond + y.DurationSeconds && y.StartSecond < x.StartSecond + x.DurationSeconds) return false;
        foreach (var w in windows)
        {
            var committed = w.Commitments!.Sum(k => k.EndSecond - k.StartSecond);
            if (pick.Where(c => c.ResourceId == w.ResourceId).Sum(c => c.DurationSeconds) > w.EligibleSeconds!.Value - committed) return false;
            if (pick.Any(c => c.ResourceId == w.ResourceId && w.Commitments!.Any(k => c.StartSecond < k.EndSecond && k.StartSecond < c.StartSecond + c.DurationSeconds)))
                return false;
        }
        return true;
    }

    private static void AssertFeasible(InventoryCandidate[] all, InventoryWindow[] windows, long budget, InventoryPlanResult plan)
    {
        var pick = all.Where(c => plan.Selected.Contains(c.CandidateId)).ToArray();
        Assert.Equal(plan.Selected.Count, pick.Length);
        Assert.True(Feasible(pick, windows, budget));
        Assert.Equal(pick.Sum(c => c.PriceMinor!.Value), plan.TotalPriceMinor);
    }
}
