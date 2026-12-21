using Bliss.Domain.Commercial;
using Bliss.Domain.Economics;

namespace Bliss.Infrastructure.Persistence;

/// <summary>Read-only reference valuation from explicitly selected, qualified local observations.
/// This is not a quote, settlement instruction, or permission to promote evidence.</summary>
public sealed record LocalReferenceCpmResult(
    Guid MarketId, string Currency, int CurrencyExponent, string MediaChannel,
    string SourceMarket, string CalibrationVersion, Guid Anchor30Id, Guid Anchor60Id,
    int DurationSeconds, decimal ReferenceCpm);

public static class LocalReferenceCpm
{
    public static LocalReferenceCpmResult Calculate(
        Guid marketId, string countryCode, string sourceMarket, string currency, string mediaChannel,
        string calibrationVersion, BenchmarkEvidenceItem anchor30, BenchmarkEvidenceItem anchor60,
        int durationSeconds)
    {
        if (marketId == Guid.Empty || string.IsNullOrWhiteSpace(countryCode) ||
            string.IsNullOrWhiteSpace(sourceMarket) || string.IsNullOrWhiteSpace(mediaChannel) ||
            string.IsNullOrWhiteSpace(calibrationVersion) || !Iso4217.TryExponent(currency, out var exponent))
            throw new ArgumentException("Explicit local reference scope and currency required.");
        if (anchor30.ObservationId == Guid.Empty || anchor60.ObservationId == Guid.Empty ||
            anchor30.ObservationId == anchor60.ObservationId)
            throw new ArgumentException("Two distinct reference observations required.");

        decimal Anchor(BenchmarkEvidenceItem item, int seconds)
        {
            var p = item.EvidenceProfile;
            if (item.GeographicMarketId != marketId || item.Currency != currency ||
                item.CurrencyExponent != exponent || !item.SourceApproved || !item.EvidenceComplete ||
                item.VerificationStatus != ObservationVerificationStatuses.Verified ||
                p is null || p.CountryCode != countryCode ||
                !string.Equals(p.SourceMarket, sourceMarket, StringComparison.OrdinalIgnoreCase) ||
                p.Currency != currency || p.CurrencyBasis != "PUBLISHER_EXPLICIT" ||
                p.MediaChannel != mediaChannel || p.CalibrationVersion != calibrationVersion ||
                p.DurationSeconds != seconds || p.Denominator.Unit != "ELIGIBLE_IMPRESSIONS" ||
                p.Denominator.Count != 1000 || p.BenchmarkAsOf is null ||
                item.Value is not decimal value || value <= 0 ||
                item.RangeLow is not null || item.RangeHigh is not null)
                throw new InvalidOperationException("LOCAL_CPM_ANCHOR_NOT_QUALIFIED");
            return value;
        }

        var first = Anchor(anchor30, 30);
        var second = Anchor(anchor60, 60);
        if (anchor30.EvidenceProfile!.Denominator.WindowDays != anchor60.EvidenceProfile!.Denominator.WindowDays)
            throw new InvalidOperationException("LOCAL_CPM_DENOMINATOR_WINDOW_MISMATCH");
        var curve = new ReferenceDurationCurve(first, second);
        return new(marketId, currency, exponent, mediaChannel, sourceMarket, calibrationVersion,
            anchor30.ObservationId, anchor60.ObservationId, durationSeconds, curve.ReferenceCpm(durationSeconds));
    }
}
