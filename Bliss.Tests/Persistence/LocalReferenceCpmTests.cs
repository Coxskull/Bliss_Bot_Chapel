using Bliss.Domain.Economics;
using Bliss.Infrastructure.Persistence;
using Xunit;

namespace Bliss.Tests.Persistence;

public sealed class LocalReferenceCpmTests
{
    private static readonly Guid Market = Guid.Parse("a1000000-0000-4000-8000-000000000001");

    private static BenchmarkEvidenceItem Anchor(int seconds, decimal value)
    {
        var profile = new BenchmarkEvidenceProfile(
            "SYNTHETIC_CPM", "PH", "Example City", "RADIO", seconds,
            new BenchmarkDenominator("ELIGIBLE_IMPRESSIONS", 1000, null),
            "PHP", "PUBLISHER_EXPLICIT", null,
            new BenchmarkDate("2026", "YEAR", new DateOnly(2026, 1, 1)),
            new DateOnly(2026, 1, 2), null, "PUBLISHER_STATED_PRICE",
            "NOT_REPORTED", null, null, "test-v1", new string('a', 64), null,
            new string('b', 64), "Synthetic fixture only", null);
        return new BenchmarkEvidenceItem(Guid.NewGuid(), Market, "PH-EXAMPLE",
            "SYNTHETIC_CPM", value, null, null, "PHP", 2, null,
            new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), "MEDIUM",
            "VERIFIED", "Fixture", "https://example.test", true, profile, []);
    }

    private static LocalReferenceCpmResult Calculate(BenchmarkEvidenceItem a, BenchmarkEvidenceItem b)
        => LocalReferenceCpm.Calculate(Market, "PH", "Example City", "PHP", "RADIO", "test-v1", a, b, 120);

    [Fact]
    public void Qualified_local_anchors_preserve_scope_and_reference_math()
    {
        var a = Anchor(30, 80m);
        var b = Anchor(60, 100m);
        var result = Calculate(a, b);
        Assert.InRange(result.ReferenceCpm, 124.9999m, 125.0001m);
        Assert.Equal("PHP", result.Currency);
        Assert.Equal(2, result.CurrencyExponent);
        Assert.Equal(a.ObservationId, result.Anchor30Id);
        Assert.Equal(b.ObservationId, result.Anchor60Id);
    }

    [Fact]
    public void Per_spot_tariffs_and_unverified_candidates_cannot_be_relabelled_as_CPM()
    {
        var a = Anchor(30, 80m);
        var b = Anchor(60, 100m);
        Assert.Throws<InvalidOperationException>(() => Calculate(a with { VerificationStatus = "ESTIMATED" }, b));
        Assert.Throws<InvalidOperationException>(() => Calculate(a with {
            EvidenceProfile = a.EvidenceProfile! with { Denominator = new("SPOTS", 1, null) }
        }, b));
        Assert.Throws<InvalidOperationException>(() => Calculate(a with { SourceApproved = false }, b));
    }

    [Fact]
    public void Mixed_market_currency_or_calibration_cannot_be_pooled()
    {
        var a = Anchor(30, 80m);
        var b = Anchor(60, 100m);
        Assert.Throws<InvalidOperationException>(() => Calculate(a with { GeographicMarketId = Guid.NewGuid() }, b));
        Assert.Throws<InvalidOperationException>(() => Calculate(a with { Currency = "USD" }, b));
        Assert.Throws<InvalidOperationException>(() => Calculate(a with {
            EvidenceProfile = a.EvidenceProfile! with { CalibrationVersion = "test-v2" }
        }, b));
        Assert.Throws<InvalidOperationException>(() => Calculate(a with {
            EvidenceProfile = a.EvidenceProfile! with { Denominator = new("ELIGIBLE_IMPRESSIONS", 1000, 30) }
        }, b));
    }
}
