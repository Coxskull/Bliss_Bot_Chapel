using Bliss.Domain.Commercial;

namespace Bliss.Domain.Economics;

/// <summary>One sold placement inside a candidate configuration. Every constraint is caller-supplied from existing
/// authoritative records (slot availability and holds, approved formats, creator consent, eligible windows); null
/// means unknown and is reported, never assumed. Supplying a value here establishes nothing: no reservation, hold,
/// consent or authority is created or inferred from an id.</summary>
/// <param name="Placement">Reused <see cref="PortfolioPlacement"/>: slot id, supplied eligible capacity, sold duration and product segments.</param>
/// <param name="StartSecond">Supplied start on the episode timeline; the placement occupies [Start, Start + Duration).</param>
/// <param name="WindowStartSecond">Supplied eligible window start (inclusive).</param>
/// <param name="WindowEndSecond">Supplied eligible window end (exclusive).</param>
/// <param name="SlotAvailable">Supplied availability (e.g. from the existing inventory guard); false refuses, null is unknown.</param>
/// <param name="CreatorConsent">Supplied creator consent for this placement; false refuses, null is unknown.</param>
/// <param name="ApprovedDurations">Supplied approved formats (seconds); the sold duration must be one of them. Null is unknown.</param>
/// <param name="CostMinor">Supplied integer cost in minor units of the comparison currency; null is unknown.</param>
public sealed record ConfigurationPlacement(
    PortfolioPlacement Placement, int? StartSecond, int? WindowStartSecond, int? WindowEndSecond,
    bool? SlotAvailable, bool? CreatorConsent, IReadOnlyList<int>? ApprovedDurations, long? CostMinor);

/// <summary>A candidate configuration (for example one 180s, three 60s or six 30s placements). Components are
/// explicitly supplied effect values in one compatible synthetic utility unit, keyed by
/// <see cref="PlacementComparisonComponents"/>; nothing is fitted or defaulted.</summary>
public sealed record PlacementConfiguration(string Id, IReadOnlyList<ConfigurationPlacement> Placements,
    IReadOnlyDictionary<string, decimal>? Components = null);

/// <summary>Supplied exclusivity: these two products may not both appear in one configuration.</summary>
public sealed record ProductConflict(Guid First, Guid Second);

public static class PlacementComparisonComponents
{
    public const string DistributedExposure = "DISTRIBUTED_EXPOSURE";
    public const string Attention = "ATTENTION";
    public const string Fatigue = "FATIGUE";
    public const string Repetition = "REPETITION";
    /// <summary>A cost effect already expressed in utility units by the caller. <see cref="ConfigurationAssessment.TotalCostMinor"/>
    /// is reported separately in money and is never converted into or added to the objective (no double counting).</summary>
    public const string Cost = "COST";
    public static readonly IReadOnlyList<string> Default = [DistributedExposure, Attention, Fatigue, Repetition, Cost];
}

public static class PlacementComparisonStatuses
{
    public const string Available = "AVAILABLE";
    public const string NoFeasibleConfiguration = "NO_FEASIBLE_CONFIGURATION";
    public const string AllocationDiffers = "UNAVAILABLE_PRODUCT_ALLOCATION_DIFFERS";
    public const string UnknownConstraint = "UNAVAILABLE_UNKNOWN_CONSTRAINT";
    public const string MissingComponent = "UNAVAILABLE_MISSING_COMPONENT";
}

public sealed record ConfigurationAssessment(
    string Id, bool Feasible, string? Refusal, int PlacementCount, int TotalSeconds,
    IReadOnlyDictionary<Guid, int>? ProductSeconds, double? AllocationUtility,
    IReadOnlyList<string> UnknownConstraints, long? TotalCostMinor, string CostStatus,
    decimal? Objective, IReadOnlyList<string> MissingComponents)
{
    /// <summary>Feasible and every constraint was supplied (none unknown).</summary>
    public bool Eligible => Feasible && UnknownConstraints.Count == 0;
}

/// <param name="Ranking">Configuration ids by objective (descending), ties by ordinal id. Empty unless
/// <see cref="RankingStatus"/> is AVAILABLE.</param>
public sealed record PlacementComparisonResult(
    IReadOnlyList<ConfigurationAssessment> Configurations, bool SameProductAllocation,
    string RankingStatus, IReadOnlyList<string> Ranking);

/// <summary>AGM-015 section 14: pure, bounded comparison of continuous versus distributed configurations that sell
/// the same aggregate product seconds. Reuses <see cref="PortfolioSequence"/> for durations (each sold placement
/// 30-300s, total 30-300s), capacity, duplicate slots and repeated-product aggregation, so allocation utility is
/// identical for equal aggregates. Distributed exposure, attention, fatigue, repetition and cost effects are
/// separate and count only when supplied; the complete objective is unavailable when any required component is
/// missing. No booking, hold, quote, settlement or optimizer: section 15 inventory optimization is out of scope.</summary>
public static class PlacementConfigurationComparison
{
    public const int MaximumConfigurations = 10;

    public static PlacementComparisonResult Compare(
        IReadOnlyList<PortfolioProduct> products, IReadOnlyList<PlacementConfiguration> configurations, string currency,
        IReadOnlyList<ProductConflict>? conflicts = null, IReadOnlyList<string>? requiredComponents = null)
    {
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(configurations);
        if (!Iso4217.TryExponent(currency, out _) || configurations.Count is < 1 or > MaximumConfigurations ||
            configurations.Any(c => c is null || string.IsNullOrWhiteSpace(c.Id) || c.Placements is null) ||
            configurations.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != configurations.Count)
            throw new ArgumentException("INVALID_COMPARISON");
        var required = requiredComponents ?? PlacementComparisonComponents.Default;
        if (required.Any(string.IsNullOrWhiteSpace) || required.Distinct(StringComparer.Ordinal).Count() != required.Count)
            throw new ArgumentException("INVALID_COMPARISON");
        var conflictPairs = conflicts ?? [];
        if (conflictPairs.Count > products.Count * products.Count ||
            conflictPairs.Any(p => p is null || p.First == p.Second || products.All(x => x.OpportunityId != p.First) ||
                products.All(x => x.OpportunityId != p.Second)))
            throw new ArgumentException("INVALID_PRODUCT_CONFLICT");

        var assessments = configurations.Select(c => Assess(products, c, conflictPairs, required)).ToArray();
        var feasible = assessments.Where(a => a.Feasible).ToArray();
        var same = feasible.Length > 0 && feasible.All(a => SameSeconds(a.ProductSeconds!, feasible[0].ProductSeconds!));

        string status;
        if (feasible.Length == 0) status = PlacementComparisonStatuses.NoFeasibleConfiguration;
        else if (!same) status = PlacementComparisonStatuses.AllocationDiffers;
        else if (feasible.Any(a => a.UnknownConstraints.Count > 0)) status = PlacementComparisonStatuses.UnknownConstraint;
        else if (feasible.Any(a => a.Objective is null)) status = PlacementComparisonStatuses.MissingComponent;
        else status = PlacementComparisonStatuses.Available;
        var ranking = status == PlacementComparisonStatuses.Available
            ? feasible.OrderByDescending(a => a.Objective!.Value).ThenBy(a => a.Id, StringComparer.Ordinal).Select(a => a.Id).ToArray()
            : [];
        return new(assessments, same, status, ranking);
    }

    private static bool SameSeconds(IReadOnlyDictionary<Guid, int> a, IReadOnlyDictionary<Guid, int> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static ConfigurationAssessment Assess(IReadOnlyList<PortfolioProduct> products, PlacementConfiguration c,
        IReadOnlyList<ProductConflict> conflicts, IReadOnlyList<string> required)
    {
        ConfigurationAssessment Refuse(string reason) =>
            new(c.Id, false, reason, c.Placements.Count, 0, null, null, [], null, PortfolioStatuses.NotSupplied, null, []);
        if (c.Placements.Any(p => p is null || p.Placement is null)) return Refuse("INVALID_PLACEMENT_CAPACITY");

        PortfolioSequenceResult sequence;
        try { sequence = PortfolioSequence.Evaluate(false, products, c.Placements.Select(p => p.Placement).ToArray()); }
        catch (ArgumentException e) { return Refuse(e.Message); }

        var unknown = new List<string>();
        var timed = new List<(int Start, int End)>();
        foreach (var p in c.Placements)
        {
            var slot = p.Placement.SlotId.ToString("D");
            var duration = p.Placement.DurationSeconds;
            if (p.SlotAvailable == false) return Refuse("SLOT_UNAVAILABLE");
            if (p.SlotAvailable is null) unknown.Add("SLOT_AVAILABILITY:" + slot);
            if (p.CreatorConsent == false) return Refuse("CREATOR_CONSENT_REFUSED");
            if (p.CreatorConsent is null) unknown.Add("CREATOR_CONSENT:" + slot);
            if (p.ApprovedDurations is null) unknown.Add("APPROVED_FORMAT:" + slot);
            else if (!p.ApprovedDurations.Contains(duration)) return Refuse("FORMAT_NOT_APPROVED");
            if (p.StartSecond is int start)
            {
                if (start < 0) return Refuse("INVALID_TIMING");
                var end = start + duration;
                if (p.WindowStartSecond is int ws && p.WindowEndSecond is int we)
                {
                    if (ws < 0 || we <= ws) return Refuse("INVALID_TIMING");
                    if (start < ws || end > we) return Refuse("OUTSIDE_ELIGIBLE_WINDOW");
                }
                else unknown.Add("ELIGIBLE_WINDOW:" + slot);
                timed.Add((start, end));
            }
            else unknown.Add("TIMING:" + slot);
        }
        // Half-open intervals: [0,60) and [60,120) touch but do not overlap.
        var ordered = timed.OrderBy(t => t.Start).ToArray();
        for (var i = 1; i < ordered.Length; i++)
            if (ordered[i].Start < ordered[i - 1].End) return Refuse("TIMING_OVERLAP");
        foreach (var pair in conflicts)
            if (sequence.ProductSeconds.ContainsKey(pair.First) && sequence.ProductSeconds.ContainsKey(pair.Second))
                return Refuse("PRODUCT_CONFLICT");

        long? cost = 0;
        var costStatus = PortfolioStatuses.Available;
        foreach (var p in c.Placements)
        {
            if (p.CostMinor is < 0) return Refuse("INVALID_COST");
            if (p.CostMinor is not long minor) { cost = null; costStatus = PortfolioStatuses.MissingEmpiricalInput; break; }
            try { cost = checked(cost!.Value + minor); }
            catch (OverflowException) { cost = null; costStatus = PortfolioStatuses.OutOfRange; break; }
        }

        var supplied = c.Components ?? new Dictionary<string, decimal>();
        var missing = required.Where(k => !supplied.ContainsKey(k)).ToArray();
        decimal? objective = null;
        if (missing.Length == 0 && sequence.ProductUtility is double utility)
        {
            try { objective = required.Aggregate((decimal)utility, (sum, k) => checked(sum + supplied[k])); }
            catch (OverflowException) { objective = null; }
        }
        return new(c.Id, true, null, c.Placements.Count, sequence.TotalSeconds, sequence.ProductSeconds, sequence.ProductUtility,
            unknown, cost, costStatus, objective, missing);
    }
}
