namespace Bliss.Domain.Economics;

/// <summary>
/// AGM-015 reference valuation only, never a quote or settlement amount.
/// Calibrate in one explicitly chosen market/currency with positive 30s
/// and 60s CPM anchors. No production defaults or implicit FX conversion.
/// </summary>
public sealed class ReferenceDurationCurve
{
    public decimal Cpm30Seconds { get; }
    public decimal Cpm60Seconds { get; }
    public double Elasticity { get; }

    public ReferenceDurationCurve(decimal cpm30Seconds, decimal cpm60Seconds)
    {
        if (cpm30Seconds <= 0 || cpm60Seconds <= 0 ||
            cpm60Seconds < cpm30Seconds)
            throw new ArgumentOutOfRangeException(nameof(cpm60Seconds),
                "Reference anchors must be positive and nondecreasing.");
        // A diminishing-return curve must not be superlinear.
        if (cpm60Seconds / 2m > cpm30Seconds)
            throw new ArgumentOutOfRangeException(nameof(cpm60Seconds),
                "Reference duration elasticity cannot exceed one.");
        Cpm30Seconds = cpm30Seconds;
        Cpm60Seconds = cpm60Seconds;
        Elasticity = Math.Clamp(Math.Log((double)(cpm60Seconds / cpm30Seconds)) /
            Math.Log(2d), 0d, 1d);
    }

    /// <summary>Unrounded research valuation; not integer-minor-unit settlement.</summary>
    public decimal ReferenceCpm(int durationSeconds)
    {
        if (durationSeconds <= 0 || durationSeconds > 86400)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        // Preserve the calibrated anchors exactly.
        if (durationSeconds == 30) return Cpm30Seconds;
        if (durationSeconds == 60) return Cpm60Seconds;
        var factor = Math.Pow(durationSeconds / 60d, Elasticity);
        return checked(Cpm60Seconds * (decimal)factor);
    }
}
