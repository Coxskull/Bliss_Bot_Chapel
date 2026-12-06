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

    // Pure evaluation over the slot's hold rows and release rows read in one transaction.
    public static Reading Evaluate(Guid slotId, IReadOnlyCollection<WeddingPlannerAuditEvent> holdRows,
        IReadOnlyCollection<WeddingPlannerAuditEvent> releaseRows, DateTime now)
    {
        var invalid = new Reading(State.Invalid, holdRows.Count, Unknown(slotId, now), []);
        if (holdRows.Count > CommercialPlacementOffer.MaxHoldGenerations || releaseRows.Count > holdRows.Count) return invalid;
        var holds = holdRows.Select(CommercialPlacementOffer.ParseHold).ToArray();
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
    public static CommercialPlacementOffer.Hold Unknown(Guid slotId, DateTime now) =>
        new(CommercialPlacementOffer.HoldSchema, Guid.Empty, slotId, -1, now, DateTime.MaxValue);
}
