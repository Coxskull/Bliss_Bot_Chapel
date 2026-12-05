using System.Data;
using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

// The registered advertiser reads its own matched-placement offers and accepts exact current terms. Acceptance is
// the order record only: no payment link, payment, inventory reservation, creator contact or delivery.
[ApiController]
[Authorize]
[Route("api/advertisers/my-placement-offers")]
public sealed class AdvertiserPlacementOffersController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public sealed record AcceptRequest(Guid OfferId, string OfferSha256, bool AcceptedExactTerms);
    public sealed record Item(Guid OfferId, string OfferSha256, DateTime OfferedAt, CommercialPlacementOffer.Terms Terms, string State, DateTime? AcceptedAt,
        DateTime? HoldExpiresAtUtc);

    // Offers for one advertiser workspace, newest first (bounded). An offer whose proposal draft is missing or no
    // longer canonical is skipped; state is recomputed from the current basis on every read.
    public static async Task<Item[]> Offers(BlissDbContext db, Guid advertiserId, Guid workspaceId, CancellationToken ct)
    {
        var rows = await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.AdvertiserId == advertiserId && x.WorkspaceId == workspaceId
                && x.Action == CommercialPlacementOffer.OfferAction && x.Outcome == "OFFERED" && x.ActorType == "OPERATOR")
            .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.Id).Take(20).ToListAsync(ct);
        var items = new List<Item>();
        foreach (var row in rows)
        {
            var terms = CommercialPlacementOffer.Parse(row.Detail);
            if (terms is null || row.Id != CommercialPlacementOffer.OfferId(terms.ProposalId) || !CommercialPlacementOffer.IsOffer(row, row.Detail!)) continue;
            var draft = await Draft(db, advertiserId, workspaceId, terms, ct);
            if (draft is null) continue;
            var sha = ControlledAiService.Hash(row.Detail!);
            var acceptance = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == CommercialPlacementOffer.AcceptanceId(row.Id), ct);
            var accepted = acceptance is not null && acceptance.Action == CommercialPlacementOffer.AcceptAction && acceptance.Outcome == "ACCEPTED"
                && acceptance.ActorType == "ADVERTISER" && acceptance.Detail == sha && acceptance.AdvertiserId == advertiserId && acceptance.WorkspaceId == workspaceId;
            var now = DateTime.UtcNow;
            var current = !accepted && await CommercialPlacementOffer.BasisCurrent(db, advertiserId, draft, ct, row.Id, now);
            var hold = accepted ? (await CommercialPlacementOffer.SlotHold(db, draft.Basis.InventorySlotId, now, ct)).Active : null;
            var held = hold is not null && hold.OfferId == row.Id;
            items.Add(new(row.Id, sha, row.OccurredAt, terms, CommercialPlacementOffer.State(accepted, current, held), accepted ? acceptance!.OccurredAt : null,
                held ? hold!.ExpiresAtUtc : null));
        }
        return items.ToArray();
    }

    internal static async Task<CommercialProposalDraft.Draft?> Draft(BlissDbContext db, Guid advertiserId, Guid workspaceId, CommercialPlacementOffer.Terms terms, CancellationToken ct)
    {
        var row = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == terms.ProposalId && x.Action == CommercialProposalDraft.Action, ct);
        if (row is null || StaffCommercialDraftReadbackController.ReadDraft(row, advertiserId, workspaceId) is null
            || ControlledAiService.Hash(row.Detail!) != terms.ProposalSha256) return null;
        var draft = JsonSerializer.Deserialize<CommercialProposalDraft.Draft>(row.Detail!, Json);
        return draft is not null && CommercialPlacementOffer.Canonical(CommercialPlacementOffer.For(row.Id, row.Detail!, draft))
            == CommercialPlacementOffer.Canonical(terms) ? draft : null;
    }

    private async Task<(Guid Advertiser, Guid Workspace)?> Customer(string subject, CancellationToken ct)
    {
        var advertiserId = await AdvertiserCampaignDraftsController.ActiveBusinessFor(db, auth, User).SingleOrDefaultAsync(ct);
        if (advertiserId == Guid.Empty || !await StarterServiceOffer.ActiveMember(db, advertiserId, subject, ct)) return null;
        var workspaces = await db.WeddingPlannerWorkspaces.AsNoTracking().Where(x => x.AdvertiserId == advertiserId && x.IsPrimary && x.Status == "ACTIVE")
            .Select(x => x.Id).Take(2).ToArrayAsync(ct);
        return workspaces.Length == 1 ? (advertiserId, workspaces[0]) : null;
    }

    [HttpGet]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var subject = User.FindFirst("sub")?.Value;
        if (!CommercialPlacementOffer.Enabled(config) || string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        var customer = await Customer(subject, ct);
        if (customer is null) return StatusCode(403);
        var items = await Offers(db, customer.Value.Advertiser, customer.Value.Workspace, ct);
        return Ok(new { items, paymentCollected = false, inventoryReserved = false, delivery = "NOT_STARTED" });
    }

    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Accept([FromBody] AcceptRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var subject = User.FindFirst("sub")?.Value;
        if (!CommercialPlacementOffer.Enabled(config) || string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        if (request.OfferId == Guid.Empty || !request.AcceptedExactTerms || !CreatorCompensationProposal.ValidDocumentHash(request.OfferSha256)) return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var customer = await Customer(subject, ct);
            if (customer is null) return StatusCode(403);
            var (advertiserId, workspaceId) = customer.Value;
            var offer = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.OfferId
                && x.AdvertiserId == advertiserId && x.WorkspaceId == workspaceId && x.Action == CommercialPlacementOffer.OfferAction, ct);
            var terms = CommercialPlacementOffer.Parse(offer?.Detail);
            if (offer is null || terms is null || offer.Id != CommercialPlacementOffer.OfferId(terms.ProposalId) || !CommercialPlacementOffer.IsOffer(offer, offer.Detail!)) return NotFound();
            // Separation of duties: the operator who issued the offer cannot accept it.
            if (offer.ActorLabel == subject) return StatusCode(403);
            var sha = ControlledAiService.Hash(offer.Detail!);
            if (sha != request.OfferSha256) return Conflict(new { error = "Offer terms changed; review them again." });
            var id = CommercialPlacementOffer.AcceptanceId(offer.Id);
            var prior = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            CommercialPlacementOffer.Hold? hold = null;
            if (prior is not null)
            {
                if (prior.Action != CommercialPlacementOffer.AcceptAction || prior.ActorType != "ADVERTISER" || prior.ActorLabel != subject
                    || prior.Detail != sha || prior.AdvertiserId != advertiserId || prior.WorkspaceId != workspaceId || prior.Outcome != "ACCEPTED") return Conflict();
                // Replay reports the current hold truthfully (held for this offer, or explicitly unreserved).
                var replayDraft = await Draft(db, advertiserId, workspaceId, terms, ct);
                var active = replayDraft is null ? null : (await CommercialPlacementOffer.SlotHold(db, replayDraft.Basis.InventorySlotId, DateTime.UtcNow, ct)).Active;
                hold = active?.OfferId == offer.Id ? active : null;
            }
            else
            {
                var draft = await Draft(db, advertiserId, workspaceId, terms, ct);
                var now = DateTime.UtcNow;
                if (draft is null || !await CommercialPlacementOffer.BasisCurrent(db, advertiserId, draft, ct, offer.Id, now))
                    return Conflict(new { error = "This placement is no longer available; nothing was accepted." });
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = id, AdvertiserId = advertiserId, WorkspaceId = workspaceId,
                    Action = CommercialPlacementOffer.AcceptAction, ActorType = "ADVERTISER", ActorLabel = subject, Outcome = "ACCEPTED", Detail = sha, OccurredAt = now });
                // Same transaction: the slot hold is placed with the acceptance, or the acceptance stays explicitly unreserved.
                hold = await CommercialPlacementOffer.PlaceHold(db, offer, draft.Basis.InventorySlotId, subject, now, ct);
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new { offerId = offer.Id, acceptanceId = id, replay = prior is not null,
                state = CommercialPlacementOffer.State(true, false, hold is not null), holdExpiresAtUtc = hold?.ExpiresAtUtc,
                paymentCollected = false, inventoryReserved = false, delivery = "NOT_STARTED" });
        }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }
}
