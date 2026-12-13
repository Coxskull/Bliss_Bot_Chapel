using Bliss.Domain.Commercial;

namespace Bliss.Domain.Economics;

/// <summary>One sold placement inside a candidate configuration. Every constraint is caller-supplied from existing
/// authoritative records (slot availability and holds, approved formats and durations, creator consent, eligible
/// windows, declared exclusive resources); null means unknown and is reported, never assumed. Supplying a value here
/// establishes nothing: no reservation, hold, consent or authority is created or inferred from an id.</summary>
/// <param name="SlotId">Existing slot identity (a label here, never availability or capacity evidence).</param>
/// <param name="DurationSeconds">Sold duration (30-300s per sold placement, enforced by <see cref="PortfolioSequence"/>).</param>
/// <param name="Segments">Product segments in play order; their seconds must sum to the sold duration.</param>
/// <param name="CapacitySeconds">Supplied eligible capacity for this slot. Null is UNKNOWN: the requested duration is
/// never substituted for it.</param>
/// <param name="ResourceId">Supplied declared exclusive resource (for example one creator's episode break track). Two
/// placements conflict in time only on the same resource; distinct resources are independent unless another supplied
/// exclusion says otherwise. Null is UNKNOWN, so overlap with this placement cannot be ruled out.</param>
/// <param name="StartSecond">Supplied start on the resource's declared comparison timeline; the placement occupies the
/// half-open interval [Start, Start + Duration). This is never inferred from a media offset or a wall clock.</param>
/// <param name="WindowStartSecond">Supplied eligible window start on the same timeline (inclusive).</param>
/// <param name="WindowEndSecond">Supplied eligible window end on the same timeline (exclusive).</param>
/// <param name="SlotAvailable">Supplied effective availability (for example from the existing inventory guard); false
/// refuses, null is unknown. A legacy default flag is not effective availability.</param>
/// <param name="CreatorConsent">Supplied creator consent for this placement; false refuses, null is unknown.</param>
/// <param name="ExclusivityClear">Supplied exclusivity status for this placement (category or competitor exclusivity
/// already evaluated by the caller); false refuses, null is unknown and never becomes conflict-free.</param>
/// <param name="Format">The requested creative format label.</param>
/// <param name="ApprovedFormats">Supplied explicitly approved formats; the requested format must be one of them.
/// Null (or no requested format) is unknown. Capacity or an approved duration is not format approval.</param>
/// <param name="ApprovedDurations">Supplied explicitly approved sold durations (seconds); the sold duration must be one
/// of them. Null is unknown. This is duration approval only, never format approval.</param>
/// <param name="PriceMinor">Supplied placement price (distributable amount) in minor units of the comparison
/// currency; settled per placement with the existing <see cref="PlacementSettlement"/>. Null is unknown.</param>
public sealed record ConfigurationPlacement(
    Guid SlotId, int DurationSeconds, IReadOnlyList<PortfolioSegment> Segments, int? CapacitySeconds,
    string? ResourceId, int? StartSecond, int? WindowStartSecond, int? WindowEndSecond,
    bool? SlotAvailable, bool? CreatorConsent, bool? ExclusivityClear,
    string? Format, IReadOnlyList<string>? ApprovedFormats, IReadOnlyList<int>? ApprovedDurations, long? PriceMinor);

/// <summary>A candidate configuration (for example one 180s, three 60s or six 30s placements).</summary>
/// <param name="Components">Explicitly supplied effect values in one compatible synthetic utility unit, keyed by
/// <see cref="PlacementComparisonComponents"/>; nothing is fitted or defaulted. Unknown keys are refused.</param>
/// <param name="MetricScope">Caller label for the definition, window and unit of the supplied components (for example
/// an equivalent-impression definition and comparison window). Rankings need every candidate to carry the same
/// non-empty scope; nothing is converted between scopes.</param>
/// <param name="ConfigurationCosts">Supplied configuration-level costs (for example one shared production, external
/// distribution, a legitimate external fee), reusing <see cref="CostLine"/>. Each line is added exactly once to the
/// configuration, never multiplied by the placement count. Null means the cost scope is UNKNOWN (no all-in total); an
/// explicit empty list means no additional costs. Placement revenue is already in each placement's price, so a
/// CREATOR_PLACEMENT line here is refused rather than counted twice.</param>
public sealed record PlacementConfiguration(string Id, IReadOnlyList<ConfigurationPlacement> Placements,
    IReadOnlyDictionary<string, decimal>? Components = null, string? MetricScope = null,
    IReadOnlyList<CostLine>? ConfigurationCosts = null);

/// <summary>Supplied exclusivity: these two products may not both appear in one configuration.</summary>
public sealed record ProductConflict(Guid First, Guid Second);

/// <summary>Supplied settlement terms for every placement price: the requested commission and the configured policy,
/// passed unchanged to <see cref="PlacementSettlement.Settle"/>.</summary>
public sealed record PlacementSettlementTerms(int CommissionBasisPoints, CommissionPolicy Policy, long CreatorFloorMinor = 0);

public static class PlacementComparisonComponents
{
    public const string DistributedExposure = "DISTRIBUTED_EXPOSURE";
    public const string Attention = "ATTENTION";
    public const string Fatigue = "FATIGUE";
    public const string Repetition = "REPETITION";
    /// <summary>A cost effect already expressed in utility units by the caller. Money is reported separately in minor
    /// units and is never converted into or added to the objective (no double counting).</summary>
    public const string Cost = "COST";
    /// <summary>Every component of the complete objective. A required set that omits any of them yields a scoped
    /// objective, which is labelled as such and never reported as the full objective.</summary>
    public static readonly IReadOnlyList<string> Default = [DistributedExposure, Attention, Fatigue, Repetition, Cost];
}

public static class PlacementComparisonStatuses
{
    /// <summary>Ranked on the complete objective (every component of <see cref="PlacementComparisonComponents.Default"/>).</summary>
    public const string Available = "AVAILABLE";
    /// <summary>Ranked on a caller-selected subset of components only; this is not the full objective.</summary>
    public const string ScopedObjectiveOnly = "AVAILABLE_SCOPED_OBJECTIVE_ONLY";
    public const string NoFeasibleConfiguration = "NO_FEASIBLE_CONFIGURATION";
    public const string AllocationDiffers = "UNAVAILABLE_PRODUCT_ALLOCATION_DIFFERS";
    public const string UnknownConstraint = "UNAVAILABLE_UNKNOWN_CONSTRAINT";
    public const string MissingComponent = "UNAVAILABLE_MISSING_COMPONENT";
    public const string IncomparableMetric = "UNAVAILABLE_INCOMPARABLE_METRIC_SCOPE";
}

/// <summary>Money for one configuration, all in minor units of <see cref="PlacementComparisonResult.CurrencyCode"/>.</summary>
/// <param name="PlacementPriceMinor">Sum of supplied placement prices; null if any is missing or the sum overflows.</param>
/// <param name="AlphaMinor">Sum of per-placement ALPHA commissions, each settled independently (per-placement rounding is
/// retained; the aggregate is never re-settled).</param>
/// <param name="CreatorMinor">Sum of per-placement creator amounts.</param>
/// <param name="ConfigurationCostMinor">Configuration-level costs, each line added once.</param>
/// <param name="SubtotalMinor">Placement prices plus configuration costs. ALPHA is already inside the placement prices
/// and is not added again.</param>
/// <param name="TaxMinor">Half-up tax on the subtotal at the supplied verified basis (the existing quote rounding).</param>
public sealed record ConfigurationMoney(
    long? PlacementPriceMinor, string PriceStatus,
    long? AlphaMinor, long? CreatorMinor, string SettlementStatus,
    long? ConfigurationCostMinor, string ConfigurationCostStatus,
    long? SubtotalMinor, long? TaxMinor, long? AllInMinor, string AllInStatus)
{
    public static readonly ConfigurationMoney None = new(null, PortfolioStatuses.NotSupplied, null, null,
        PortfolioStatuses.NotSupplied, null, PortfolioStatuses.NotSupplied, null, null, null, PortfolioStatuses.NotSupplied);
}

/// <param name="UnknownConstraints">Every required constraint that was not supplied (for example
/// <c>CAPACITY:&lt;slot&gt;</c>, <c>RESOURCE:&lt;slot&gt;</c>, <c>EXCLUSIVITY:&lt;slot&gt;</c>).</param>
/// <param name="Objective">Allocation utility plus every required component, or null.</param>
/// <param name="FullObjective">True only when the required set covers every component of the complete objective.</param>
public sealed record ConfigurationAssessment(
    string Id, bool Feasible, string? Refusal, int PlacementCount, int TotalSeconds,
    IReadOnlyDictionary<Guid, int>? ProductSeconds, double? AllocationUtility,
    IReadOnlyList<string> UnknownConstraints, ConfigurationMoney Money,
    decimal? Objective, bool FullObjective, IReadOnlyList<string> MissingComponents)
{
    /// <summary>Feasible and every constraint was supplied (none unknown).</summary>
    public bool Eligible => Feasible && UnknownConstraints.Count == 0;
}

/// <param name="Configurations">One assessment per input configuration, in input order.</param>
/// <param name="Ranking">Ids of the feasible configurations by objective (descending), ties by ordinal id. Infeasible
/// configurations are never ranked; they are listed with their refusal in <paramref name="Configurations"/>. Empty
/// unless <paramref name="RankingStatus"/> is AVAILABLE or AVAILABLE_SCOPED_OBJECTIVE_ONLY.</param>
/// <param name="ObjectiveComponents">The components the objective (and any ranking) covers.</param>
public sealed record PlacementComparisonResult(
    IReadOnlyList<ConfigurationAssessment> Configurations, bool SameProductAllocation,
    string RankingStatus, IReadOnlyList<string> Ranking, IReadOnlyList<string> ObjectiveComponents,
    string CurrencyCode, int CurrencyExponent);

/// <summary>AGM-015 section 14: pure, bounded comparison of continuous versus distributed configurations that sell
/// the same aggregate product seconds. Reuses <see cref="PortfolioSequence"/> for durations (each sold placement
/// 30-300s, total at most 300s, at most 10 placements), capacity, duplicate slots and repeated-product aggregation, so
/// allocation utility is identical for equal aggregates. Distributed exposure, attention, fatigue, repetition and cost
/// effects are separate and count only when supplied; the complete objective is unavailable when any component is
/// missing. Money reuses <see cref="PlacementSettlement"/> per placement and the existing half-up quote rounding.
/// No booking, hold, quote, payment, write or optimizer: section 15 inventory optimization is out of scope.</summary>
public static class PlacementConfigurationComparison
{
    /// <summary>Cost kinds already represented by <see cref="ConfigurationPlacement.PriceMinor"/>; refused as
    /// configuration-level costs so the same amount is never counted twice.</summary>
    public static readonly IReadOnlyList<string> PlacementCostKinds = ["CREATOR_PLACEMENT"];

    public const int MaximumConfigurations = 10;
    public const int MaximumPlacementsPerConfiguration = 10;
    public const int MaximumProducts = 100;
    public const int MaximumListEntries = 32;
    public const int MaximumLabelLength = 200;

    public static PlacementComparisonResult Compare(
        IReadOnlyList<PortfolioProduct> products, IReadOnlyList<PlacementConfiguration> configurations, string currency,
        IReadOnlyList<ProductConflict>? conflicts = null, IReadOnlyList<string>? requiredComponents = null,
        PlacementSettlementTerms? settlement = null, TaxBasis? tax = null)
    {
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(configurations);
        // Bound every collection by its count before enumerating it.
        if (!Iso4217.TryExponent(currency, out var exponent) ||
            products.Count is < 1 or > MaximumProducts ||
            configurations.Count is < 1 or > MaximumConfigurations ||
            configurations.Any(c => c is null || string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > MaximumLabelLength ||
                c.Placements is null || c.Placements.Count is < 1 or > MaximumPlacementsPerConfiguration ||
                c.Components is { Count: > MaximumListEntries } || c.ConfigurationCosts is { Count: > MaximumListEntries } ||
                c.MetricScope is { Length: > MaximumLabelLength }) ||
            configurations.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != configurations.Count)
            throw new ArgumentException("INVALID_COMPARISON");
        var required = requiredComponents ?? PlacementComparisonComponents.Default;
        if (required.Count > PlacementComparisonComponents.Default.Count ||
            required.Any(k => !PlacementComparisonComponents.Default.Contains(k)) ||
            required.Distinct(StringComparer.Ordinal).Count() != required.Count)
            throw new ArgumentException("INVALID_COMPARISON");
        var conflictPairs = conflicts ?? [];
        if (conflictPairs.Count > MaximumListEntries ||
            conflictPairs.Any(p => p is null || p.First == p.Second || products.All(x => x?.OpportunityId != p.First) ||
                products.All(x => x?.OpportunityId != p.Second)))
            throw new ArgumentException("INVALID_PRODUCT_CONFLICT");

        var full = PlacementComparisonComponents.Default.All(k => required.Contains(k));
        var assessments = configurations
            .Select(c => Assess(products, c, conflictPairs, required, full, currency, settlement, tax)).ToArray();
        var feasible = assessments.Where(a => a.Feasible).ToArray();
        var same = feasible.Length > 0 && feasible.All(a => SameSeconds(a.ProductSeconds!, feasible[0].ProductSeconds!));
        var scopes = configurations.Where((_, i) => assessments[i].Feasible).Select(c => c.MetricScope).Distinct().ToArray();

        string status;
        if (feasible.Length == 0) status = PlacementComparisonStatuses.NoFeasibleConfiguration;
        else if (!same) status = PlacementComparisonStatuses.AllocationDiffers;
        else if (feasible.Any(a => a.UnknownConstraints.Count > 0)) status = PlacementComparisonStatuses.UnknownConstraint;
        else if (feasible.Any(a => a.Objective is null)) status = PlacementComparisonStatuses.MissingComponent;
        else if (required.Count > 0 && (scopes.Length != 1 || string.IsNullOrWhiteSpace(scopes[0])))
            status = PlacementComparisonStatuses.IncomparableMetric;
        else status = full ? PlacementComparisonStatuses.Available : PlacementComparisonStatuses.ScopedObjectiveOnly;
        var ranked = status is PlacementComparisonStatuses.Available or PlacementComparisonStatuses.ScopedObjectiveOnly;
        var ranking = ranked
            ? feasible.OrderByDescending(a => a.Objective!.Value).ThenBy(a => a.Id, StringComparer.Ordinal).Select(a => a.Id).ToArray()
            : [];
        return new(assessments, same, status, ranking, required.ToArray(), currency, exponent);
    }

    private static bool SameSeconds(IReadOnlyDictionary<Guid, int> a, IReadOnlyDictionary<Guid, int> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static ConfigurationAssessment Assess(IReadOnlyList<PortfolioProduct> products, PlacementConfiguration c,
        IReadOnlyList<ProductConflict> conflicts, IReadOnlyList<string> required, bool full, string currency,
        PlacementSettlementTerms? settlement, TaxBasis? tax)
    {
        ConfigurationAssessment Refuse(string reason) =>
            new(c.Id, false, reason, c.Placements.Count, 0, null, null, [], ConfigurationMoney.None, null, full, []);
        foreach (var p in c.Placements)
            if (p is null || p.Segments is null || p.Segments.Count > PortfolioSequence.MaximumTotalSeconds ||
                p.ApprovedFormats is { Count: > MaximumListEntries } || p.ApprovedDurations is { Count: > MaximumListEntries } ||
                p.ResourceId is { Length: > MaximumLabelLength } || p.Format is { Length: > MaximumLabelLength })
                return Refuse("INVALID_PLACEMENT_INPUT");
        if (c.Components is { } suppliedKeys && suppliedKeys.Keys.Any(k => !PlacementComparisonComponents.Default.Contains(k)))
            return Refuse("UNKNOWN_COMPONENT");

        PortfolioSequenceResult sequence;
        try
        {
            // Unknown capacity is evaluated at the sold duration only so that the shared duration rules still apply;
            // it is reported as CAPACITY unknown below and never treated as supplied capacity.
            sequence = PortfolioSequence.Evaluate(false, products, c.Placements
                .Select(p => new PortfolioPlacement(p.SlotId, p.CapacitySeconds ?? p.DurationSeconds, p.DurationSeconds, p.Segments))
                .ToArray());
        }
        catch (ArgumentException e) { return Refuse(e.Message); }

        var unknown = new List<string>();
        var timed = new List<(string Resource, long Start, long End)>();
        foreach (var p in c.Placements)
        {
            var slot = p.SlotId.ToString("D");
            var duration = p.DurationSeconds;
            if (p.CapacitySeconds is null) unknown.Add("CAPACITY:" + slot);
            if (p.SlotAvailable == false) return Refuse("SLOT_UNAVAILABLE");
            if (p.SlotAvailable is null) unknown.Add("SLOT_AVAILABILITY:" + slot);
            if (p.CreatorConsent == false) return Refuse("CREATOR_CONSENT_REFUSED");
            if (p.CreatorConsent is null) unknown.Add("CREATOR_CONSENT:" + slot);
            if (p.ExclusivityClear == false) return Refuse("EXCLUSIVITY_CONFLICT");
            if (p.ExclusivityClear is null) unknown.Add("EXCLUSIVITY:" + slot);
            if (p.ApprovedFormats is null || string.IsNullOrWhiteSpace(p.Format)) unknown.Add("APPROVED_FORMAT:" + slot);
            else if (!p.ApprovedFormats.Contains(p.Format, StringComparer.Ordinal)) return Refuse("FORMAT_NOT_APPROVED");
            if (p.ApprovedDurations is null) unknown.Add("APPROVED_DURATION:" + slot);
            else if (!p.ApprovedDurations.Contains(duration)) return Refuse("DURATION_NOT_APPROVED");

            if (p.StartSecond is int start)
            {
                // 64-bit end: int.MaxValue - 10 + 30 must not wrap around past a window end.
                var end = (long)start + duration;
                if (p.WindowStartSecond is int ws && p.WindowEndSecond is int we)
                {
                    if (we <= ws) return Refuse("INVALID_TIMING");
                    if (start < ws || end > we) return Refuse("OUTSIDE_ELIGIBLE_WINDOW");
                }
                else unknown.Add("ELIGIBLE_WINDOW:" + slot);
                if (string.IsNullOrWhiteSpace(p.ResourceId)) unknown.Add("RESOURCE:" + slot);
                else timed.Add((p.ResourceId, start, end));
            }
            else unknown.Add("TIMING:" + slot);
        }
        // Half-open intervals on the same declared exclusive resource: [0,60) and [60,120) touch but do not overlap.
        // Distinct resources are independent; no global overlap ban is invented.
        foreach (var resource in timed.GroupBy(t => t.Resource, StringComparer.Ordinal))
        {
            var ordered = resource.OrderBy(t => t.Start).ToArray();
            for (var i = 1; i < ordered.Length; i++)
                if (ordered[i].Start < ordered[i - 1].End) return Refuse("TIMING_OVERLAP");
        }
        foreach (var pair in conflicts)
            if (sequence.ProductSeconds.ContainsKey(pair.First) && sequence.ProductSeconds.ContainsKey(pair.Second))
                return Refuse("PRODUCT_CONFLICT");

        var money = Money(c, currency, settlement, tax, out var moneyRefusal);
        if (moneyRefusal is not null) return Refuse(moneyRefusal);

        var supplied = c.Components ?? new Dictionary<string, decimal>();
        var missing = required.Where(k => !supplied.ContainsKey(k)).ToArray();
        decimal? objective = null;
        if (missing.Length == 0 && sequence.ProductUtility is double utility)
        {
            try { objective = required.Aggregate((decimal)utility, (sum, k) => checked(sum + supplied[k])); }
            catch (OverflowException) { objective = null; }
        }
        return new(c.Id, true, null, c.Placements.Count, sequence.TotalSeconds, sequence.ProductSeconds, sequence.ProductUtility,
            unknown, money, objective, full, missing);
    }

    private static ConfigurationMoney Money(PlacementConfiguration c, string currency, PlacementSettlementTerms? terms,
        TaxBasis? tax, out string? refusal)
    {
        refusal = null;
        // Validate every supplied amount first: a missing or overflowing early entry must not hide a later invalid one.
        for (var i = 0; i < c.Placements.Count; i++)
            if (c.Placements[i].PriceMinor is <= 0) { refusal = "INVALID_PRICE:" + i; return ConfigurationMoney.None; }
        var costsSupplied = c.ConfigurationCosts is not null;
        var costs = c.ConfigurationCosts ?? [];
        for (var i = 0; i < costs.Count; i++)
        {
            var line = costs[i];
            if (line is null || !CustomQuoteCalculator.CostKinds.Contains(line.Kind, StringComparer.Ordinal) || line.AmountMinor <= 0)
            { refusal = "INVALID_CONFIGURATION_COST:" + i; return ConfigurationMoney.None; }
            if (PlacementCostKinds.Contains(line.Kind, StringComparer.Ordinal))
            { refusal = "PLACEMENT_COST_COUNTED_TWICE:" + i; return ConfigurationMoney.None; }
            // No exchange-rate conversion: a cost in another currency makes this configuration incomparable.
            if (!string.Equals(line.CurrencyCode, currency, StringComparison.Ordinal))
            { refusal = "CONFIGURATION_COST_CURRENCY_MISMATCH:" + i; return ConfigurationMoney.None; }
        }

        long? price = 0;
        var priceStatus = PortfolioStatuses.Available;
        foreach (var p in c.Placements)
        {
            if (p.PriceMinor is not long minor) { price = null; priceStatus = PortfolioStatuses.MissingEmpiricalInput; continue; }
            if (price is null) continue;
            try { price = checked(price.Value + minor); }
            catch (OverflowException) { price = null; priceStatus = PortfolioStatuses.OutOfRange; }
        }

        long? alpha = null, creator = null;
        var settlementStatus = PortfolioStatuses.NotSupplied;
        if (terms is not null && priceStatus == PortfolioStatuses.Available)
        {
            long a = 0, cr = 0;
            settlementStatus = PortfolioStatuses.Available;
            foreach (var p in c.Placements)
            {
                // Each placement is settled independently by the existing engine; the aggregate is never re-settled.
                var split = PlacementSettlement.Settle(p.PriceMinor!.Value, terms.CommissionBasisPoints, terms.CreatorFloorMinor, terms.Policy);
                if (!split.Feasible) { settlementStatus = split.Refusal!; break; }
                a += split.AlphaMinor;   // cannot overflow: alpha + creator per placement equals its price, whose sum fits
                cr += split.CreatorMinor;
            }
            if (settlementStatus == PortfolioStatuses.Available) { alpha = a; creator = cr; }
        }
        else if (terms is not null) settlementStatus = priceStatus;

        // Unknown cost scope (null) is not "no costs" (explicit empty list): only the latter yields a total.
        long? configurationCost = null;
        var costStatus = PortfolioStatuses.NotSupplied;
        if (costsSupplied)
        {
            costStatus = PortfolioStatuses.Available;
            try { configurationCost = checked(costs.Sum(l => l.AmountMinor)); }
            catch (OverflowException) { costStatus = PortfolioStatuses.OutOfRange; }
            if (costStatus == PortfolioStatuses.Available && costs.Any(l => !l.Verified || string.IsNullOrWhiteSpace(l.EvidenceReference)))
                costStatus = PortfolioStatuses.MissingEmpiricalInput;
        }

        long? subtotal = null, taxMinor = null, allIn = null;
        string allInStatus;
        if (priceStatus != PortfolioStatuses.Available) allInStatus = priceStatus;
        else if (costStatus != PortfolioStatuses.Available) allInStatus = costStatus;
        else if (tax is null || !tax.Verified || tax.RateBasisPoints is < 0 or > 10_000 ||
                 string.IsNullOrWhiteSpace(tax.Jurisdiction) || string.IsNullOrWhiteSpace(tax.SourceReference))
        {
            allInStatus = PortfolioStatuses.MissingEmpiricalInput;
            try { subtotal = checked(price!.Value + configurationCost!.Value); } catch (OverflowException) { allInStatus = PortfolioStatuses.OutOfRange; }
        }
        else
        {
            try
            {
                subtotal = checked(price!.Value + configurationCost!.Value);
                taxMinor = CustomQuoteCalculator.RoundHalfUp(subtotal.Value, tax.RateBasisPoints);
                allIn = checked(subtotal.Value + taxMinor.Value);
                allInStatus = PortfolioStatuses.Available;
            }
            catch (OverflowException) { subtotal = null; taxMinor = null; allIn = null; allInStatus = PortfolioStatuses.OutOfRange; }
        }
        return new(price, priceStatus, alpha, creator, settlementStatus, configurationCost, costStatus,
            subtotal, taxMinor, allIn, allInStatus);
    }
}
