using System.Text.Json;
using Bliss.Domain.Entities;

namespace Bliss.Api.Operations;

// AGM-019 Task 6: the one canonical reading of a slot's commercial hold ledger (#795 holds plus explicit releases).
// Append-only WeddingPlannerAuditEvents; AdInventorySlot.IsAvailable is never changed by a hold or a release.
// Fail closed: an unreadable record, a generation gap or duplicate, more records than the cap, or a release that does
// not match exactly one recorded hold makes the slot's state INVALID (treated as held by every writer and reader).
public static class InventoryHoldLedger
{
    public const string ReleaseAction = "COMMERCIAL_PLACEMENT_HOLD_RELEASED";
    public const string ReleaseSchema = "alpha.commercial-placement-hold-release/v1";
    public static readonly IReadOnlySet<string> ReleaseReasons = new HashSet<string>(StringComparer.Ordinal)
        { "ADVERTISER_WITHDREW", "CREATOR_UNAVAILABLE", "OPERATOR_CORRECTION" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public enum State { Free, Held, Exhausted, Invalid }
    public sealed record Release(string Schema, Guid HoldId, Guid OfferId, Guid SlotId, int Generation, DateTime ReleasedAtUtc, string Reason);
    public sealed record Entry(CommercialPlacementOffer.Hold Hold, string Status, Release? Release);
    public sealed record Reading(State State, int Generations, CommercialPlacementOffer.Hold? Active, IReadOnlyList<Entry> Entries);

    // One release per hold generation: two concurrent releases of the same hold collide on the primary key.
    public static Guid ReleaseId(Guid slotId, int generation) =>
        StarterArtworkDelivery.StableId(ReleaseAction, slotId.ToString("N") + ":" + generation);
    public static string ReleaseDetail(Release r) => JsonSerializer.Serialize(r, Json);
    public static Release? ParseRelease(WeddingPlannerAuditEvent row)
    {
        if (row.Action != ReleaseAction || row.Outcome != "RELEASED" || row.ActorType != "OPERATOR" || string.IsNullOrWhiteSpace(row.ActorLabel)
            || row.Detail is not { Length: > 0 and <= 1000 }) return null;
        try
        {
            var r = JsonSerializer.Deserialize<Release>(row.Detail, Json);
            return r is not null && r.Schema == ReleaseSchema && r.SlotId != Guid.Empty && r.OfferId != Guid.Empty
                && r.Generation is >= 0 and < CommercialPlacementOffer.MaxHoldGenerations && ReleaseReasons.Contains(r.Reason)
                && r.HoldId == CommercialPlacementOffer.HoldId(r.SlotId, r.Generation) && row.Id == ReleaseId(r.SlotId, r.Generation)
                && row.RequestId == r.SlotId.ToString("N") && ReleaseDetail(r) == row.Detail ? r : null;
        }
        catch (JsonException) { return null; }
    }

    // PostgreSQL timestamptz keeps microseconds; .NET DateTime keeps 100 ns ticks. The JSON detail keeps full ticks, so a
    // row's stored OccurredAt is compared with the detail time truncated to the microsecond.
    public static DateTime Microseconds(DateTime t) => new(t.Ticks - t.Ticks % 10, t.Kind);
    public static bool SameInstant(DateTime stored, DateTime detail) =>
        Microseconds(DateTime.SpecifyKind(stored, DateTimeKind.Utc)) == Microseconds(detail);

    // Hold rows are written only by CommercialPlacementOffer.PlaceHold: SYSTEM actor with the staff subject as label,
    // outcome HELD, the slot as request id, the offer's advertiser and workspace, and OccurredAt equal to HeldAtUtc.
    private static bool HoldRowConsistent(WeddingPlannerAuditEvent row, CommercialPlacementOffer.Hold h) =>
        row.ActorType == "SYSTEM" && !string.IsNullOrWhiteSpace(row.ActorLabel) && row.Outcome == "HELD" && row.AdvertiserId != Guid.Empty
        && row.WorkspaceId is Guid w && w != Guid.Empty && row.RequestId == h.SlotId.ToString("N") && SameInstant(row.OccurredAt, h.HeldAtUtc);

    // Pure evaluation over the slot's hold rows and release rows read in one transaction.
    public static Reading Evaluate(Guid slotId, IReadOnlyCollection<WeddingPlannerAuditEvent> holdRows,
        IReadOnlyCollection<WeddingPlannerAuditEvent> releaseRows, DateTime now)
    {
        var invalid = new Reading(State.Invalid, holdRows.Count, Unknown(slotId, now), []);
        if (holdRows.Count > CommercialPlacementOffer.MaxHoldGenerations || releaseRows.Count > holdRows.Count) return invalid;
        var holds = holdRows.Select(CommercialPlacementOffer.ParseHold).ToArray();
        var rowByGeneration = new Dictionary<int, WeddingPlannerAuditEvent>();
        foreach (var (row, h) in holdRows.Zip(holds))
            if (h is null || !HoldRowConsistent(row, h) || !rowByGeneration.TryAdd(h.Generation, row)) return invalid;
        if (holds.Any(h => h is null || h.SlotId != slotId)
            || !holds.Select(h => h!.Generation).OrderBy(g => g).SequenceEqual(Enumerable.Range(0, holds.Length)))
            return invalid;
        var ordered = holds.OrderBy(h => h!.Generation).Select(h => h!).ToArray();
        // Every hold is exactly the 72 h duration in UTC and was placed no later than now (a future hold is not a fact).
        if (ordered.Any(h => h.HeldAtUtc.Kind != DateTimeKind.Utc || h.ExpiresAtUtc.Kind != DateTimeKind.Utc
                || h.ExpiresAtUtc - h.HeldAtUtc != CommercialPlacementOffer.HoldDuration || h.HeldAtUtc > now))
            return invalid;
        var releases = new Dictionary<int, Release>();
        foreach (var row in releaseRows)
        {
            // A release must match exactly one recorded hold of this slot and fall inside that hold's active window.
            if (ParseRelease(row) is not { } r || r.SlotId != slotId || r.Generation >= ordered.Length || !releases.TryAdd(r.Generation, r)) return invalid;
            var h = ordered[r.Generation];
            if (r.OfferId != h.OfferId || r.ReleasedAtUtc < h.HeldAtUtc || r.ReleasedAtUtc >= h.ExpiresAtUtc) return invalid;
            // The release belongs to the same advertiser and workspace as the hold it ends, recorded at its own instant.
            var holdRow = rowByGeneration[r.Generation];
            if (row.AdvertiserId != holdRow.AdvertiserId || row.WorkspaceId != holdRow.WorkspaceId || !SameInstant(row.OccurredAt, r.ReleasedAtUtc)) return invalid;
        }
        // Chronology: each generation starts only after the previous one ended (released or expired). Overlap means tampering.
        for (var g = 1; g < ordered.Length; g++)
        {
            var previousEnd = releases.TryGetValue(g - 1, out var pr) ? pr.ReleasedAtUtc : ordered[g - 1].ExpiresAtUtc;
            if (ordered[g].HeldAtUtc < previousEnd) return invalid;
        }
        if (releases.Values.Any(r => r.ReleasedAtUtc.Kind != DateTimeKind.Utc || r.ReleasedAtUtc > now)) return invalid;
        var entries = ordered.Select(h => new Entry(h,
            releases.TryGetValue(h.Generation, out var r) ? "RELEASED" : h.ExpiresAtUtc > now ? "HELD" : "EXPIRED",
            releases.GetValueOrDefault(h.Generation))).ToArray();
        // Only the newest generation can be active; a newer generation is only ever placed after the previous one ended.
        var newest = entries.LastOrDefault();
        if (entries.Take(Math.Max(0, entries.Length - 1)).Any(e => e.Status == "HELD")) return invalid;
        if (newest?.Status == "HELD") return new(State.Held, ordered.Length, newest.Hold, entries);
        return new(ordered.Length >= CommercialPlacementOffer.MaxHoldGenerations ? State.Exhausted : State.Free, ordered.Length, null, entries);
    }

    // The fail-closed sentinel: an unreadable ledger reads as held by nobody's offer until a human fixes it.
    // AGM-019 Task 7: the single availability rule over a ledger reading. Free, or actively held by exactly `forOffer`.
    // Held by anyone else, Exhausted (no further hold can be placed) and Invalid (fail closed) are unavailable.
    public static bool Available(Reading reading, Guid? forOffer = null) => Available(reading.State, reading.State == State.Held ? reading.Active?.OfferId : null, forOffer);
    public static bool Available(State state, Guid? activeOffer = null, Guid? forOffer = null) =>
        state == State.Free || state == State.Held && activeOffer.HasValue && forOffer.HasValue && activeOffer == forOffer;

    public static CommercialPlacementOffer.Hold Unknown(Guid slotId, DateTime now) =>
        new(CommercialPlacementOffer.HoldSchema, Guid.Empty, slotId, -1, now, DateTime.MaxValue);
}
