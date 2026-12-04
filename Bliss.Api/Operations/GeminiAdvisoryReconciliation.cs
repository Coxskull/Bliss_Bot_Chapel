using System.Globalization;
using System.Text.Json;

namespace Bliss.Api.Operations;

// Operator-reviewed Google billing for one internal advisory receipt. Same
// accounting rule as PaidStarterCostReconciliation: the reservation is retained
// and an amount above it is recorded as OVER_RESERVATION, never refused.
// A failed call has no provider response ID, so the charge is attributed only
// through a billing window that contains this receipt and no other.
public static class GeminiAdvisoryReconciliation
{
    public const string Reconciled = "EXTERNAL_RECONCILED";
    public const string Over = "OVER_RESERVATION";
    // Cloud Billing reports bucket by US Pacific day (DST aware); the export buckets by UTC hour.
    public const string PacificDay = "PACIFIC_DAY";
    public const string UtcHour = "UTC_HOUR";
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    // ActualUsd is the gross usage cost before credits, exactly as billed.
    public sealed record Input(Guid ReceiptId, string ExpectedStatus, decimal? ExpectedActualUsd, decimal? ActualUsd,
        string Currency, string EvidenceSha256, string BillingProjectId, string Granularity,
        DateTimeOffset? WindowStart, DateTimeOffset? WindowEnd, DateTimeOffset? EvidenceCapturedAt,
        bool ProjectAndSkuCoverageReviewed, bool UnroundedGrossCostReviewed,
        bool CompletenessAndAdjustmentsReviewed, bool OtherUsageExcludedReviewed);

    private static bool Amount(decimal value) => value >= 0 && value <= 1000000m && decimal.Round(value, 6) == value;

    private static bool Aligned(string granularity, DateTimeOffset start, DateTimeOffset end)
    {
        if (granularity == UtcHour)
            return start.UtcTicks % TimeSpan.TicksPerHour == 0 && end.UtcTicks % TimeSpan.TicksPerHour == 0;
        if (granularity != PacificDay) return false;
        var from = TimeZoneInfo.ConvertTime(start, Pacific);
        var to = TimeZoneInfo.ConvertTime(end, Pacific);
        return from.TimeOfDay == TimeSpan.Zero && to.TimeOfDay == TimeSpan.Zero;
    }

    // Canonical permit text; null when the request is not exact reviewed evidence.
    public static string? Detail(Input? input)
    {
        if (input is null || input.ReceiptId == Guid.Empty || input.ExpectedStatus is not ("UNKNOWN" or "ANSWERED")
            || input.Currency != "USD" || input.ActualUsd is not decimal actual || !Amount(actual)
            || (input.ExpectedActualUsd is decimal previous && (!Amount(previous) || previous == actual))
            || !CreatorCompensationProposal.ValidDocumentHash(input.EvidenceSha256)
            || input.BillingProjectId is not { Length: >= 6 and <= 30 }
            || input.BillingProjectId.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            || input.WindowStart is not DateTimeOffset start || input.WindowEnd is not DateTimeOffset end
            || input.EvidenceCapturedAt is not DateTimeOffset captured
            || end <= start || end - start > TimeSpan.FromDays(31) || captured < end
            || !Aligned(input.Granularity, start, end)
            || !input.ProjectAndSkuCoverageReviewed || !input.UnroundedGrossCostReviewed
            || !input.CompletenessAndAdjustmentsReviewed || !input.OtherUsageExcludedReviewed)
            return null;
        static string Instant(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
        static string Usd(decimal value) => value.ToString("0.000000", CultureInfo.InvariantCulture);
        return JsonSerializer.Serialize(new
        {
            receiptId = input.ReceiptId, expectedStatus = input.ExpectedStatus,
            expectedActualUsd = input.ExpectedActualUsd is decimal expected ? Usd(expected) : null,
            actualUsd = Usd(actual), currency = "USD", evidenceSha256 = input.EvidenceSha256,
            billingProjectId = input.BillingProjectId, granularity = input.Granularity,
            windowStart = Instant(start), windowEnd = Instant(end), evidenceCapturedAt = Instant(captured),
            reviewed = "PROJECT_SKU_COVERAGE,UNROUNDED_GROSS_COST,COMPLETENESS_ADJUSTMENTS,OTHER_USAGE_EXCLUDED"
        });
    }

    public static string? PermitSha256(Input? input) => Detail(input) is { } detail ? ControlledAiService.Hash(detail) : null;
    public static string Status(decimal amount, decimal reserve) => amount > reserve ? Over : Reconciled;
}
