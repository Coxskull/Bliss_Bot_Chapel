using Bliss.Api.Controllers;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-015 T04: the hold-ledger half of planning a campaign placement on a slot. A slot may be planned when its canonical
// ledger is Free. While it is actively held, only the exact accepted offer the hold protects may use it: the holding offer
// must belong to the same advertiser AND its proposal basis must be this exact approved match on this exact slot. Being the
// same advertiser alone is never authority to consume another offer's inventory. Exhausted or unreadable: refused.
public sealed class PlacementInventoryGuard(BlissDbContext db) : IPlacementInventoryGuard
{
    public const string HeldForAnother = "This inventory slot is held for another accepted offer.";

    // Pure: does the holding offer's proposal basis authorize planning this exact match on this exact slot?
    public static bool HoldAuthorizes(CommercialProposalDraft.Basis? basis, Guid matchId, Guid slotId) =>
        basis is not null && basis.MatchId == matchId && basis.InventorySlotId == slotId;

    public async Task<string?> RefusalAsync(Guid slotId, Guid advertiserId, Guid matchId, DateTime now, CancellationToken cancellationToken)
    {
        var reading = await CommercialPlacementOffer.Ledger(db, slotId, now, cancellationToken);
        switch (reading.State)
        {
            case InventoryHoldLedger.State.Free:
                return null;
            case InventoryHoldLedger.State.Held when reading.Active is { } active:
                var offer = await db.WeddingPlannerAuditEvents.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == active.OfferId && x.Action == CommercialPlacementOffer.OfferAction, cancellationToken);
                var terms = CommercialPlacementOffer.Parse(offer?.Detail);
                if (offer?.WorkspaceId is not Guid workspaceId || terms is null || offer.AdvertiserId != advertiserId
                    || !CommercialPlacementOffer.IsOffer(offer, offer.Detail!)) return HeldForAnother;
                // Acceptance provenance: the advertiser's own exact acceptance of exactly these offer terms.
                var sha = ControlledAiService.Hash(offer.Detail!);
                if (!await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x => x.Id == CommercialPlacementOffer.AcceptanceId(offer.Id)
                        && x.Action == CommercialPlacementOffer.AcceptAction && x.Outcome == "ACCEPTED" && x.ActorType == "ADVERTISER"
                        && x.Detail == sha && x.AdvertiserId == advertiserId && x.WorkspaceId == workspaceId, cancellationToken)) return HeldForAnother;
                var draft = await AdvertiserPlacementOffersController.Draft(db, advertiserId, workspaceId, terms, cancellationToken);
                return HoldAuthorizes(draft?.Basis, matchId, slotId) ? null : HeldForAnother;
            case InventoryHoldLedger.State.Exhausted:
                return "This inventory slot's hold ledger is exhausted; it requires review.";
            default:
                return "This inventory slot's hold ledger could not be verified; it requires review.";
        }
    }
}
