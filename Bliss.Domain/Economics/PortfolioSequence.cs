namespace Bliss.Domain.Economics;

/// <summary>Read-only multi-product creative planning over existing merchant opportunities
/// and approved inventory slots. No booking, quote, creative generation or delivery authority.
/// The product list is the caller's already-resolved set of opportunities the merchant has authorized for this plan;
/// passing an id here does not establish membership, creator approval, consent or capacity.</summary>
/// <param name="PriorityWeight">Test-only or caller-supplied planning weight; null when unknown (never assumed).</param>
/// <param name="SaturationPerSecond">Diminishing-return rate per second; null when unknown (never assumed).</param>
/// <param name="MinimumSeconds">Optional approved minimum aggregate seconds, applied only if the product is selected
/// (receives any time). Being authorized does not oblige a product to appear.</param>
/// <param name="MaximumSeconds">Optional approved maximum aggregate seconds, applied only if the product is selected.</param>
/// <param name="Required">Explicit mandatory inclusion: the plan must allocate this product some time. Never inferred.</param>
public sealed record PortfolioProduct(Guid OpportunityId, decimal? PriorityWeight, decimal? SaturationPerSecond,
    int? MinimumSeconds = null, int? MaximumSeconds = null, bool Required = false);
public sealed record PortfolioSegment(Guid OpportunityId, int Seconds);
public sealed record PortfolioPlacement(Guid SlotId, int ApprovedSeconds, int DurationSeconds,
    IReadOnlyList<PortfolioSegment> Segments);

/// <summary>An explicitly supplied directed order effect: the planning value of product <paramref name="To"/>
/// immediately following product <paramref name="From"/> within one placement. Not fitted or inferred here.</summary>
public sealed record PortfolioOrderEffect(Guid From, Guid To, decimal Value);

/// <summary>Allocation utility (how many seconds each product gets, after aggregating repeated segments) and the
/// order effect (which product follows which) are reported separately. Either is null when its inputs are missing.
/// <see cref="OrderEffect"/> is only the sum of explicitly supplied net directed terms over the distinct transitions
/// present. It is not a full coherence/redundancy/fatigue/production-cost/attention objective: no such objective is
/// modelled here (<see cref="FullObjectiveStatus"/>), and no component is defaulted to zero.</summary>
public sealed record PortfolioSequenceResult(int TotalSeconds, int PlacementCount,
    IReadOnlyDictionary<Guid, int> ProductSeconds, double? ProductUtility)
{
    public string UtilityStatus { get; init; } = PortfolioStatuses.Available;
    public decimal? OrderEffect { get; init; }
    public string OrderEffectStatus { get; init; } = PortfolioStatuses.NotSupplied;
    /// <summary>Distinct directed product transitions found (consecutive same-product segments merged).</summary>
    public IReadOnlyList<(Guid From, Guid To)> Transitions { get; init; } = [];
    /// <summary>Echo of the caller's label for the utility weights; never promoted. See <see cref="DurationEvidenceClasses"/>.</summary>
    public string WeightsEvidenceClass { get; init; } = DurationEvidenceClasses.Unknown;
    public string OrderEvidenceClass { get; init; } = DurationEvidenceClasses.Unknown;
    /// <summary>Always NOT_MODELLED: a full planning objective needs components (fatigue, production cost,
    /// measured attention, coherence and redundancy) that this primitive neither receives nor infers.</summary>
    public string FullObjectiveStatus => PortfolioStatuses.NotModelled;
}

public static class PortfolioStatuses
{
    public const string Available = "AVAILABLE";
    public const string NotSupplied = "NOT_SUPPLIED";
    public const string MissingEmpiricalInput = "UNAVAILABLE_MISSING_EMPIRICAL_INPUT";
    public const string MissingOrderTerm = "UNAVAILABLE_MISSING_ORDER_TERM";
    public const string OutOfRange = "UNAVAILABLE_OUT_OF_RANGE";
    public const string NotModelled = "NOT_MODELLED";
}

public static class PortfolioSequence
{
    public const int MaximumTotalSeconds = 300;

    public static PortfolioSequenceResult Evaluate(bool continuous,
        IReadOnlyList<PortfolioProduct> merchantProducts,
        IReadOnlyList<PortfolioPlacement> placements,
        IReadOnlyList<PortfolioOrderEffect>? orderEffects = null,
        int? requiredTotalSeconds = null,
        string weightsEvidenceClass = DurationEvidenceClasses.Unknown,
        string orderEvidenceClass = DurationEvidenceClasses.Unknown)
    {
        ArgumentNullException.ThrowIfNull(merchantProducts);
        ArgumentNullException.ThrowIfNull(placements);
        if (merchantProducts.Count is < 1 or > 100 || placements.Count is < 1 or > 10 ||
            (continuous && placements.Count != 1) ||
            requiredTotalSeconds is < 30 or > MaximumTotalSeconds)
            throw new ArgumentException("INVALID_PORTFOLIO_CONFIGURATION");
        var products = new Dictionary<Guid, PortfolioProduct>();
        foreach (var product in merchantProducts)
        {
            if (product is null || product.OpportunityId == Guid.Empty || product.PriorityWeight <= 0 ||
                product.SaturationPerSecond <= 0 || product.MinimumSeconds is < 0 or > MaximumTotalSeconds ||
                product.MaximumSeconds is < 1 or > MaximumTotalSeconds ||
                product.MinimumSeconds > product.MaximumSeconds ||
                !products.TryAdd(product.OpportunityId, product))
                throw new ArgumentException("INVALID_MERCHANT_PRODUCT");
        }
        var slots = new HashSet<Guid>();
        var secondsByProduct = new Dictionary<Guid, int>();
        var transitions = new List<(Guid From, Guid To)>();
        var total = 0;
        foreach (var placement in placements)
        {
            if (placement is null || placement.SlotId == Guid.Empty || !slots.Add(placement.SlotId) ||
                placement.DurationSeconds is < 30 or > MaximumTotalSeconds ||
                placement.DurationSeconds > placement.ApprovedSeconds ||
                placement.Segments is null || placement.Segments.Count is < 1 or > MaximumTotalSeconds)
                throw new ArgumentException("INVALID_PLACEMENT_CAPACITY");
            var segmentTotal = 0;
            Guid? previous = null;
            foreach (var segment in placement.Segments)
            {
                if (segment is null || !products.ContainsKey(segment.OpportunityId) || segment.Seconds is < 1 or > MaximumTotalSeconds)
                    throw new ArgumentException("INVALID_PRODUCT_SEGMENT");
                segmentTotal += segment.Seconds;
                secondsByProduct[segment.OpportunityId] =
                    secondsByProduct.GetValueOrDefault(segment.OpportunityId) + segment.Seconds;
                // Consecutive segments of one product are one run: splitting it creates no transition.
                if (previous is Guid from && from != segment.OpportunityId && !transitions.Contains((from, segment.OpportunityId)))
                    transitions.Add((from, segment.OpportunityId));
                previous = segment.OpportunityId;
            }
            if (segmentTotal != placement.DurationSeconds)
                throw new ArgumentException("SEGMENT_DURATION_MISMATCH");
            total += segmentTotal;
            if (total > MaximumTotalSeconds) throw new ArgumentException("TOTAL_DURATION_OUT_OF_RANGE");
        }
        if (requiredTotalSeconds is int required && total != required)
            throw new ArgumentException("TOTAL_DURATION_MISMATCH");
        foreach (var product in merchantProducts)
        {
            if (!secondsByProduct.TryGetValue(product.OpportunityId, out var seconds))
            {
                if (product.Required) throw new ArgumentException("REQUIRED_PRODUCT_MISSING");
                continue;   // authorized but not selected: its limits do not apply
            }
            if (seconds < (product.MinimumSeconds ?? 0) || seconds > (product.MaximumSeconds ?? MaximumTotalSeconds))
                throw new ArgumentException("PRODUCT_ALLOCATION_OUT_OF_RANGE");
        }
        // Canonical order (by OpportunityId) so equivalent product lists in any order give a bit-identical result.
        var canonical = merchantProducts.OrderBy(p => p.OpportunityId).ToArray();

        // Allocation utility: repeated product segments are aggregated first so they cannot restart the
        // diminishing-return curve. Summed in canonical OpportunityId order for a deterministic result. Planning-only:
        // it does not model attention, fatigue or production cost, and weights are never fitted here.
        double? utility = 0d;
        var utilityStatus = PortfolioStatuses.Available;
        foreach (var product in canonical)
        {
            if (!secondsByProduct.TryGetValue(product.OpportunityId, out var seconds)) continue;
            if (product.PriorityWeight is not decimal weight || product.SaturationPerSecond is not decimal rate)
            {
                utility = null;
                utilityStatus = PortfolioStatuses.MissingEmpiricalInput;
                break;
            }
            utility += (double)weight * (1d - Math.Exp(-(double)rate * seconds));
        }

        // Order effect: only explicitly supplied directed terms, each distinct transition counted once, so
        // interleaving more segments cannot multiply an effect. A transition with no supplied term is unknown.
        decimal? order = null;
        var orderStatus = PortfolioStatuses.NotSupplied;
        if (orderEffects is not null)
        {
            // At most one term per ordered pair of distinct listed products: n(n-1), checked before enumeration.
            if (orderEffects.Count > products.Count * (products.Count - 1))
                throw new ArgumentException("INVALID_ORDER_EFFECT");
            var terms = new Dictionary<(Guid, Guid), decimal>();
            foreach (var term in orderEffects)
            {
                if (term is null || term.From == term.To || !products.ContainsKey(term.From) || !products.ContainsKey(term.To) ||
                    !terms.TryAdd((term.From, term.To), term.Value))
                    throw new ArgumentException("INVALID_ORDER_EFFECT");
            }
            order = 0m;
            orderStatus = PortfolioStatuses.Available;
            try
            {
                foreach (var transition in transitions)
                {
                    if (!terms.TryGetValue(transition, out var value))
                    {
                        order = null;
                        orderStatus = PortfolioStatuses.MissingOrderTerm;
                        break;
                    }
                    order = checked(order + value);
                }
            }
            catch (OverflowException) { order = null; orderStatus = PortfolioStatuses.OutOfRange; }
        }

        return new(total, placements.Count, secondsByProduct, utility)
        {
            UtilityStatus = utilityStatus, OrderEffect = order, OrderEffectStatus = orderStatus, Transitions = transitions,
            WeightsEvidenceClass = DurationEvidenceClasses.IsKnown(weightsEvidenceClass) ? weightsEvidenceClass : DurationEvidenceClasses.Unknown,
            OrderEvidenceClass = DurationEvidenceClasses.IsKnown(orderEvidenceClass) ? orderEvidenceClass : DurationEvidenceClasses.Unknown,
        };
    }
}
