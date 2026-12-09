using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-015 T04: the hold-ledger half of planning a campaign placement on a slot. A slot may be planned when its canonical
// ledger is Free, or while it is actively held for an offer of the SAME advertiser (that advertiser's accepted offer is
// what the hold protects). Held for another advertiser, exhausted, or an unreadable ledger (fail closed): refused.
public sealed class PlacementInventoryGuard(BlissDbContext db) : IPlacementInventoryGuard
{
    public async Task<string?> RefusalAsync(Guid slotId, Guid advertiserId, DateTime now, CancellationToken cancellationToken)
    {
        var reading = await CommercialPlacementOffer.Ledger(db, slotId, now, cancellationToken);
        switch (reading.State)
        {
            case InventoryHoldLedger.State.Free:
                return null;
            case InventoryHoldLedger.State.Held when reading.Active is { } active:
                var holder = await db.WeddingPlannerAuditEvents.AsNoTracking()
                    .Where(x => x.Id == CommercialPlacementOffer.HoldId(slotId, active.Generation) && x.Action == CommercialPlacementOffer.HoldAction)
                    .Select(x => (Guid?)x.AdvertiserId).SingleOrDefaultAsync(cancellationToken);
                return holder == advertiserId ? null : "This inventory slot is held for another advertiser's accepted offer.";
            case InventoryHoldLedger.State.Exhausted:
                return "This inventory slot's hold ledger is exhausted; it requires review.";
            default:
                return "This inventory slot's hold ledger could not be verified; it requires review.";
        }
    }
}
