using Bliss.Domain.Economics;
using Xunit;

namespace Bliss.Tests.Domain;

public sealed class PortfolioSequenceTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private static readonly PortfolioProduct[] Products = [new(A, 2m, 0.02m), new(B, 1m, 0.04m)];
    private static PortfolioPlacement Placement(int duration, params (Guid Id, int Seconds)[] segments) =>
        new(Guid.NewGuid(), duration, duration, segments.Select(s => new PortfolioSegment(s.Id, s.Seconds)).ToArray());

    [Fact]
    public void Continuous_and_distributed_plans_conserve_duration_and_product_time()
    {
        var continuous = PortfolioSequence.Evaluate(true, Products,
            [Placement(180, (A, 120), (B, 60))]);
        var distributed = PortfolioSequence.Evaluate(false, Products,
            [Placement(60, (A, 60)), Placement(60, (B, 60)), Placement(60, (A, 60))]);
        Assert.Equal(180, continuous.TotalSeconds);
        Assert.Equal(180, distributed.TotalSeconds);
        Assert.Equal(1, continuous.PlacementCount);
        Assert.Equal(3, distributed.PlacementCount);
        Assert.Equal(120, distributed.ProductSeconds[A]);
        Assert.Equal(60, distributed.ProductSeconds[B]);
        Assert.Equal(continuous.ProductUtility!.Value, distributed.ProductUtility!.Value, 10);
    }

    [Fact]
    public void Repeated_segments_cannot_reset_product_saturation()
    {
        var once = PortfolioSequence.Evaluate(true, Products, [Placement(60, (A, 60))]);
        var split = PortfolioSequence.Evaluate(true, Products, [Placement(60, (A, 10), (A, 20), (A, 30))]);
        Assert.Equal(once.ProductUtility!.Value, split.ProductUtility!.Value, 10);
    }

    [Fact]
    public void Invalid_product_duration_and_slot_capacity_are_refused()
    {
        var slot = Placement(60, (A, 60));
        Assert.Throws<ArgumentException>(() => PortfolioSequence.Evaluate(true, Products, [slot, Placement(60, (B, 60))]));
        Assert.Throws<ArgumentException>(() => PortfolioSequence.Evaluate(false, Products, [slot, slot]));
        Assert.Throws<ArgumentException>(() => PortfolioSequence.Evaluate(true, Products, [slot with { ApprovedSeconds = 59 }]));
        Assert.Throws<ArgumentException>(() => PortfolioSequence.Evaluate(true, Products, [Placement(60, (A, 59))]));
        Assert.Throws<ArgumentException>(() => PortfolioSequence.Evaluate(true, Products, [Placement(60, (Guid.NewGuid(), 60))]));
        Assert.Throws<ArgumentException>(() => PortfolioSequence.Evaluate(true, Products, [Placement(29, (A, 29))]));
        Assert.Throws<ArgumentException>(() => PortfolioSequence.Evaluate(false, Products, [Placement(180, (A, 180)), Placement(180, (B, 180))]));
    }
}
