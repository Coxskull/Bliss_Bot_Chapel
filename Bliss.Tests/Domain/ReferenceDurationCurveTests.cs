using Bliss.Domain.Economics;

namespace Bliss.Tests.Domain;

public sealed class ReferenceDurationCurveTests
{
    [Fact]
    public void Owner_reference_anchors_are_exact_and_elasticity_is_calibrated()
    {
        var curve = new ReferenceDurationCurve(20m, 25m);
        Assert.Equal(20m, curve.ReferenceCpm(30));
        Assert.Equal(25m, curve.ReferenceCpm(60));
        Assert.InRange(curve.Elasticity, 0.321927d, 0.321929d);
        Assert.InRange(curve.ReferenceCpm(120), 31.2499m, 31.2501m);
    }

    [Fact]
    public void Local_anchors_scale_the_curve_without_fx_or_global_price_defaults()
    {
        var first = new ReferenceDurationCurve(20m, 25m);
        var second = new ReferenceDurationCurve(80m, 100m);
        foreach (var seconds in new[] { 15, 30, 60, 120, 180, 240, 300 })
            Assert.InRange(second.ReferenceCpm(seconds) - 4m * first.ReferenceCpm(seconds),
                -0.000001m, 0.000001m);
    }

    [Fact]
    public void Positive_calibration_is_monotonic_and_sublinear_for_owner_reference()
    {
        var curve = new ReferenceDurationCurve(20m, 25m);
        var previous = curve.ReferenceCpm(1);
        for (var seconds = 2; seconds <= 600; seconds++)
        {
            var next = curve.ReferenceCpm(seconds);
            Assert.True(next >= previous);
            Assert.True(next / seconds < previous / (seconds - 1));
            previous = next;
        }
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(20, 0)]
    [InlineData(-20, 25)]
    [InlineData(25, 20)]
    [InlineData(20, 41)]
    public void Invalid_anchors_are_rejected(int first, int second)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ReferenceDurationCurve(first, second));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(86401)]
    public void Invalid_duration_is_rejected(int seconds)
    {
        var curve = new ReferenceDurationCurve(20m, 25m);
        Assert.Throws<ArgumentOutOfRangeException>(() => curve.ReferenceCpm(seconds));
    }

    [Fact]
    public void Constant_and_linear_boundary_calibrations_are_explicit()
    {
        Assert.Equal(20m, new ReferenceDurationCurve(20m, 20m).ReferenceCpm(300));
        Assert.Equal(200m, new ReferenceDurationCurve(20m, 40m).ReferenceCpm(300));
    }
}
