using Bliss.Domain.Commercial;

namespace Bliss.Domain.Economics;

/// <summary>How an offer differs from the merchant's first-choice placement. Each kind is evaluated only with the
/// evidence it needs; nothing is inferred.</summary>
public static class MatchingOfferKinds
{
    public const string Base = "BASE";
    /// <summary>A shorter sold duration. Needs the placement's own format/duration approval.</summary>
    public const string ShorterDuration = "SHORTER_DURATION";
    public const string AlternativeCreator = "ALTERNATIVE_CREATOR";
    /// <summary>A creator with a smaller but more relevant audience; judged by verified eligible local reach.</summary>
    public const string ConcentratedAudience = "CONCENTRATED_AUDIENCE";
    /// <summary>A lower price the creator has approved. Needs creator approval and the discounted price.</summary>
    public const string CreatorApprovedDiscount = "CREATOR_APPROVED_DISCOUNT";
    public const string DistributedPlacements = "DISTRIBUTED_PLACEMENTS";
    /// <summary>A placement reusing an existing creative. Needs reuse authorization; the shared production cost is
    /// a request-level shared cost counted once.</summary>
    public const string ReusableCreative = "REUSABLE_CREATIVE";
    /// <summary>Several placements produced or bought together. Needs batch authorization.</summary>
    public const string Batching = "BATCHING";
    /// <summary>A recurring package. Needs the merchant's explicit authorization of the recurring obligation.</summary>
    public const string RecurringPackage = "RECURRING_PACKAGE";

    public static readonly IReadOnlyList<string> All =
        [Base, ShorterDuration, AlternativeCreator, ConcentratedAudience, CreatorApprovedDiscount, DistributedPlacements,
         ReusableCreative, Batching, RecurringPackage];

    /// <summary>Kinds that need explicit supplied authority (<see cref="MatchingOffer.KindAuthorized"/>).</summary>
    public static readonly IReadOnlyList<string> RequireAuthority = [CreatorApprovedDiscount, ReusableCreative, Batching, RecurringPackage];
}

/// <summary>One offer: an existing §15 placement candidate plus the matching evidence. Every value is caller-supplied
/// from existing verified records; null is unknown and never assumed.</summary>
/// <param name="Placement">Reused §15 candidate (slot, resource, timing, consent, exclusivity, price, creator floor,
/// slot capacity, format/duration approval). Its <c>CandidateId</c> must equal <paramref name="OfferId"/> and its
/// <c>Score</c> is the supplied value in the request's value scope.</param>
/// <param name="CurrencyCode">Currency of the offer's amounts. A different currency from the budget is incomparable:
/// no exchange rate is guessed.</param>
/// <param name="EligibleLocalReach">Verified eligible impressions inside the request's service area and window (not
/// total or national reach). Impressions add across offers; their sum is not a count of unique people. At most
/// <see cref="InventoryPlanner.MaximumCoverage"/>. Null is unknown.</param>
/// <param name="ReachVerified">Whether the reach evidence is current and verified; false refuses, null is unknown.</param>
/// <param name="KindAuthorized">Supplied authority for kinds that need it (creator-approved discount, creative reuse,
/// batching, merchant-authorized recurring obligation); false refuses, null is unknown. Ignored for other kinds.</param>
/// <param name="DiscountedPriceMinor">The creator-approved price for <see cref="MatchingOfferKinds.CreatorApprovedDiscount"/>.</param>
public sealed record MatchingOffer(
    string OfferId, Guid CreatorId, string Kind, InventoryCandidate Placement, string CurrencyCode,
    long? EligibleLocalReach, bool? ReachVerified, string? ReachServiceAreaCode, string? ReachMeasurementWindow,
    bool? KindAuthorized = null, long? DiscountedPriceMinor = null);

/// <param name="BudgetMinor">The merchant's actual all-in budget in minor units of <paramref name="CurrencyCode"/>.</param>
/// <param name="SharedCosts">Fixed request-wide shared costs, counted once for whatever is selected (for example one
/// production reused across placements). They do not vary with the selection: cost differences that depend on which
/// alternatives are chosen (a reuse or batch saving) must be reflected in each offer's price, so the result is optimal
/// only under this common fixed cost scope. Null is UNKNOWN (no all-in total); an empty list means none.</param>
/// <param name="Tax">Verified tax basis, applied half-up to placement prices plus shared costs.</param>
/// <param name="MinimumEligibleLocalReach">Required total verified eligible impressions. It is a constraint of the exact
/// search (only qualifying selections are considered), not a check applied after maximizing value.</param>
/// <param name="ValueScope">Unit and definition of the supplied offer values; also the scope for shadow prices.</param>
public sealed record MatchingRequest(
    string CurrencyCode, long? BudgetMinor, string ServiceAreaCode, string MeasurementWindow, long MinimumEligibleLocalReach,
    IReadOnlyList<CostLine>? SharedCosts, TaxBasis? Tax, PlacementSettlementTerms Settlement, string ValueScope);

public static class MatchingStatuses
{
    public const string Matched = "MATCHED";
    public const string MatchedExcludingUnknown = "MATCHED_EXCLUDING_UNKNOWN_OFFERS";
    /// <summary>Exact search: no selection within the budget and constraints reaches the required eligible reach.</summary>
    public const string NoSelectionMeetsMinimumReach = "NO_SELECTION_MEETS_MINIMUM_ELIGIBLE_LOCAL_REACH";
    /// <summary>Greedy fallback: its plan falls short of the required reach. This is NOT proof that no match exists.</summary>
    public const string FallbackBelowMinimumReach = "FALLBACK_BELOW_MINIMUM_ELIGIBLE_LOCAL_REACH_NOT_PROVEN_INFEASIBLE";
    public const string NoFeasibleSelection = InventoryPlanStatuses.NoFeasibleSelection;
    public const string EmptyNoPositiveValue = InventoryPlanStatuses.EmptyNoPositiveValue;
    public const string EmptyAmongKnown = InventoryPlanStatuses.EmptyAmongKnown;
    public const string UnknownInput = InventoryPlanStatuses.UnknownInput;
    public const string MissingBudget = InventoryPlanStatuses.MissingBudget;
    public const string MissingTax = InventoryPlanStatuses.MissingTax;
    public const string UnknownSharedCosts = "UNAVAILABLE_UNKNOWN_SHARED_COSTS";
}

/// <param name="Considered">Passed the matching checks and was given to the §15 planner.</param>
public sealed record MatchingOfferAssessment(string OfferId, Guid CreatorId, string Kind, bool Considered, string? Refusal,
    IReadOnlyList<string> Unknown, long? EffectivePriceMinor, long? EligibleLocalReach);

/// <param name="Selected">Selected offer ids in ordinal order.</param>
/// <param name="AllInMinor">Placement prices + shared costs (once) + half-up tax on both: compared with the budget.</param>
/// <param name="Plan">The underlying §15 plan over the offers that passed the matching checks, at the exact residual
/// price cap; null when no plan was run.</param>
public sealed record MatchingResult(
    string Status, string Method, IReadOnlyList<string> Selected, IReadOnlyList<string> SelectedKinds, decimal? Value,
    long? PlacementPriceMinor, long? SharedCostMinor, long? TaxMinor, long? AllInMinor, long? BudgetRemainingMinor,
    long? AlphaMinor, long? CreatorMinor, long? EligibleLocalReach, IReadOnlyList<MatchingOfferAssessment> Offers,
    InventoryPlanResult? Plan, string CurrencyCode, int CurrencyExponent,
    string ReachUnit = BudgetFirstMatching.ReachUnit, string SharedCostScope = BudgetFirstMatching.SharedCostScope);

/// <summary>AGM-015 T04 section 16: bounded, non-authorizing budget-first matchmaking. Every offer is evaluated, so a
/// merchant is never rejected because the first creator is unaffordable: shorter durations, other creators,
/// concentrated relevant audiences, creator-approved discounts, distributed placements, reusable creatives, batching and
/// recurring packages are considered when, and only when, their evidence and authority are supplied. The actual all-in
/// budget (placement prices, shared costs once, half-up tax on both, one currency) is turned into an exact residual price
/// cap and the selection is made by the accepted §15 <see cref="InventoryPlanner"/> (capacity, commitments, overlaps,
/// one candidate per slot, per-placement settlement against creator floors, exact or labelled fallback search). No
/// fixed global price, exchange rate, approval, recurring obligation or invented price. Pure: no offer, booking,
/// payment, outreach or write.</summary>
public static class BudgetFirstMatching
{
    public const int MaximumOffers = InventoryPlanner.MaximumCandidates;
    public const int MaximumSharedCosts = 32;
    public const string ReachUnit = "ELIGIBLE_IMPRESSIONS_SUM_NOT_UNIQUE_PEOPLE";
    public const string SharedCostScope = "FIXED_REQUEST_WIDE_COUNTED_ONCE";

    public static MatchingResult Evaluate(MatchingRequest request, IReadOnlyList<MatchingOffer> offers,
        IReadOnlyList<InventoryWindow> windows)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(offers);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(request.Settlement);
        if (!Iso4217.TryExponent(request.CurrencyCode, out var exponent) || request.BudgetMinor is < 0 ||
            string.IsNullOrWhiteSpace(request.ServiceAreaCode) || request.ServiceAreaCode.Length > InventoryPlanner.MaximumLabelLength ||
            string.IsNullOrWhiteSpace(request.MeasurementWindow) || request.MeasurementWindow.Length > InventoryPlanner.MaximumLabelLength ||
            string.IsNullOrWhiteSpace(request.ValueScope) || request.ValueScope.Length > InventoryPlanner.MaximumLabelLength ||
            request.MinimumEligibleLocalReach is < 0 or > InventoryPlanner.MaximumCoverage * InventoryPlanner.MaximumCandidates ||
            request.SharedCosts is { Count: > MaximumSharedCosts } ||
            offers.Count is < 1 or > MaximumOffers)
            throw new ArgumentException("INVALID_MATCHING_REQUEST");
        if (offers.Any(o => o is null || o.Placement is null || string.IsNullOrWhiteSpace(o.OfferId) ||
                !string.Equals(o.OfferId, o.Placement.CandidateId, StringComparison.Ordinal) || o.CreatorId == Guid.Empty ||
                o.Kind is null) ||
            offers.Select(o => o.OfferId).Distinct(StringComparer.Ordinal).Count() != offers.Count)
            throw new ArgumentException("INVALID_MATCHING_OFFER");

        var currency = request.CurrencyCode;
        var canonical = offers.OrderBy(o => o.OfferId, StringComparer.Ordinal).ToArray();
        var gated = canonical.Select(o => Gate(o, request)).ToArray();
        var gateUnknown = gated.Any(g => g.Candidate is null && g.Refusal is null);

        MatchingResult Unplanned(string status, IReadOnlyList<MatchingOfferAssessment>? assessments = null) => new(status,
            InventoryPlanMethods.None, [], [], null, null, null, null, null, null, null, null, null,
            assessments ?? gated.Select(g => g.Assessment).ToArray(), null, currency, exponent);

        // Shared costs: validated in full, counted once, never multiplied per placement or converted.
        long? shared = null;
        var sharedUnknown = request.SharedCosts is null;
        if (request.SharedCosts is { } lines)
        {
            for (var i = 0; i < lines.Count; i++)
            {
                var l = lines[i];
                if (l is null || !CustomQuoteCalculator.CostKinds.Contains(l.Kind, StringComparer.Ordinal) || l.AmountMinor <= 0 ||
                    PlacementConfigurationComparison.PlacementCostKinds.Contains(l.Kind, StringComparer.Ordinal) ||
                    !string.Equals(l.CurrencyCode, currency, StringComparison.Ordinal))
                    throw new ArgumentException("INVALID_SHARED_COST:" + i);
            }
            if (lines.Any(l => !l.Verified || string.IsNullOrWhiteSpace(l.EvidenceReference))) sharedUnknown = true;
            else
            {
                try { shared = checked(lines.Sum(l => l.AmountMinor)); }
                catch (OverflowException) { throw new ArgumentException("INVALID_SHARED_COST"); }
            }
        }

        if (request.BudgetMinor is not long budget) return Unplanned(MatchingStatuses.MissingBudget);
        var tax = request.Tax;
        if (tax is not { Verified: true, RateBasisPoints: >= 0 and <= 10_000 } || string.IsNullOrWhiteSpace(tax.Jurisdiction) ||
            string.IsNullOrWhiteSpace(tax.SourceReference))
            return Unplanned(MatchingStatuses.MissingTax);
        if (sharedUnknown || shared is null) return Unplanned(MatchingStatuses.UnknownSharedCosts);

        long? AllIn(long price)
        {
            try
            {
                var subtotal = checked(price + shared!.Value);
                return checked(subtotal + CustomQuoteCalculator.RoundHalfUp(subtotal, tax!.RateBasisPoints));
            }
            catch (OverflowException) { return null; }
        }
        // The all-in amount is non-decreasing in the placement total, so the largest placement total that fits is an
        // exact cap: a selection fits the budget exactly when its placement total is at most the cap.
        if (AllIn(0) is not long floorAllIn || floorAllIn > budget)
            return Unplanned(gateUnknown ? MatchingStatuses.UnknownInput : MatchingStatuses.NoFeasibleSelection);
        long lo = 0, hi = budget;
        while (lo < hi)
        {
            var gap = hi - lo;   // >= 1, never overflows
            var mid = lo + gap / 2 + gap % 2;   // upper midpoint without computing hi - lo + 1
            if (AllIn(mid) is long a && a <= budget) lo = mid; else hi = mid - 1;
        }
        var priceCap = lo;

        var considered = gated.Where(g => g.Candidate is not null).ToArray();
        if (considered.Length == 0)
            return Unplanned(gateUnknown ? MatchingStatuses.UnknownInput : MatchingStatuses.NoFeasibleSelection);

        // The cap already includes tax and shared costs, so the planner is given a verified 0% basis on placement prices.
        var noTax = new TaxBasis("RESIDUAL_PLACEMENT_CAP", 0, "BUDGET_FIRST_MATCHING_RESIDUAL", true);
        var reachById = considered.ToDictionary(g => g.Assessment.OfferId, g => g.Assessment.EligibleLocalReach!.Value, StringComparer.Ordinal);
        var plan = InventoryPlanner.Plan(considered.Select(g => g.Candidate!).ToArray(), windows, currency, priceCap,
            request.Settlement, request.ValueScope, noTax, coverage: reachById, minimumCoverage: request.MinimumEligibleLocalReach);

        var planned = plan.Candidates.ToDictionary(c => c.CandidateId, StringComparer.Ordinal);
        var assessments = gated.Select(g => g.Candidate is null ? g.Assessment : g.Assessment with
        {
            Refusal = planned[g.Assessment.OfferId].Refusal,
            Unknown = planned[g.Assessment.OfferId].Unknown,
            Considered = planned[g.Assessment.OfferId].Selectable,
        }).ToArray();
        var anyUnknown = gateUnknown || plan.Candidates.Any(c => !c.Selectable && c.Refusal is null);

        if (plan.Selected.Count == 0)
        {
            var status = plan.Status switch
            {
                InventoryPlanStatuses.EmptyNoPositiveValue or InventoryPlanStatuses.EmptyAmongKnown =>
                    anyUnknown ? MatchingStatuses.EmptyAmongKnown : MatchingStatuses.EmptyNoPositiveValue,
                InventoryPlanStatuses.MinimumCoverageInfeasible =>
                    anyUnknown ? MatchingStatuses.UnknownInput : MatchingStatuses.NoSelectionMeetsMinimumReach,
                // An empty greedy fallback short of the minimum is not proof that no qualifying selection exists.
                InventoryPlanStatuses.FallbackBelowMinimumCoverage => MatchingStatuses.FallbackBelowMinimumReach,
                _ => anyUnknown ? MatchingStatuses.UnknownInput : MatchingStatuses.NoFeasibleSelection,
            };
            return Unplanned(status, assessments) with { Plan = plan, Method = MethodFor(plan.Method, anyUnknown) };
        }

        var price = plan.TotalPriceMinor!.Value;
        var allIn = AllIn(price)!.Value;   // price <= cap, so this fits and does not overflow
        var selected = canonical.Where(o => plan.Selected.Contains(o.OfferId)).ToArray();
        var reach = plan.Coverage!.Value;   // bounded per offer, so the sum is exact
        var matchStatus = plan.Status == InventoryPlanStatuses.FallbackBelowMinimumCoverage ? MatchingStatuses.FallbackBelowMinimumReach
            : anyUnknown ? MatchingStatuses.MatchedExcludingUnknown : MatchingStatuses.Matched;
        return new(matchStatus, MethodFor(plan.Method, anyUnknown), plan.Selected,
            selected.Select(o => o.Kind).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray(),
            plan.Objective, price, shared, allIn - price - shared, allIn, budget - allIn, plan.AlphaMinor, plan.CreatorMinor,
            reach, assessments, plan, currency, exponent);
    }

    private static string MethodFor(string planMethod, bool anyUnknown) =>
        planMethod == InventoryPlanMethods.Exact && anyUnknown ? InventoryPlanMethods.ExactAmongKnown : planMethod;

    private sealed record Gated(MatchingOfferAssessment Assessment, InventoryCandidate? Candidate, string? Refusal);

    private static Gated Gate(MatchingOffer o, MatchingRequest r)
    {
        var placement = o.Placement;
        MatchingOfferAssessment A(bool considered, string? refusal, IReadOnlyList<string> unknown, long? price) =>
            new(o.OfferId, o.CreatorId, o.Kind, considered, refusal, unknown, price, o.EligibleLocalReach);
        Gated Refuse(string reason) => new(A(false, reason, [], null), null, reason);

        if (!MatchingOfferKinds.All.Contains(o.Kind, StringComparer.Ordinal)) return Refuse("INVALID_OFFER_KIND");
        if (!string.Equals(o.CurrencyCode, r.CurrencyCode, StringComparison.Ordinal)) return Refuse("INCOMPARABLE_CURRENCY");
        if (o.ReachVerified == false) return Refuse("LOCAL_REACH_NOT_VERIFIED");
        if (o.ReachServiceAreaCode is not null && !string.Equals(o.ReachServiceAreaCode, r.ServiceAreaCode, StringComparison.Ordinal))
            return Refuse("OUTSIDE_SERVICE_AREA");
        if (o.ReachMeasurementWindow is not null && !string.Equals(o.ReachMeasurementWindow, r.MeasurementWindow, StringComparison.Ordinal))
            return Refuse("REACH_WINDOW_MISMATCH");
        if (o.EligibleLocalReach is <= 0) return Refuse("NO_ELIGIBLE_LOCAL_REACH");
        if (o.EligibleLocalReach > InventoryPlanner.MaximumCoverage) return Refuse("ELIGIBLE_LOCAL_REACH_OUT_OF_RANGE");
        var needsAuthority = MatchingOfferKinds.RequireAuthority.Contains(o.Kind, StringComparer.Ordinal);
        if (needsAuthority && o.KindAuthorized == false) return Refuse("OFFER_KIND_NOT_AUTHORIZED");

        var unknown = new List<string>();
        if (o.ReachVerified is null) unknown.Add("LOCAL_REACH_EVIDENCE");
        if (o.ReachServiceAreaCode is null) unknown.Add("LOCAL_REACH_SERVICE_AREA");
        if (o.ReachMeasurementWindow is null) unknown.Add("LOCAL_REACH_WINDOW");
        if (o.EligibleLocalReach is null) unknown.Add("ELIGIBLE_LOCAL_REACH");
        if (needsAuthority && o.KindAuthorized is null) unknown.Add("OFFER_KIND_AUTHORITY");

        var price = placement.PriceMinor;
        if (o.Kind == MatchingOfferKinds.CreatorApprovedDiscount)
        {
            if (o.DiscountedPriceMinor is null) unknown.Add("DISCOUNTED_PRICE");
            else if (o.DiscountedPriceMinor <= 0 || placement.PriceMinor is long list && o.DiscountedPriceMinor > list)
                return Refuse("INVALID_DISCOUNT");
            else price = o.DiscountedPriceMinor;
        }
        else if (o.DiscountedPriceMinor is not null) return Refuse("DISCOUNT_WITHOUT_DISCOUNT_KIND");

        if (unknown.Count > 0) return new(A(false, null, unknown, price), null, null);
        return new(A(true, null, [], price), placement with { PriceMinor = price }, null);
    }
}
