namespace Bliss.Domain.Economics;

/// <summary>Read-only multi-product creative planning over existing merchant opportunities
/// and approved inventory slots. No booking, quote, creative generation or delivery authority.</summary>
public sealed record PortfolioProduct(Guid OpportunityId, decimal PriorityWeight, decimal SaturationPerSecond);
public sealed record PortfolioSegment(Guid OpportunityId, int Seconds);
public sealed record PortfolioPlacement(Guid SlotId, int ApprovedSeconds, int DurationSeconds,
    IReadOnlyList<PortfolioSegment> Segments);
public sealed record PortfolioSequenceResult(int TotalSeconds, int PlacementCount,
    IReadOnlyDictionary<Guid, int> ProductSeconds, double ProductUtility);

public static class PortfolioSequence
{
    public static PortfolioSequenceResult Evaluate(bool continuous,
        IReadOnlyList<PortfolioProduct> merchantProducts,
        IReadOnlyList<PortfolioPlacement> placements)
    {
        ArgumentNullException.ThrowIfNull(merchantProducts);
        ArgumentNullException.ThrowIfNull(placements);
        if (merchantProducts.Count is < 1 or > 100 || placements.Count is < 1 or > 10 ||
            (continuous && placements.Count != 1))
            throw new ArgumentException("INVALID_PORTFOLIO_CONFIGURATION");
        var products = new Dictionary<Guid, PortfolioProduct>();
        foreach (var product in merchantProducts)
        {
            if (product.OpportunityId == Guid.Empty || product.PriorityWeight <= 0 ||
                product.SaturationPerSecond <= 0 || !products.TryAdd(product.OpportunityId, product))
                throw new ArgumentException("INVALID_MERCHANT_PRODUCT");
        }
        var slots = new HashSet<Guid>();
        var secondsByProduct = new Dictionary<Guid, int>();
        var total = 0;
        foreach (var placement in placements)
        {
            if (placement.SlotId == Guid.Empty || !slots.Add(placement.SlotId) ||
                placement.DurationSeconds is < 30 or > 300 ||
                placement.DurationSeconds > placement.ApprovedSeconds ||
                placement.Segments is null || placement.Segments.Count is < 1 or > 300)
                throw new ArgumentException("INVALID_PLACEMENT_CAPACITY");
            var segmentTotal = 0;
            foreach (var segment in placement.Segments)
            {
                if (!products.ContainsKey(segment.OpportunityId) || segment.Seconds is < 1 or > 300)
                    throw new ArgumentException("INVALID_PRODUCT_SEGMENT");
                segmentTotal += segment.Seconds;
                secondsByProduct[segment.OpportunityId] =
                    secondsByProduct.GetValueOrDefault(segment.OpportunityId) + segment.Seconds;
            }
            if (segmentTotal != placement.DurationSeconds)
                throw new ArgumentException("SEGMENT_DURATION_MISMATCH");
            total += segmentTotal;
            if (total > 300) throw new ArgumentException("TOTAL_DURATION_OUT_OF_RANGE");
        }
        // Repeated product segments must not restart the diminishing-return curve.
        // Utility is planning-only and does not model attention/fatigue or production cost yet.
        double utility = 0;
        foreach (var (id, seconds) in secondsByProduct)
        {
            var product = products[id];
            utility += (double)product.PriorityWeight *
                (1d - Math.Exp(-(double)product.SaturationPerSecond * seconds));
        }
        return new(total, placements.Count, secondsByProduct, utility);
    }
}
