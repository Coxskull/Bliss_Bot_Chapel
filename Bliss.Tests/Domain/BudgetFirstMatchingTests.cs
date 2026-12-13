using Bliss.Domain.Commercial;
using Bliss.Domain.Economics;
using Xunit;

namespace Bliss.Tests.Domain;

// AGM-015 T04 section 16: budget-first matchmaking. Every budget, price, floor, reach, approval, cost and tax basis is
// SYNTHETIC_TEST_ONLY caller-supplied input; nothing is offered, booked, paid or written.
public sealed class BudgetFirstMatchingTests
{
    private static readonly PlacementSettlementTerms Terms = new(2250, new CommissionPolicy(2000, 2500));
    private static readonly TaxBasis Tax12 = new("PH-SYNTHETIC", 1200, "SYNTHETIC_TEST_ONLY", true);
    private static readonly TaxBasis NoTax = new("SYNTHETIC", 0, "SYNTHETIC_TEST_ONLY", true);
    private const string Area = "PH-MNL-SYNTHETIC";
    private const string Window = "2026-12";
    private const string Scope = "SYNTHETIC_VALUE";
    private static readonly InventoryWindow[] Windows = [new("R1", 0, 1800, 1800, []), new("R2", 0, 1800, 1800, [])];

    private static Guid Id(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:D12}");

    private static MatchingOffer O(string id, int slot, long price, decimal value, long reach = 1_000, string kind = MatchingOfferKinds.Base,
        string resource = "R1", int start = 0, int duration = 60, int creator = 0, long floor = 0) =>
        new(id, Id(creator == 0 ? 100 + slot : creator), kind,
            new InventoryCandidate(id, Id(slot), resource, start, duration, true, true, true, price, floor, value, false, 300, true),
            "PHP", reach, true, Area, Window);

    private static MatchingRequest Request(long? budget, IReadOnlyList<CostLine>? shared = null, TaxBasis? tax = null, long minimumReach = 0) =>
        new("PHP", budget, Area, Window, minimumReach, shared ?? [], tax ?? NoTax, Terms, Scope);

    private static MatchingResult Evaluate(MatchingRequest request, params MatchingOffer[] offers) =>
        BudgetFirstMatching.Evaluate(request, offers, Windows);

    [Fact]
    public void An_unaffordable_first_creator_does_not_reject_the_merchant_when_an_alternative_fits()
    {
        var first = O("a-first", 1, 50_000, 10m);
        var alternative = O("b-alt", 2, 18_000, 6m, kind: MatchingOfferKinds.AlternativeCreator, start: 100);
        var result = Evaluate(Request(20_000), first, alternative);
        Assert.Equal(MatchingStatuses.Matched, result.Status);
        Assert.Equal(new[] { "b-alt" }, result.Selected);
        Assert.Equal(new[] { MatchingOfferKinds.AlternativeCreator }, result.SelectedKinds);
        Assert.Equal(2_000L, result.BudgetRemainingMinor);
        // The expensive first choice was considered and simply did not fit; it was not refused as an offer.
        Assert.True(result.Offers.Single(o => o.OfferId == "a-first").Considered);
    }

    [Fact]
    public void A_shorter_duration_alternative_fits_where_the_full_length_does_not()
    {
        var full = O("full-60", 1, 30_000, 8m);
        var shorter = O("short-30", 1, 15_000, 5m, kind: MatchingOfferKinds.ShorterDuration, duration: 30);
        var result = Evaluate(Request(20_000), full, shorter);
        Assert.Equal(new[] { "short-30" }, result.Selected);
        // Without the placement's own duration approval the shorter alternative is unknown, not assumed approved.
        var unapproved = shorter with { Placement = shorter.Placement with { FormatAndDurationApproved = null } };
        var unknown = Evaluate(Request(20_000), full, unapproved);
        Assert.Equal(MatchingStatuses.UnknownInput, unknown.Status);
        Assert.Contains("FORMAT_AND_DURATION_APPROVAL", unknown.Offers.Single(o => o.OfferId == "short-30").Unknown);
    }

    [Fact]
    public void Eligible_local_reach_is_what_counts_not_national_reach_and_outside_or_unverified_reach_is_refused()
    {
        var national = O("national", 1, 15_000, 6m, reach: 400);       // large national audience, 400 eligible locally
        var local = O("local", 2, 12_000, 5m, reach: 900, kind: MatchingOfferKinds.ConcentratedAudience, start: 100);
        var bothFit = Evaluate(Request(30_000, minimumReach: 1_000), national, local);
        Assert.Equal(MatchingStatuses.Matched, bothFit.Status);
        Assert.Equal(1_300L, bothFit.EligibleLocalReach);
        var onlyNational = Evaluate(Request(15_000, minimumReach: 1_000), national, local with { Placement = local.Placement with { PriceMinor = 20_000 } });
        // The minimum is a search constraint: no affordable selection reaches 1,000, so there is no match (exact search).
        Assert.Equal(MatchingStatuses.NoSelectionMeetsMinimumReach, onlyNational.Status);
        Assert.Empty(onlyNational.Selected);
        Assert.Equal(BudgetFirstMatching.ReachUnit, bothFit.ReachUnit);
        Assert.Equal(BudgetFirstMatching.SharedCostScope, bothFit.SharedCostScope);

        Assert.Equal("OUTSIDE_SERVICE_AREA", Evaluate(Request(30_000), local with { ReachServiceAreaCode = "OTHER" }).Offers[0].Refusal);
        Assert.Equal("REACH_WINDOW_MISMATCH", Evaluate(Request(30_000), local with { ReachMeasurementWindow = "2026-11" }).Offers[0].Refusal);
        Assert.Equal("LOCAL_REACH_NOT_VERIFIED", Evaluate(Request(30_000), local with { ReachVerified = false }).Offers[0].Refusal);
        Assert.Equal("NO_ELIGIBLE_LOCAL_REACH", Evaluate(Request(30_000), local with { EligibleLocalReach = 0 }).Offers[0].Refusal);
        var unknownReach = Evaluate(Request(30_000), local with { ReachVerified = null, EligibleLocalReach = null });
        Assert.Equal(new[] { "LOCAL_REACH_EVIDENCE", "ELIGIBLE_LOCAL_REACH" }, unknownReach.Offers[0].Unknown);
        Assert.Equal(MatchingStatuses.UnknownInput, unknownReach.Status);
    }

    [Fact]
    public void A_creator_approved_discount_counts_only_when_approved_and_priced()
    {
        var list = O("list", 1, 25_000, 6m);
        var discount = O("disc", 1, 25_000, 6m, kind: MatchingOfferKinds.CreatorApprovedDiscount) with
        {
            OfferId = "disc", KindAuthorized = true, DiscountedPriceMinor = 18_000,
        };
        discount = discount with { Placement = discount.Placement with { CandidateId = "disc" } };
        var approved = Evaluate(Request(20_000), list, discount);
        Assert.Equal(new[] { "disc" }, approved.Selected);
        Assert.Equal(18_000L, approved.PlacementPriceMinor);
        Assert.Equal(18_000L, approved.Offers.Single(o => o.OfferId == "disc").EffectivePriceMinor);

        var unknown = Evaluate(Request(20_000), list, discount with { KindAuthorized = null });
        Assert.Equal(MatchingStatuses.UnknownInput, unknown.Status);
        Assert.Contains("OFFER_KIND_AUTHORITY", unknown.Offers.Single(o => o.OfferId == "disc").Unknown);
        Assert.Equal("OFFER_KIND_NOT_AUTHORIZED", Evaluate(Request(20_000), discount with { KindAuthorized = false }).Offers[0].Refusal);
        Assert.Equal("INVALID_DISCOUNT", Evaluate(Request(20_000), discount with { DiscountedPriceMinor = 26_000 }).Offers[0].Refusal);
        Assert.Equal("DISCOUNT_WITHOUT_DISCOUNT_KIND", Evaluate(Request(20_000), list with { DiscountedPriceMinor = 1 }).Offers[0].Refusal);
        // A discount never lowers the creator below the floor: the existing settlement engine still decides.
        var belowFloor = discount with { Placement = discount.Placement with { CreatorFloorMinor = 15_000 } };
        Assert.Equal(PlacementSettlement.CreatorBelowFloor, Evaluate(Request(20_000), belowFloor).Offers[0].Refusal);
    }

    [Fact]
    public void Shared_costs_are_counted_once_with_tax_on_the_combined_total_and_the_budget_boundary_is_exact()
    {
        CostLine Line(string kind, long amount) => new(kind, "synthetic", amount, "PHP", "SYNTHETIC_TEST_ONLY", true);
        var shared = new[] { Line("PRODUCTION", 600), Line("MEDIA", 120), Line("THIRD_PARTY", 80) };
        var distributed = Enumerable.Range(0, 3)
            .Select(i => O("d" + i, 10 + i, 6_000, 3m, kind: MatchingOfferKinds.DistributedPlacements, start: i * 120)).ToArray();
        // 18,000 placements + 800 shared once = 18,800; 12% half-up tax = 2,256; all-in 21,056.
        var exact = Evaluate(Request(21_056, shared, Tax12), distributed);
        Assert.Equal(MatchingStatuses.Matched, exact.Status);
        Assert.Equal(3, exact.Selected.Count);
        Assert.Equal(18_000L, exact.PlacementPriceMinor);
        Assert.Equal(800L, exact.SharedCostMinor);
        Assert.Equal(2_256L, exact.TaxMinor);
        Assert.Equal(21_056L, exact.AllInMinor);
        Assert.Equal(0L, exact.BudgetRemainingMinor);
        Assert.Equal(4_050L, exact.AlphaMinor);
        Assert.Equal(13_950L, exact.CreatorMinor);
        // One minor unit less: only two placements fit (12,000 + 800 = 12,800; tax 1,536; all-in 14,336).
        var short1 = Evaluate(Request(21_055, shared, Tax12), distributed);
        Assert.Equal(2, short1.Selected.Count);
        Assert.Equal(14_336L, short1.AllInMinor);
        // Shared costs alone above the budget: nothing fits.
        Assert.Equal(MatchingStatuses.NoFeasibleSelection, Evaluate(Request(800, shared, Tax12), distributed).Status);
        // Unknown shared costs are not zero; a placement cost line is refused as shared.
        Assert.Equal(MatchingStatuses.UnknownSharedCosts,
            BudgetFirstMatching.Evaluate(new("PHP", 30_000, Area, Window, 0, null, NoTax, Terms, Scope), distributed, Windows).Status);
        Assert.Equal(MatchingStatuses.UnknownSharedCosts, Evaluate(Request(30_000, [shared[0] with { Verified = false }]), distributed).Status);
        Assert.Throws<ArgumentException>(() => Evaluate(Request(30_000, [Line("CREATOR_PLACEMENT", 100)]), distributed));
    }

    [Fact]
    public void Reusable_creative_batching_and_recurring_packages_need_explicit_authority()
    {
        foreach (var kind in new[] { MatchingOfferKinds.ReusableCreative, MatchingOfferKinds.Batching, MatchingOfferKinds.RecurringPackage })
        {
            var offer = O("k", 1, 10_000, 5m, kind: kind);
            var unknown = Evaluate(Request(20_000), offer);
            Assert.Equal(MatchingStatuses.UnknownInput, unknown.Status);
            Assert.Equal(new[] { "OFFER_KIND_AUTHORITY" }, unknown.Offers[0].Unknown);
            Assert.Equal("OFFER_KIND_NOT_AUTHORIZED", Evaluate(Request(20_000), offer with { KindAuthorized = false }).Offers[0].Refusal);
            Assert.Equal(new[] { "k" }, Evaluate(Request(20_000), offer with { KindAuthorized = true }).Selected);
        }
    }

    [Fact]
    public void Exhausted_inventory_and_creator_floors_come_from_the_accepted_planner()
    {
        var committedWindow = new InventoryWindow("R1", 0, 1800, 120, [new(0, 120)]);
        var exhausted = BudgetFirstMatching.Evaluate(Request(50_000), [O("a", 1, 10_000, 5m, start: 200)], [committedWindow]);
        Assert.Equal("EXCEEDS_AVAILABLE_SECONDS", exhausted.Offers[0].Refusal);
        Assert.Equal(MatchingStatuses.NoFeasibleSelection, exhausted.Status);

        var floor = Evaluate(Request(50_000), O("f", 1, 10_000, 5m, floor: 7_751), O("ok", 2, 10_000, 4m, start: 100, floor: 7_750));
        Assert.Equal(PlacementSettlement.CreatorBelowFloor, floor.Offers.Single(o => o.OfferId == "f").Refusal);
        Assert.Equal(new[] { "ok" }, floor.Selected);
    }

    [Fact]
    public void Incomparable_currencies_and_missing_budget_or_tax_are_reported_not_guessed()
    {
        var usd = O("usd", 1, 100, 5m) with { CurrencyCode = "USD" };
        var result = Evaluate(Request(20_000), usd, O("php", 2, 10_000, 4m, start: 100));
        Assert.Equal("INCOMPARABLE_CURRENCY", result.Offers.Single(o => o.OfferId == "usd").Refusal);
        Assert.Equal(new[] { "php" }, result.Selected);
        Assert.Equal(2, result.CurrencyExponent);
        Assert.Equal(MatchingStatuses.MissingBudget, Evaluate(Request(null), O("a", 1, 10_000, 5m)).Status);
        Assert.Equal(MatchingStatuses.MissingTax, Evaluate(Request(20_000, tax: Tax12 with { Verified = false }), O("a", 1, 10_000, 5m)).Status);
        Assert.Throws<ArgumentException>(() => BudgetFirstMatching.Evaluate(Request(20_000) with { CurrencyCode = "XXX" }, [O("a", 1, 1, 1m)], Windows));
        Assert.Equal("INVALID_OFFER_KIND", Evaluate(Request(20_000), O("a", 1, 10_000, 5m, kind: "MYSTERY")).Offers[0].Refusal);
    }

    [Fact]
    public void Results_are_deterministic_and_the_exact_label_is_limited_to_known_offers()
    {
        var offers = new[]
        {
            O("a", 1, 9_000, 5m), O("b", 2, 9_000, 5m, start: 0, resource: "R2"), O("c", 3, 9_000, 5m, start: 100),
            O("u", 4, 9_000, 9m, start: 300) with { ReachVerified = null },
        };
        var forward = Evaluate(Request(20_000), offers);
        var reverse = Evaluate(Request(20_000), Enumerable.Reverse(offers).ToArray());
        Assert.Equal(forward.Selected, reverse.Selected);
        Assert.Equal(new[] { "a", "b" }, forward.Selected);   // equal value and price: ordinal ids
        Assert.Equal(MatchingStatuses.MatchedExcludingUnknown, forward.Status);
        Assert.Equal(InventoryPlanMethods.ExactAmongKnown, forward.Method);

        var known = Evaluate(Request(20_000), offers[..3]);
        Assert.Equal(MatchingStatuses.Matched, known.Status);
        Assert.Equal(InventoryPlanMethods.Exact, known.Method);
    }

    // Executive 7670337597: a required minimum reach constrains the selection; it is not checked after maximizing value.
    [Fact]
    public void A_required_minimum_reach_selects_the_qualifying_offer_over_a_higher_value_one()
    {
        var a = O("A", 1, 10_000, 10m, reach: 1);
        var b = O("B", 1, 10_000, 9m, reach: 100, kind: MatchingOfferKinds.AlternativeCreator);   // same slot: mutually exclusive
        Assert.Equal(new[] { "A" }, Evaluate(Request(20_000), a, b).Selected);                    // no minimum: higher value
        var constrained = Evaluate(Request(20_000, minimumReach: 100), a, b);
        Assert.Equal(MatchingStatuses.Matched, constrained.Status);
        Assert.Equal(new[] { "B" }, constrained.Selected);
        Assert.Equal(100L, constrained.EligibleLocalReach);
        Assert.Equal(MatchingStatuses.NoSelectionMeetsMinimumReach, Evaluate(Request(20_000, minimumReach: 101), a, b).Status);
    }

    // Factory 7670317265 P1: the residual-cap search is overflow-safe at the largest budget.
    [Fact]
    public void The_largest_budget_gives_an_exact_nonnegative_residual_cap()
    {
        var result = Evaluate(Request(long.MaxValue), O("a", 1, 10_000, 5m));
        Assert.Equal(MatchingStatuses.Matched, result.Status);
        Assert.Equal(long.MaxValue, result.Plan!.Candidates.Count == 1 ? result.Plan.BudgetRemainingMinor + 10_000 : 0);
        Assert.Equal(long.MaxValue - 10_000, result.BudgetRemainingMinor);
        Assert.Equal(10_000L, result.AllInMinor);
    }

    // Factory 7670317265 P2: reach is bounded per offer, so the selected total is exact and never wraps.
    [Fact]
    public void Eligible_reach_is_bounded_so_the_selected_total_cannot_overflow()
    {
        var huge = Evaluate(Request(50_000), O("huge", 1, 10_000, 5m, reach: long.MaxValue), O("one", 2, 10_000, 4m, reach: 1, start: 100));
        Assert.Equal("ELIGIBLE_LOCAL_REACH_OUT_OF_RANGE", huge.Offers.Single(o => o.OfferId == "huge").Refusal);
        Assert.Equal(new[] { "one" }, huge.Selected);
        var max = Evaluate(Request(50_000), O("max", 1, 10_000, 5m, reach: InventoryPlanner.MaximumCoverage), O("one", 2, 10_000, 4m, reach: 1, start: 100));
        Assert.Equal(InventoryPlanner.MaximumCoverage + 1, max.EligibleLocalReach);
    }

    // A greedy fallback that misses the minimum is labelled, never reported as proof that no match exists.
    [Fact]
    public void A_fallback_short_of_the_minimum_reach_is_not_reported_as_infeasible()
    {
        // Seventeen mutually exclusive offers (same time, same resource): greedy takes the highest value, reach 1.
        var offers = Enumerable.Range(0, 17).Select(i => O("x" + i.ToString("D2"), i + 1, 5_000, i == 0 ? 10m : 1m, reach: i == 16 ? 500 : 1)).ToArray();
        var result = Evaluate(Request(50_000, minimumReach: 500), offers);
        Assert.Equal(InventoryPlanMethods.BoundedFallback, result.Method);
        Assert.Equal(MatchingStatuses.FallbackBelowMinimumReach, result.Status);
        Assert.Equal(new[] { "x00" }, result.Selected);
        Assert.NotEqual(MatchingStatuses.NoSelectionMeetsMinimumReach, result.Status);

        // Factory 7670573729 witness: an EMPTY fallback (no positive value) short of the minimum keeps the same label,
        // although any single offer would meet it.
        var zeroValue = Enumerable.Range(0, 17).Select(i => O("z" + i.ToString("D2"), i + 1, 5_000, 0m, reach: 100)).ToArray();
        var empty = Evaluate(Request(50_000, minimumReach: 100), zeroValue);
        Assert.Equal(InventoryPlanMethods.BoundedFallback, empty.Method);
        Assert.Empty(empty.Selected);
        Assert.Equal(MatchingStatuses.FallbackBelowMinimumReach, empty.Status);
        Assert.NotEqual(MatchingStatuses.NoFeasibleSelection, empty.Status);
    }

    [Fact]
    public void Above_the_exact_bound_the_planner_fallback_is_feasible_and_labelled()
    {
        var many = Enumerable.Range(0, 20).Select(i => O("m" + i.ToString("D2"), i + 1, 5_000 + i * 50, 1m + i % 4, start: i * 60)).ToArray();
        var result = Evaluate(Request(40_000), many);
        Assert.Equal(InventoryPlanMethods.BoundedFallback, result.Method);
        Assert.NotEmpty(result.Selected);
        Assert.True(result.AllInMinor <= 40_000);
        Assert.Equal(result.Selected, Evaluate(Request(40_000), Enumerable.Reverse(many).ToArray()).Selected);
    }
}
