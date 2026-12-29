using Bliss.Domain.Commercial;

namespace Bliss.Domain.Economics;

/// <summary>An existing commitment on a resource (already booked or held time), resolved by the caller from the
/// existing inventory guard and hold ledger. Half-open [Start, End) on the resource's declared timeline.</summary>
public sealed record CommittedInterval(int StartSecond, int EndSecond);

/// <summary>A supplied eligible window on one declared exclusive resource.</summary>
/// <param name="EligibleSeconds">Supplied total sellable seconds in the window. Null is UNKNOWN: no candidate in this
/// window can be selected, and window length is never substituted.</param>
/// <param name="Commitments">Existing commitments inside the window. They reduce the available seconds and block
/// overlapping candidates. Null is UNKNOWN; an empty list means none.</param>
/// <param name="ShadowPricePerSecond">Optional supplied opportunity cost of one second of this finite capacity, in the
/// request's score unit, charged per second of the candidate's duration (a 60s candidate costs 60 times this value).
/// Used only when <paramref name="ShadowPriceScope"/> equals the request's score scope.</param>
public sealed record InventoryWindow(string ResourceId, int WindowStartSecond, int WindowEndSecond, int? EligibleSeconds,
    IReadOnlyList<CommittedInterval>? Commitments, decimal? ShadowPricePerSecond = null, string? ShadowPriceScope = null);

/// <summary>One candidate placement. Several candidates may share a slot (alternative durations or starts); at most
/// one candidate per slot is ever selected. Every constraint is caller-supplied; null is unknown and never assumed.</summary>
/// <param name="Score">Supplied value of selecting this candidate in the request's score unit (for example from the
/// §14 comparison or an approved scoring source). Null is unknown.</param>
/// <param name="ScoreIncludesOpportunityCost">True when the supplied score already nets out finite-capacity
/// opportunity cost; the window's shadow price is then not subtracted again.</param>
/// <param name="CreatorFloorMinor">Supplied minimum creator compensation for this placement. Null is unknown.</param>
/// <param name="SlotCapacitySeconds">Supplied capacity of this individual slot, separate from the resource window's
/// eligible seconds; neither is inferred from the other. Null is unknown.</param>
/// <param name="FormatAndDurationApproved">Supplied approval of this candidate's format and duration (for example from
/// the §14 format/duration checks); false refuses, null is unknown. Never inferred from capacity.</param>
public sealed record InventoryCandidate(
    string CandidateId, Guid SlotId, string ResourceId, int StartSecond, int DurationSeconds,
    bool? SlotAvailable, bool? CreatorConsent, bool? ExclusivityClear,
    long? PriceMinor, long? CreatorFloorMinor, decimal? Score, bool ScoreIncludesOpportunityCost = false,
    int? SlotCapacitySeconds = null, bool? FormatAndDurationApproved = null);

public static class InventoryPlanStatuses
{
    /// <summary>A plan over candidates whose every input was supplied.</summary>
    public const string Planned = "PLANNED";
    /// <summary>A plan over the fully supplied candidates only; others had unknown inputs and were not considered.</summary>
    public const string PlannedExcludingUnknown = "PLANNED_EXCLUDING_UNKNOWN_CANDIDATES";
    /// <summary>Every candidate's inputs were supplied, and none adds positive value: the best plan is empty.</summary>
    public const string EmptyNoPositiveValue = "EMPTY_PLAN_NO_POSITIVE_VALUE";
    /// <summary>The best plan over the fully supplied candidates is empty, but other candidates had unknown inputs, so
    /// "no positive value" is established only for the known subset.</summary>
    public const string EmptyAmongKnown = "EMPTY_PLAN_AMONG_KNOWN_CANDIDATES_UNKNOWN_REMAIN";
    /// <summary>No selectable candidate fits the budget (or every candidate was refused). Distinct from unknown.</summary>
    public const string NoFeasibleSelection = "NO_FEASIBLE_SELECTION";
    public const string MissingBudget = "UNAVAILABLE_MISSING_BUDGET";
    /// <summary>No verified tax basis: the all-in amount compared with the budget is unknown, so nothing is planned.</summary>
    public const string MissingTax = "UNAVAILABLE_MISSING_TAX_BASIS";
    /// <summary>Exact search: no selection within the budget and constraints reaches the required minimum coverage.</summary>
    public const string MinimumCoverageInfeasible = "NO_SELECTION_MEETS_MINIMUM_COVERAGE";
    /// <summary>Greedy fallback: its plan falls short of the required minimum coverage. This does NOT establish that no
    /// qualifying selection exists.</summary>
    public const string FallbackBelowMinimumCoverage = "FALLBACK_BELOW_MINIMUM_COVERAGE_NOT_PROVEN_INFEASIBLE";
    /// <summary>Nothing selectable fits, and some candidates had unknown inputs, so infeasibility is not established.</summary>
    public const string UnknownInput = "UNAVAILABLE_UNKNOWN_INPUT";
}

public static class InventoryPlanMethods
{
    /// <summary>Exhaustive branch-and-bound over every candidate, all fully supplied: optimal for the supplied inputs.</summary>
    public const string Exact = "EXACT_EXHAUSTIVE";
    /// <summary>Exhaustive over the fully supplied candidates only: optimal among them, not over the unknown ones.</summary>
    public const string ExactAmongKnown = "EXACT_AMONG_KNOWN_CANDIDATES_ONLY";
    /// <summary>Deterministic greedy pass used above the exact bound. Feasible, but NOT proven optimal.</summary>
    public const string BoundedFallback = "BOUNDED_GREEDY_FALLBACK_NOT_PROVEN_OPTIMAL";
    public const string None = "NONE";
}

/// <param name="Selectable">All inputs supplied and every individual constraint satisfied.</param>
/// <param name="NetScore">Score minus the compatible shadow cost (once), or the score itself when it already
/// includes opportunity cost.</param>
public sealed record InventoryCandidateAssessment(string CandidateId, bool Selectable, string? Refusal,
    IReadOnlyList<string> Unknown, long? AlphaMinor, long? CreatorMinor, decimal? OpportunityCost, decimal? NetScore);

/// <param name="Selected">Selected candidate ids in ordinal order.</param>
/// <param name="Candidates">One assessment per candidate, in ordinal candidate-id order (independent of input order).</param>
/// <param name="Objective">Sum of selected net scores (0 for an empty plan); null when no plan is available.</param>
/// <param name="TaxMinor">Half-up tax on the selected total price at the supplied verified basis (existing quote rounding).</param>
/// <param name="AllInMinor">Total price plus tax: the amount compared with the budget.</param>
/// <param name="BudgetBasis">Always <see cref="InventoryPlanner.BudgetBasis"/>: the budget covers placement prices plus
/// tax only, not §14 configuration-level shared costs. A caller with a full customer budget must pass a verified
/// residual after known shared costs; unknown shared costs are not zero.</param>
public sealed record InventoryPlanResult(
    string Status, string Method, IReadOnlyList<string> Selected, decimal? Objective,
    long? TotalPriceMinor, long? TaxMinor, long? AllInMinor, long? AlphaMinor, long? CreatorMinor, long? BudgetRemainingMinor,
    IReadOnlyList<InventoryCandidateAssessment> Candidates, string CurrencyCode, int CurrencyExponent,
    string BudgetBasis = InventoryPlanner.BudgetBasis, long? Coverage = null);

/// <summary>AGM-015 section 15: bounded finite temporal inventory planning over supplied inputs. Selects at most one
/// candidate per slot, within supplied eligible seconds per resource window net of existing commitments, with no
/// same-resource time overlap, an exact all-in amount (total price plus half-up tax at a verified basis) within the
/// budget, and each placement settled by the existing
/// <see cref="PlacementSettlement"/> against its creator floor. Up to <see cref="MaximumExactCandidates"/> selectable
/// candidates the search is exhaustive and optimal; above it a deterministic greedy fallback is labelled as not proven
/// optimal. A supplied, scope-compatible shadow price is subtracted once. Consent, exclusivity, availability, capacity
/// and costs are never inferred. Pure: no reservation, hold, quote, payment or write.</summary>
public static class InventoryPlanner
{
    public const string BudgetBasis = "PLACEMENT_PRICE_PLUS_TAX_EXCLUDING_SHARED_COSTS";
    public const int MaximumCandidates = 64;
    public const int MaximumWindows = 32;
    public const int MaximumCommitmentsPerWindow = 32;
    public const int MaximumExactCandidates = 16;
    public const int MaximumLabelLength = 200;
    /// <summary>Supplied scores and shadow prices are bounded so that sums over every candidate stay exact.</summary>
    public const decimal MaximumMagnitude = 1_000_000_000_000m;
    /// <summary>Per-candidate coverage bound, so the sum over every candidate stays exact in 64 bits.</summary>
    public const long MaximumCoverage = 1_000_000_000_000_000;

    public static InventoryPlanResult Plan(
        IReadOnlyList<InventoryCandidate> candidates, IReadOnlyList<InventoryWindow> windows, string currency,
        long? budgetMinor, PlacementSettlementTerms settlement, string? scoreScope = null, TaxBasis? tax = null,
        int exactCandidateLimit = MaximumExactCandidates,
        IReadOnlyDictionary<string, long>? coverage = null, long minimumCoverage = 0)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(settlement);
        // Bound every collection by its count before enumerating it.
        if (!Iso4217.TryExponent(currency, out var exponent) || budgetMinor is < 0 ||
            candidates.Count is < 1 or > MaximumCandidates || windows.Count is < 1 or > MaximumWindows ||
            scoreScope is { Length: > MaximumLabelLength } || exactCandidateLimit is < 0 or > MaximumExactCandidates ||
            minimumCoverage is < 0 or > MaximumCoverage * MaximumCandidates || (minimumCoverage > 0 && coverage is null) ||
            coverage is { Count: > MaximumCandidates } || coverage?.Values.Any(v => v is < 0 or > MaximumCoverage) == true)
            throw new ArgumentException("INVALID_INVENTORY_PLAN");
        foreach (var w in windows)
            if (w is null || string.IsNullOrWhiteSpace(w.ResourceId) || w.ResourceId.Length > MaximumLabelLength ||
                w.WindowEndSecond <= w.WindowStartSecond || w.EligibleSeconds is < 0 ||
                w.EligibleSeconds > (long)w.WindowEndSecond - w.WindowStartSecond ||
                w.Commitments is { Count: > MaximumCommitmentsPerWindow } || w.ShadowPricePerSecond is < 0 or > MaximumMagnitude ||
                w.ShadowPriceScope is { Length: > MaximumLabelLength })
                throw new ArgumentException("INVALID_INVENTORY_WINDOW");
        foreach (var group in windows.GroupBy(w => w.ResourceId, StringComparer.Ordinal))
        {
            var ordered = group.OrderBy(w => w.WindowStartSecond).ToArray();
            for (var i = 1; i < ordered.Length; i++)
                if (ordered[i].WindowStartSecond < ordered[i - 1].WindowEndSecond) throw new ArgumentException("INVALID_INVENTORY_WINDOW");
        }
        if (candidates.Any(c => c is null || string.IsNullOrWhiteSpace(c.CandidateId) || c.CandidateId.Length > MaximumLabelLength ||
                c.SlotId == Guid.Empty || string.IsNullOrWhiteSpace(c.ResourceId) || c.ResourceId.Length > MaximumLabelLength) ||
            candidates.Select(c => c.CandidateId).Distinct(StringComparer.Ordinal).Count() != candidates.Count ||
            candidates.Any(c => c.SlotCapacitySeconds is <= 0) ||
            // One slot has one capacity: alternatives for the same slot may not disagree about it.
            candidates.GroupBy(c => c.SlotId).Any(g => g.Select(c => c.SlotCapacitySeconds).Distinct().Count() > 1))
            throw new ArgumentException("INVALID_INVENTORY_CANDIDATE");
        // Optional coverage (for example verified eligible reach) must be supplied for every candidate when used.
        if (coverage is not null && candidates.Any(c => !coverage.ContainsKey(c.CandidateId)))
            throw new ArgumentException("INVALID_INVENTORY_PLAN");

        // Canonical order: every later step is independent of the caller's input order.
        var canonical = candidates.OrderBy(c => c.CandidateId, StringComparer.Ordinal).ToArray();
        var assessed = canonical.Select(c => Assess(c, windows, settlement, scoreScope)).ToArray();

        var options = new List<Option>();
        for (var i = 0; i < canonical.Length; i++)
            if (assessed[i].Selectable)
            {
                var c = canonical[i];
                options.Add(new Option(c.CandidateId, c.SlotId, c.ResourceId, Window(c, windows)!,
                    c.StartSecond, (long)c.StartSecond + c.DurationSeconds, c.DurationSeconds, c.PriceMinor!.Value,
                    assessed[i].AlphaMinor!.Value, assessed[i].CreatorMinor!.Value, assessed[i].NetScore!.Value,
                    coverage?[c.CandidateId] ?? 0));
            }
        var anyUnknown = assessed.Any(a => !a.Selectable && a.Refusal is null);

        var verifiedTax = tax is { Verified: true, RateBasisPoints: >= 0 and <= 10_000 } &&
            !string.IsNullOrWhiteSpace(tax.Jurisdiction) && !string.IsNullOrWhiteSpace(tax.SourceReference);
        long? AllIn(long price)
        {
            try { return checked(price + CustomQuoteCalculator.RoundHalfUp(price, tax!.RateBasisPoints)); }
            catch (OverflowException) { return null; }
        }
        InventoryPlanResult Result(string status, string method, Selection? s)
        {
            var allIn = s is null ? null : AllIn(s.Price);
            return new(status, method, s?.Ids ?? [], s?.Objective, s?.Price, allIn - s?.Price, allIn, s?.Alpha, s?.Creator,
                allIn is null || budgetMinor is null ? null : budgetMinor - allIn, assessed, currency, exponent, Coverage: s?.Coverage);
        }

        if (budgetMinor is not long budget) return Result(InventoryPlanStatuses.MissingBudget, InventoryPlanMethods.None, null);
        if (!verifiedTax) return Result(InventoryPlanStatuses.MissingTax, InventoryPlanMethods.None, null);
        // The all-in amount is non-decreasing in the total price, so a selection fits exactly when its total does.
        bool Fits(long price) => AllIn(price) is long a && a <= budget;
        // With unknown candidates present, "nothing fits" is not established: report unknown, not infeasible.
        if (options.Count == 0 || options.All(o => !Fits(o.Price)))
            return Result(anyUnknown ? InventoryPlanStatuses.UnknownInput : InventoryPlanStatuses.NoFeasibleSelection,
                InventoryPlanMethods.None, null);

        var exact = options.Count <= exactCandidateLimit;
        var best = exact ? Exhaustive(options, Fits, minimumCoverage) : Greedy(options, Fits);
        var method = !exact ? InventoryPlanMethods.BoundedFallback
            : anyUnknown ? InventoryPlanMethods.ExactAmongKnown : InventoryPlanMethods.Exact;
        // A required minimum coverage is a selection constraint in the exact search, not a check after the fact.
        if (best is null)
            return Result(anyUnknown ? InventoryPlanStatuses.UnknownInput : InventoryPlanStatuses.MinimumCoverageInfeasible, method, null);
        if (best.Coverage < minimumCoverage)
            return Result(InventoryPlanStatuses.FallbackBelowMinimumCoverage, method, best);
        var status = best.Ids.Count == 0
            ? anyUnknown ? InventoryPlanStatuses.EmptyAmongKnown : InventoryPlanStatuses.EmptyNoPositiveValue
            : anyUnknown ? InventoryPlanStatuses.PlannedExcludingUnknown : InventoryPlanStatuses.Planned;
        return Result(status, method, best);
    }

    private static InventoryWindow? Window(InventoryCandidate c, IReadOnlyList<InventoryWindow> windows) =>
        windows.FirstOrDefault(w => string.Equals(w.ResourceId, c.ResourceId, StringComparison.Ordinal) &&
            c.StartSecond >= w.WindowStartSecond && (long)c.StartSecond + c.DurationSeconds <= w.WindowEndSecond);

    private static InventoryCandidateAssessment Assess(InventoryCandidate c, IReadOnlyList<InventoryWindow> windows,
        PlacementSettlementTerms terms, string? scoreScope)
    {
        InventoryCandidateAssessment Refuse(string reason) => new(c.CandidateId, false, reason, [], null, null, null, null);
        if (c.DurationSeconds is < 30 or > PortfolioSequence.MaximumTotalSeconds) return Refuse("INVALID_PLACEMENT_DURATION");
        if (c.SlotAvailable == false) return Refuse("SLOT_UNAVAILABLE");
        if (c.CreatorConsent == false) return Refuse("CREATOR_CONSENT_REFUSED");
        if (c.ExclusivityClear == false) return Refuse("EXCLUSIVITY_CONFLICT");
        if (c.PriceMinor is <= 0) return Refuse("INVALID_PRICE");
        if (c.CreatorFloorMinor is < 0) return Refuse("INVALID_CREATOR_FLOOR");
        if (c.Score is decimal score && Math.Abs(score) > MaximumMagnitude) return Refuse("SCORE_OUT_OF_RANGE");
        if (c.SlotCapacitySeconds is int slotCapacity && c.DurationSeconds > slotCapacity) return Refuse("EXCEEDS_SLOT_CAPACITY");
        if (c.FormatAndDurationApproved == false) return Refuse("FORMAT_OR_DURATION_NOT_APPROVED");
        var window = Window(c, windows);
        if (window is null) return Refuse("OUTSIDE_ELIGIBLE_WINDOW");   // 64-bit end: no int wrap past a window end
        var end = (long)c.StartSecond + c.DurationSeconds;

        var unknown = new List<string>();
        if (c.SlotAvailable is null) unknown.Add("SLOT_AVAILABILITY");
        if (c.CreatorConsent is null) unknown.Add("CREATOR_CONSENT");
        if (c.ExclusivityClear is null) unknown.Add("EXCLUSIVITY");
        if (c.SlotCapacitySeconds is null) unknown.Add("SLOT_CAPACITY");
        if (c.FormatAndDurationApproved is null) unknown.Add("FORMAT_AND_DURATION_APPROVAL");
        if (c.PriceMinor is null) unknown.Add("PRICE");
        if (c.CreatorFloorMinor is null) unknown.Add("CREATOR_FLOOR");
        if (c.Score is null) unknown.Add("SCORE");
        if (window.EligibleSeconds is null) unknown.Add("WINDOW_CAPACITY");
        if (window.Commitments is null) unknown.Add("COMMITMENTS");
        else
        {
            foreach (var k in window.Commitments)
                if (k is null || k.EndSecond <= k.StartSecond || k.StartSecond < window.WindowStartSecond || k.EndSecond > window.WindowEndSecond)
                    return Refuse("INVALID_COMMITMENT");
            // Overlapping commitments would count the same seconds twice.
            var sorted = window.Commitments.OrderBy(k => k.StartSecond).ToArray();
            for (var i = 1; i < sorted.Length; i++)
                if (sorted[i].StartSecond < sorted[i - 1].EndSecond) return Refuse("INVALID_COMMITMENT");
            foreach (var k in sorted)
                if (c.StartSecond < k.EndSecond && k.StartSecond < end) return Refuse("OVERLAPS_EXISTING_COMMITMENT");
            if (window.EligibleSeconds is int eligible)
            {
                // 64-bit throughout: commitment lengths and their sum cannot wrap.
                if (Committed(window) > eligible) return Refuse("WINDOW_OVERCOMMITTED");
                if (c.DurationSeconds > Available(window)) return Refuse("EXCEEDS_AVAILABLE_SECONDS");
            }
        }

        decimal? opportunity = null;
        if (!c.ScoreIncludesOpportunityCost && window.ShadowPricePerSecond is decimal shadow)
        {
            // A shadow price in another unit cannot be subtracted; it is never converted.
            if (string.IsNullOrWhiteSpace(scoreScope) || !string.Equals(window.ShadowPriceScope, scoreScope, StringComparison.Ordinal))
                unknown.Add("SHADOW_PRICE_SCOPE");
            else opportunity = shadow * c.DurationSeconds;
        }

        long? alpha = null, creator = null;
        if (c.PriceMinor is long price && c.CreatorFloorMinor is long floor)
        {
            var split = PlacementSettlement.Settle(price, terms.CommissionBasisPoints, floor, terms.Policy);
            if (!split.Feasible) return Refuse(split.Refusal!);
            alpha = split.AlphaMinor; creator = split.CreatorMinor;
        }
        if (unknown.Count > 0) return new(c.CandidateId, false, null, unknown, alpha, creator, opportunity, null);
        decimal net;
        try { net = checked(c.Score!.Value - (opportunity ?? 0m)); }
        catch (OverflowException) { return Refuse("SCORE_OUT_OF_RANGE"); }
        return new(c.CandidateId, true, null, [], alpha, creator, opportunity, net);
    }

    private static long Committed(InventoryWindow w) => w.Commitments!.Sum(k => (long)k.EndSecond - k.StartSecond);
    private static long Available(InventoryWindow w) => w.EligibleSeconds!.Value - Committed(w);

    private sealed record Option(string Id, Guid Slot, string Resource, InventoryWindow Window, long Start, long End,
        int Seconds, long Price, long Alpha, long Creator, decimal Net, long Coverage);

    private sealed record Selection(IReadOnlyList<string> Ids, decimal Objective, long Price, long Alpha, long Creator, long Coverage);

    // Higher objective, then lower total price, then the ordinally smaller id list: a total, deterministic order.
    private static bool Better(decimal objective, long price, IReadOnlyList<string> ids, Selection best)
    {
        if (objective != best.Objective) return objective > best.Objective;
        if (price != best.Price) return price < best.Price;
        for (var i = 0; i < Math.Min(ids.Count, best.Ids.Count); i++)
        {
            var c = string.CompareOrdinal(ids[i], best.Ids[i]);
            if (c != 0) return c < 0;
        }
        return ids.Count < best.Ids.Count;
    }

    private static bool Compatible(Option o, List<Option> chosen)
    {
        long windowUsed = 0;
        foreach (var x in chosen)
        {
            if (x.Slot == o.Slot) return false;   // at most one candidate per slot
            if (string.Equals(x.Resource, o.Resource, StringComparison.Ordinal) && o.Start < x.End && x.Start < o.End) return false;
            if (ReferenceEquals(x.Window, o.Window)) windowUsed += x.Seconds;
        }
        return windowUsed + o.Seconds <= Available(o.Window);
    }

    /// <summary>Exhaustive branch-and-bound. With a minimum coverage only selections reaching it are eligible (null when
    /// none does); without one the empty selection is the baseline.</summary>
    private static Selection? Exhaustive(List<Option> options, Func<long, bool> fits, long minimumCoverage)
    {
        Selection? best = minimumCoverage > 0 ? null : new Selection([], 0m, 0, 0, 0, 0);
        var suffix = new decimal[options.Count + 1];
        var suffixCoverage = new long[options.Count + 1];
        for (var i = options.Count - 1; i >= 0; i--)
        {
            suffix[i] = suffix[i + 1] + Math.Max(0m, options[i].Net);
            suffixCoverage[i] = suffixCoverage[i + 1] + options[i].Coverage;   // <= 64 x 1e15: exact
        }
        var chosen = new List<Option>();
        void Visit(int i, decimal objective, long price, long covered)
        {
            if (covered >= minimumCoverage)
            {
                var ids = chosen.Select(o => o.Id).ToArray();
                if (best is null || Better(objective, price, ids, best))
                    best = new Selection(ids, objective, price, chosen.Sum(o => o.Alpha), chosen.Sum(o => o.Creator), covered);
            }
            if (i == options.Count) return;
            if (best is not null && objective + suffix[i] < best.Objective) return;   // cannot beat the best objective
            if (covered + suffixCoverage[i] < minimumCoverage) return;                  // cannot reach the minimum
            var o = options[i];
            if (o.Price <= long.MaxValue - price && fits(price + o.Price) && Compatible(o, chosen))
            {
                chosen.Add(o);
                Visit(i + 1, objective + o.Net, price + o.Price, covered + o.Coverage);
                chosen.RemoveAt(chosen.Count - 1);
            }
            Visit(i + 1, objective, price, covered);
        }
        Visit(0, 0m, 0, 0);
        return best;
    }

    private static Selection Greedy(List<Option> options, Func<long, bool> fits)
    {
        var chosen = new List<Option>();
        long price = 0;
        foreach (var o in options.Where(o => o.Net > 0).OrderByDescending(o => o.Net).ThenBy(o => o.Price).ThenBy(o => o.Id, StringComparer.Ordinal))
            if (o.Price <= long.MaxValue - price && fits(price + o.Price) && Compatible(o, chosen)) { chosen.Add(o); price += o.Price; }
        var ids = chosen.Select(o => o.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        return new Selection(ids, chosen.Sum(o => o.Net), price, chosen.Sum(o => o.Alpha), chosen.Sum(o => o.Creator), chosen.Sum(o => o.Coverage));
    }
}
