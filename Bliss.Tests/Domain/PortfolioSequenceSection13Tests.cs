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

    private static PortfolioPlacement Placement(int duration, params (Guid Id, int Seconds)[] segments) =>
        new(Guid.Parse($"00000000-0000-4000-8000-{Interlocked.Increment(ref slot):D12}"), duration, duration,
            segments.Select(s => new PortfolioSegment(s.Id, s.Seconds)).ToArray());

    private static string Code(Action act) => Assert.Throws<ArgumentException>(act).Message;

    [Fact]
    public void Same_product_time_is_aggregated_across_segments_and_placements_before_diminishing_returns()
    {
        var aggregated = PortfolioSequence.Evaluate(false, Products, [Placement(120, (A, 120)), Placement(60, (B, 60))]);
        var split = PortfolioSequence.Evaluate(false, Products,
            [Placement(60, (A, 30), (B, 30)), Placement(60, (A, 60)), Placement(60, (B, 30), (A, 30))]);
        Assert.Equal(120, split.ProductSeconds[A]);
        Assert.Equal(60, split.ProductSeconds[B]);
        Assert.Equal(aggregated.ProductUtility!.Value, split.ProductUtility!.Value, 12);
        Assert.Equal(split.TotalSeconds, split.ProductSeconds.Values.Sum());
    }

    [Fact]
    public void Duplicate_empty_and_unlisted_product_identities_are_refused()
    {
        Assert.Equal("INVALID_MERCHANT_PRODUCT", Code(() => PortfolioSequence.Evaluate(true, [new(A, 1m, 0.1m), new(A, 2m, 0.1m)], [Placement(60, (A, 60))])));
        Assert.Equal("INVALID_MERCHANT_PRODUCT", Code(() => PortfolioSequence.Evaluate(true, [new(Guid.Empty, 1m, 0.1m)], [Placement(60, (A, 60))])));
        Assert.Equal("INVALID_PRODUCT_SEGMENT", Code(() => PortfolioSequence.Evaluate(true, Products, [Placement(60, (C, 60))])));
    }

    [Fact]
    public void Per_product_minimum_and_maximum_allocations_are_enforced_at_the_boundary()
    {
        PortfolioProduct[] Bounded(int? min, int? max) => [new(A, 2m, 0.02m, min, max), new(B, 1m, 0.04m)];
        var plan = new[] { Placement(120, (A, 90), (B, 30)) };
        Assert.Equal(90, PortfolioSequence.Evaluate(true, Bounded(90, 90), plan).ProductSeconds[A]);
        Assert.Equal("PRODUCT_ALLOCATION_OUT_OF_RANGE", Code(() => PortfolioSequence.Evaluate(true, Bounded(91, null), plan)));
        Assert.Equal("PRODUCT_ALLOCATION_OUT_OF_RANGE", Code(() => PortfolioSequence.Evaluate(true, Bounded(null, 89), plan)));
        // Limits apply to selected products only: an authorized but unused product with a minimum is not mandated...
        Assert.Equal(60, PortfolioSequence.Evaluate(true, [new(A, 2m, 0.02m), new(B, 1m, 0.04m, 30)], [Placement(60, (A, 60))]).TotalSeconds);
        // ...unless mandatory inclusion is stated explicitly.
        Assert.Equal("REQUIRED_PRODUCT_MISSING",
            Code(() => PortfolioSequence.Evaluate(true, [new(A, 2m, 0.02m), new(B, 1m, 0.04m, 30, Required: true)], [Placement(60, (A, 60))])));
        // The minimum is checked against the aggregate of split segments, not each segment.
        Assert.Equal(30, PortfolioSequence.Evaluate(true, Bounded(30, null), [Placement(60, (A, 10), (A, 20), (B, 30))]).ProductSeconds[A]);
        Assert.Equal("PRODUCT_ALLOCATION_OUT_OF_RANGE",
            Code(() => PortfolioSequence.Evaluate(true, Bounded(30, null), [Placement(60, (A, 10), (A, 19), (B, 31))])));
        Assert.Equal("INVALID_MERCHANT_PRODUCT", Code(() => PortfolioSequence.Evaluate(true, Bounded(60, 30), plan)));
        Assert.Equal("INVALID_MERCHANT_PRODUCT", Code(() => PortfolioSequence.Evaluate(true, Bounded(-1, null), plan)));
    }

    [Fact]
    public void An_exact_required_total_duration_is_conserved_or_refused()
    {
        var plan = new[] { Placement(120, (A, 90), (B, 30)), Placement(60, (B, 60)) };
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
        var allocatedUnknown = PortfolioSequence.Evaluate(true, products, [Placement(90, (A, 60), (B, 30))]);
        Assert.Null(allocatedUnknown.ProductUtility);
        Assert.Equal(PortfolioStatuses.MissingEmpiricalInput, allocatedUnknown.UtilityStatus);
        Assert.Equal(90, allocatedUnknown.TotalSeconds);

        // Unknown inputs of a product that receives no time do not block a utility for the products that do.
        var onlyKnown = PortfolioSequence.Evaluate(true, products, [Placement(60, (A, 60))]);
        Assert.Equal(PortfolioStatuses.Available, onlyKnown.UtilityStatus);
        Assert.Equal(2d * (1d - Math.Exp(-0.02d * 60)), onlyKnown.ProductUtility!.Value, 12);

        Assert.Equal("SEGMENT_DURATION_MISMATCH",
            Code(() => PortfolioSequence.Evaluate(true, products, [Placement(90, (A, 60), (B, 29))])));
    }

    [Fact]
    public void Order_effects_are_explicit_directed_terms_reported_separately_from_allocation_utility()
    {
        var ab = PortfolioSequence.Evaluate(true, Products, [Placement(120, (A, 60), (B, 60))], Terms);
        var ba = PortfolioSequence.Evaluate(true, Products, [Placement(120, (B, 60), (A, 60))], Terms);
        Assert.Equal(ab.ProductUtility!.Value, ba.ProductUtility!.Value, 12);   // same allocation, same utility
        Assert.Equal(0.5m, ab.OrderEffect);
        Assert.Equal(-0.2m, ba.OrderEffect);
        Assert.Equal(PortfolioStatuses.Available, ab.OrderEffectStatus);

        var none = PortfolioSequence.Evaluate(true, Products, [Placement(120, (A, 60), (B, 60))]);
        Assert.Null(none.OrderEffect);
        Assert.Equal(PortfolioStatuses.NotSupplied, none.OrderEffectStatus);

        var missing = PortfolioSequence.Evaluate(true, Products, [Placement(120, (B, 60), (A, 60))], [new(A, B, 0.5m)]);
        Assert.Null(missing.OrderEffect);
        Assert.Equal(PortfolioStatuses.MissingOrderTerm, missing.OrderEffectStatus);

        // Separate placements are separate breaks: no adjacency, so no order effect is claimed.
        var distributed = PortfolioSequence.Evaluate(false, Products, [Placement(60, (A, 60)), Placement(60, (B, 60))], Terms);
        Assert.Equal(0m, distributed.OrderEffect);
        Assert.Empty(distributed.Transitions);
    }

    [Fact]
    public void Splitting_or_interleaving_segments_cannot_multiply_an_order_effect()
    {
        var interleaved = PortfolioSequence.Evaluate(true, Products,
            [Placement(120, (A, 20), (B, 20), (A, 20), (B, 20), (A, 20), (B, 20))], Terms);
        Assert.Equal(new[] { (A, B), (B, A) }, interleaved.Transitions);
        Assert.Equal(0.3m, interleaved.OrderEffect);                              // each distinct transition once
        var consecutive = PortfolioSequence.Evaluate(true, Products, [Placement(120, (A, 30), (A, 30), (B, 60))], Terms);
        Assert.Equal(new[] { (A, B) }, consecutive.Transitions);
        Assert.Equal(0.5m, consecutive.OrderEffect);
    }

    [Fact]
    public void Invalid_order_terms_are_refused_and_overflow_is_unavailable_not_thrown()
    {
        var plan = new[] { Placement(120, (A, 60), (B, 60)) };
        Assert.Equal("INVALID_ORDER_EFFECT", Code(() => PortfolioSequence.Evaluate(true, Products, plan, [new(A, A, 1m)])));
        Assert.Equal("INVALID_ORDER_EFFECT", Code(() => PortfolioSequence.Evaluate(true, Products, plan, [new(A, C, 1m)])));
        Assert.Equal("INVALID_ORDER_EFFECT", Code(() => PortfolioSequence.Evaluate(true, Products, plan, [new(A, B, 1m), new(A, B, 2m)])));

        var huge = PortfolioSequence.Evaluate(true, Products, [Placement(90, (A, 30), (B, 30), (A, 30))],
            [new(A, B, decimal.MaxValue), new(B, A, decimal.MaxValue)]);
        Assert.Null(huge.OrderEffect);
        Assert.Equal(PortfolioStatuses.OutOfRange, huge.OrderEffectStatus);
    }

    [Fact]
    public void Evidence_labels_are_echoed_never_promoted_and_evaluation_is_deterministic()
    {
        var plan = new[] { Placement(120, (A, 60), (B, 60)) };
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

    // ---- Corrections per executive 7665410693 / Factory 7665438254 ----

    private const decimal Kappa = 0.0231049060186648436472410707m;   // ln(2)/30, Factory SYNTHETIC_TEST_ONLY family
    private static readonly PortfolioProduct[] FactoryProducts = [new(A, 8m, Kappa, 30, 90), new(B, 4m, Kappa, 30, 60)];

    private static (Guid, int)[] Parse(string plan) =>
        plan.Split(',').Select(x => (x[0] == 'A' ? A : B, int.Parse(x[1..], System.Globalization.CultureInfo.InvariantCulture))).ToArray();

    [Theory]
    [InlineData("P01", "A60", 6.0)]
    [InlineData("P02", "A10,A20,A30", 6.0)]
    [InlineData("P03", "A60,B30", 8.0)]
    [InlineData("P04", "A30,B30,A30", 8.0)]
    [InlineData("P05", "B30,A60", 8.0)]
    [InlineData("P06", "A30,B60", 7.0)]
    [InlineData("P07", "A10,A20,B30", 6.0)]
    [InlineData("P08", "A90,B30", 9.0)]
    [InlineData("P09", "A30,A30", 6.0)]
    public void Factory_allocation_references_are_reproduced_with_selected_product_bounds(string id, string plan, double utility)
    {
        var segments = Parse(plan);
        var result = PortfolioSequence.Evaluate(true, FactoryProducts, [Placement(segments.Sum(s => s.Item2), segments)]);
        Assert.InRange(result.ProductUtility!.Value, utility - 1e-12, utility + 1e-12);
        Assert.Equal(segments.Sum(s => s.Item2), result.ProductSeconds.Values.Sum());
        Assert.True(id.Length == 3);
    }

    [Theory]
    [InlineData("O01", "A60,B30", "1")]
    [InlineData("O02", "B30,A60", "0")]
    [InlineData("O03", "A10,A20,A30,B30", "1")]
    public void Factory_order_references_adapted_as_supplied_net_directed_terms(string id, string plan, string order)
    {
        // Net terms AB = 2*3/4 - 1/2 = 1 and BA = 2*1/4 - 1/2 = 0 from the reference; its full 13/2 and 11/2 scores
        // also subtract fatigue and production cost, which this primitive does not model (FullObjectiveStatus).
        var segments = Parse(plan);
        var result = PortfolioSequence.Evaluate(true, FactoryProducts, [Placement(segments.Sum(s => s.Item2), segments)],
            [new(A, B, 1m), new(B, A, 0m)]);
        Assert.InRange(result.ProductUtility!.Value, 8.0 - 1e-12, 8.0 + 1e-12);
        Assert.Equal(decimal.Parse(order, System.Globalization.CultureInfo.InvariantCulture), result.OrderEffect);
        Assert.Equal(PortfolioStatuses.NotModelled, result.FullObjectiveStatus);
        Assert.True(id.Length == 3);
    }

    [Fact]
    public void A_missing_saturation_rate_on_a_selected_product_makes_utility_unavailable()
    {
        var result = PortfolioSequence.Evaluate(true, [new(A, 2m, null), new(B, 1m, 0.04m)], [Placement(60, (A, 30), (B, 30))]);
        Assert.Null(result.ProductUtility);
        Assert.Equal(PortfolioStatuses.MissingEmpiricalInput, result.UtilityStatus);
    }

    [Fact]
    public void Utility_is_bit_identical_for_every_permutation_of_an_equivalent_product_list()
    {
        // IEEE-754 witness: (1e16 + 1) + 1 == 1e16 but (1 + 1) + 1e16 == 1e16 + 2, so caller-order summation differs.
        var x = new PortfolioProduct(A, 10_000_000_000_000_000m, 1m);
        var y = new PortfolioProduct(B, 1m, 1m);
        var z = new PortfolioProduct(C, 1m, 1m);
        var plan = new[] { Placement(300, (A, 100), (B, 100), (C, 100)) };
        var bits = new[] { new[] { x, y, z }, new[] { z, y, x }, new[] { y, x, z }, new[] { y, z, x } }
            .Select(products => BitConverter.DoubleToInt64Bits(PortfolioSequence.Evaluate(true, products, plan).ProductUtility!.Value))
            .Distinct().ToArray();
        Assert.Single(bits);
    }

    [Fact]
    public void Order_terms_are_bounded_by_the_number_of_ordered_product_pairs()
    {
        var plan = new[] { Placement(120, (A, 60), (B, 60)) };
        Assert.Equal("INVALID_ORDER_EFFECT",
            Code(() => PortfolioSequence.Evaluate(true, Products, plan, [new(A, B, 1m), new(B, A, 1m), new(A, B, 1m)])));
    }

    [Fact]
    public void Maximum_size_witness_is_bounded_and_deterministic()
    {
        const decimal ln2 = 0.6931471805599453094172321215m;
        var ids = Enumerable.Range(1, 100).Select(i => Guid.Parse($"d0000000-0000-4000-8000-{i:D12}")).ToArray();
        var products = ids.Select(id => new PortfolioProduct(id, 1m, ln2, 1, 3)).ToArray();
        var segments = Enumerable.Range(0, 300).Select(i => (ids[i % 100], 1)).ToArray();
        var terms = ids.SelectMany(f => ids.Where(t => t != f).Select(t => new PortfolioOrderEffect(f, t, 0.01m))).ToArray();
        Assert.Equal(9900, terms.Length);

        var result = PortfolioSequence.Evaluate(true, products, [Placement(300, segments)], terms, requiredTotalSeconds: 300);
        Assert.All(result.ProductSeconds.Values, s => Assert.Equal(3, s));
        Assert.InRange(result.ProductUtility!.Value, 87.5 - 1e-12, 87.5 + 1e-12);        // 100 * (1 - 2^-3)
        Assert.Equal(100, result.Transitions.Count);                                      // p0->p1 ... p99->p0, each once
        Assert.Equal(1.00m, result.OrderEffect);

        Assert.Equal("INVALID_ORDER_EFFECT", Code(() => PortfolioSequence.Evaluate(true, products, [Placement(300, segments)],
            [.. terms, terms[0]])));
        Assert.Equal("INVALID_PORTFOLIO_CONFIGURATION", Code(() => PortfolioSequence.Evaluate(true,
            [.. products, new PortfolioProduct(Guid.Parse("d0000000-0000-4000-8000-000000000999"), 1m, ln2)], [Placement(300, segments)])));
    }
}
