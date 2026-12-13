using Bliss.Domain.Economics;
using Xunit;

namespace Bliss.Tests.Domain;

// AGM-015 T03 section 13: multi-product sequencing gaps on the reused PortfolioSequence (from #923 e6fbd05).
// All weights, saturation rates, bounds and order terms are SYNTHETIC_TEST_ONLY; none is fitted or real.
public sealed class PortfolioSequenceSection13Tests
{
    private static readonly Guid A = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    private static readonly Guid C = Guid.Parse("c0000000-0000-4000-8000-000000000003");
    private static readonly PortfolioProduct[] Products = [new(A, 2m, 0.02m), new(B, 1m, 0.04m)];
    private static readonly PortfolioOrderEffect[] Terms = [new(A, B, 0.5m), new(B, A, -0.2m)];
    private static int slot;

    private static PortfolioPlacement Placement(int duration, params PortfolioSegment[] segments) =>
        new(Guid.Parse($"00000000-0000-4000-8000-{Interlocked.Increment(ref slot):D12}"), duration, duration, segments);

    private static string Code(Action act) => Assert.Throws<ArgumentException>(act).Message;

    [Fact]
    public void Same_product_time_is_aggregated_across_segments_and_placements_before_diminishing_returns()
    {
        var aggregated = PortfolioSequence.Evaluate(false, Products, [Placement(120, new(A, 120)), Placement(60, new(B, 60))]);
        var split = PortfolioSequence.Evaluate(false, Products,
            [Placement(60, new(A, 30), new(B, 30)), Placement(60, new(A, 60)), Placement(60, new(B, 30), new(A, 30))]);
        Assert.Equal(120, split.ProductSeconds[A]);
        Assert.Equal(60, split.ProductSeconds[B]);
        Assert.Equal(aggregated.ProductUtility!.Value, split.ProductUtility!.Value, 12);
        Assert.Equal(split.TotalSeconds, split.ProductSeconds.Values.Sum());
    }

    [Fact]
    public void Duplicate_empty_and_unlisted_product_identities_are_refused()
    {
        Assert.Equal("INVALID_MERCHANT_PRODUCT", Code(() => PortfolioSequence.Evaluate(true, [new(A, 1m, 0.1m), new(A, 2m, 0.1m)], [Placement(60, new(A, 60))])));
        Assert.Equal("INVALID_MERCHANT_PRODUCT", Code(() => PortfolioSequence.Evaluate(true, [new(Guid.Empty, 1m, 0.1m)], [Placement(60, new(A, 60))])));
        Assert.Equal("INVALID_PRODUCT_SEGMENT", Code(() => PortfolioSequence.Evaluate(true, Products, [Placement(60, new(C, 60))])));
    }

    [Fact]
    public void Per_product_minimum_and_maximum_allocations_are_enforced_at_the_boundary()
    {
        PortfolioProduct[] Bounded(int? min, int? max) => [new(A, 2m, 0.02m, min, max), new(B, 1m, 0.04m)];
        var plan = new[] { Placement(120, new(A, 90), new(B, 30)) };
        Assert.Equal(90, PortfolioSequence.Evaluate(true, Bounded(90, 90), plan).ProductSeconds[A]);
        Assert.Equal("PRODUCT_ALLOCATION_OUT_OF_RANGE", Code(() => PortfolioSequence.Evaluate(true, Bounded(91, null), plan)));
        Assert.Equal("PRODUCT_ALLOCATION_OUT_OF_RANGE", Code(() => PortfolioSequence.Evaluate(true, Bounded(null, 89), plan)));
        // A listed product with an approved minimum cannot be silently left out.
        Assert.Equal("PRODUCT_ALLOCATION_OUT_OF_RANGE",
            Code(() => PortfolioSequence.Evaluate(true, [new(A, 2m, 0.02m), new(B, 1m, 0.04m, 30)], [Placement(60, new(A, 60))])));
        Assert.Equal("INVALID_MERCHANT_PRODUCT", Code(() => PortfolioSequence.Evaluate(true, Bounded(60, 30), plan)));
        Assert.Equal("INVALID_MERCHANT_PRODUCT", Code(() => PortfolioSequence.Evaluate(true, Bounded(-1, null), plan)));
    }

    [Fact]
    public void An_exact_required_total_duration_is_conserved_or_refused()
    {
        var plan = new[] { Placement(120, new(A, 90), new(B, 30)), Placement(60, new(B, 60)) };
        var result = PortfolioSequence.Evaluate(false, Products, plan, requiredTotalSeconds: 180);
        Assert.Equal(180, result.TotalSeconds);
        Assert.Equal(180, result.ProductSeconds.Values.Sum());
        Assert.Equal("TOTAL_DURATION_MISMATCH", Code(() => PortfolioSequence.Evaluate(false, Products, plan, requiredTotalSeconds: 150)));
        Assert.Equal("INVALID_PORTFOLIO_CONFIGURATION", Code(() => PortfolioSequence.Evaluate(false, Products, plan, requiredTotalSeconds: 29)));
        Assert.Equal("INVALID_PORTFOLIO_CONFIGURATION", Code(() => PortfolioSequence.Evaluate(false, Products, plan, requiredTotalSeconds: 301)));
    }

    [Fact]
    public void Missing_weights_make_utility_unknown_without_relaxing_any_allocation_check()
    {
        PortfolioProduct[] products = [new(A, 2m, 0.02m), new(B, null, 0.04m), new(C, null, null)];
        var allocatedUnknown = PortfolioSequence.Evaluate(true, products, [Placement(90, new(A, 60), new(B, 30))]);
        Assert.Null(allocatedUnknown.ProductUtility);
        Assert.Equal(PortfolioStatuses.MissingEmpiricalInput, allocatedUnknown.UtilityStatus);
        Assert.Equal(90, allocatedUnknown.TotalSeconds);

        // Unknown inputs of a product that receives no time do not block a utility for the products that do.
        var onlyKnown = PortfolioSequence.Evaluate(true, products, [Placement(60, new(A, 60))]);
        Assert.Equal(PortfolioStatuses.Available, onlyKnown.UtilityStatus);
        Assert.Equal(2d * (1d - Math.Exp(-0.02d * 60)), onlyKnown.ProductUtility!.Value, 12);

        Assert.Equal("SEGMENT_DURATION_MISMATCH",
            Code(() => PortfolioSequence.Evaluate(true, products, [Placement(90, new(A, 60), new(B, 29))])));
    }

    [Fact]
    public void Order_effects_are_explicit_directed_terms_reported_separately_from_allocation_utility()
    {
        var ab = PortfolioSequence.Evaluate(true, Products, [Placement(120, new(A, 60), new(B, 60))], Terms);
        var ba = PortfolioSequence.Evaluate(true, Products, [Placement(120, new(B, 60), new(A, 60))], Terms);
        Assert.Equal(ab.ProductUtility!.Value, ba.ProductUtility!.Value, 12);   // same allocation, same utility
        Assert.Equal(0.5m, ab.OrderEffect);
        Assert.Equal(-0.2m, ba.OrderEffect);
        Assert.Equal(PortfolioStatuses.Available, ab.OrderEffectStatus);

        var none = PortfolioSequence.Evaluate(true, Products, [Placement(120, new(A, 60), new(B, 60))]);
        Assert.Null(none.OrderEffect);
        Assert.Equal(PortfolioStatuses.NotSupplied, none.OrderEffectStatus);

        var missing = PortfolioSequence.Evaluate(true, Products, [Placement(120, new(B, 60), new(A, 60))], [new(A, B, 0.5m)]);
        Assert.Null(missing.OrderEffect);
        Assert.Equal(PortfolioStatuses.MissingOrderTerm, missing.OrderEffectStatus);

        // Separate placements are separate breaks: no adjacency, so no order effect is claimed.
        var distributed = PortfolioSequence.Evaluate(false, Products, [Placement(60, new(A, 60)), Placement(60, new(B, 60))], Terms);
        Assert.Equal(0m, distributed.OrderEffect);
        Assert.Empty(distributed.Transitions);
    }

    [Fact]
    public void Splitting_or_interleaving_segments_cannot_multiply_an_order_effect()
    {
        var interleaved = PortfolioSequence.Evaluate(true, Products,
            [Placement(120, new(A, 20), new(B, 20), new(A, 20), new(B, 20), new(A, 20), new(B, 20))], Terms);
        Assert.Equal(new[] { (A, B), (B, A) }, interleaved.Transitions);
        Assert.Equal(0.3m, interleaved.OrderEffect);                              // each distinct transition once
        var consecutive = PortfolioSequence.Evaluate(true, Products, [Placement(120, new(A, 30), new(A, 30), new(B, 60))], Terms);
        Assert.Equal(new[] { (A, B) }, consecutive.Transitions);
        Assert.Equal(0.5m, consecutive.OrderEffect);
    }

    [Fact]
    public void Invalid_order_terms_are_refused_and_overflow_is_unavailable_not_thrown()
    {
        var plan = new[] { Placement(120, new(A, 60), new(B, 60)) };
        Assert.Equal("INVALID_ORDER_EFFECT", Code(() => PortfolioSequence.Evaluate(true, Products, plan, [new(A, A, 1m)])));
        Assert.Equal("INVALID_ORDER_EFFECT", Code(() => PortfolioSequence.Evaluate(true, Products, plan, [new(A, C, 1m)])));
        Assert.Equal("INVALID_ORDER_EFFECT", Code(() => PortfolioSequence.Evaluate(true, Products, plan, [new(A, B, 1m), new(A, B, 2m)])));

        var huge = PortfolioSequence.Evaluate(true, Products, [Placement(90, new(A, 30), new(B, 30), new(A, 30))],
            [new(A, B, decimal.MaxValue), new(B, A, decimal.MaxValue)]);
        Assert.Null(huge.OrderEffect);
        Assert.Equal(PortfolioStatuses.OutOfRange, huge.OrderEffectStatus);
    }

    [Fact]
    public void Evidence_labels_are_echoed_never_promoted_and_evaluation_is_deterministic()
    {
        var plan = new[] { Placement(120, new(A, 60), new(B, 60)) };
        var labelled = PortfolioSequence.Evaluate(true, Products, plan, Terms,
            weightsEvidenceClass: DurationEvidenceClasses.SyntheticTestOnly, orderEvidenceClass: "VERIFIED");
        Assert.Equal(DurationEvidenceClasses.SyntheticTestOnly, labelled.WeightsEvidenceClass);
        Assert.Equal(DurationEvidenceClasses.Unknown, labelled.OrderEvidenceClass);
        Assert.Equal(DurationEvidenceClasses.Unknown, PortfolioSequence.Evaluate(true, Products, plan).WeightsEvidenceClass);

        var first = PortfolioSequence.Evaluate(true, Products, plan, Terms);
        var second = PortfolioSequence.Evaluate(true, Products, plan, Terms);
        Assert.Equal(BitConverter.DoubleToInt64Bits(first.ProductUtility!.Value), BitConverter.DoubleToInt64Bits(second.ProductUtility!.Value));
        Assert.Equal(first.OrderEffect, second.OrderEffect);
        Assert.Equal(first.Transitions, second.Transitions);
    }
}
