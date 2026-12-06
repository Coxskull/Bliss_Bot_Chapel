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

// Staff issue one advertiser-facing offer from an exact held sponsored/hybrid proposal draft whose basis is still
// current, and read offer/order state. No payment link, payment, inventory reservation, outreach or delivery.
[ApiController]
[Authorize]
[Route("api/internal/commercial-proposal")]
public sealed class StaffCommercialPlacementOfferController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public sealed record OfferRequest(Guid ProposalId, string ProposalSha256, bool ExactTermsReviewed);

    [HttpPost("offer")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Issue([FromBody] OfferRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!CommercialPlacementOffer.Enabled(config) || !auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value; if (string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        if (request.ProposalId == Guid.Empty || !request.ExactTermsReviewed || !CreatorCompensationProposal.ValidDocumentHash(request.ProposalSha256)) return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var row = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.ProposalId
                && x.Action == CommercialProposalDraft.Action, ct);
            if (row?.WorkspaceId is not Guid workspaceId) return NotFound();
            var advertiserId = row.AdvertiserId;
            if (StaffCommercialDraftReadbackController.ReadDraft(row, advertiserId, workspaceId) is null) return NotFound();
            if (ControlledAiService.Hash(row.Detail!) != request.ProposalSha256) return Conflict(new { error = "Proposal changed; review the exact draft again." });
            var draft = JsonSerializer.Deserialize<CommercialProposalDraft.Draft>(row.Detail!, Json)!;
            if (!await CommercialPlacementOffer.BasisCurrent(db, advertiserId, draft, ct, CommercialPlacementOffer.OfferId(row.Id)))
                return Conflict(new { error = "Match, review, approved quote or inventory is no longer current; no offer issued." });
            var detail = CommercialPlacementOffer.Canonical(CommercialPlacementOffer.For(row.Id, row.Detail!, draft));
            if (detail is null) return Conflict();
            var id = CommercialPlacementOffer.OfferId(row.Id);
            var prior = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (prior is not null && (!CommercialPlacementOffer.IsOffer(prior, detail) || prior.AdvertiserId != advertiserId || prior.WorkspaceId != workspaceId)) return Conflict();
            if (prior is null)
            {
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = id, AdvertiserId = advertiserId, WorkspaceId = workspaceId,
                    Action = CommercialPlacementOffer.OfferAction, ActorType = "OPERATOR", ActorLabel = subject, Outcome = "OFFERED", Detail = detail, OccurredAt = DateTime.UtcNow });
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new { offerId = id, offerSha256 = ControlledAiService.Hash(detail), replay = prior is not null, state = "OFFERED",
                payment = "NOT_COLLECTED_BY_THIS_OFFER", inventory = "NOT_RESERVED", delivery = "NOT_STARTED", customerNotified = false });
        }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    public sealed record HoldRequest(Guid OfferId);

    // Re-hold an accepted offer whose earlier hold expired (or was never placed). Ledger record only: the slot's
    // IsAvailable flag is not changed, and a slot actively held for any offer is refused.
    [HttpPost("offer/hold")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(512)]
    public async Task<IActionResult> Hold([FromBody] HoldRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!CommercialPlacementOffer.Enabled(config) || !auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value; if (string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        if (request.OfferId == Guid.Empty) return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var offer = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.OfferId && x.Action == CommercialPlacementOffer.OfferAction, ct);
            var terms = CommercialPlacementOffer.Parse(offer?.Detail);
            if (offer?.WorkspaceId is not Guid workspaceId || terms is null || offer.Id != CommercialPlacementOffer.OfferId(terms.ProposalId)
                || !CommercialPlacementOffer.IsOffer(offer, offer.Detail!)) return NotFound();
            var sha = ControlledAiService.Hash(offer.Detail!);
            var acceptance = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == CommercialPlacementOffer.AcceptanceId(offer.Id), ct);
            if (acceptance is null || acceptance.Action != CommercialPlacementOffer.AcceptAction || acceptance.Outcome != "ACCEPTED" || acceptance.ActorType != "ADVERTISER"
                || acceptance.Detail != sha || acceptance.AdvertiserId != offer.AdvertiserId || acceptance.WorkspaceId != workspaceId)
                return Conflict(new { error = "Only an accepted offer can be held." });
            var draft = await AdvertiserPlacementOffersController.Draft(db, offer.AdvertiserId, workspaceId, terms, ct);
            var now = DateTime.UtcNow;
            if (draft is null || !await CommercialPlacementOffer.BasisCurrent(db, offer.AdvertiserId, draft, ct, offer.Id, now))
                return Conflict(new { error = "Basis no longer current or slot held for another offer; no hold placed." });
            var (_, active) = await CommercialPlacementOffer.SlotHold(db, draft.Basis.InventorySlotId, now, ct);
            if (active is not null && active.OfferId == offer.Id)
            {
                await tx.CommitAsync(ct);
                return Ok(new { offerId = offer.Id, state = "ACCEPTED_HELD", holdExpiresAtUtc = active.ExpiresAtUtc, replay = true, inventoryMutated = false });
            }
            var hold = await CommercialPlacementOffer.PlaceHold(db, offer, draft.Basis.InventorySlotId, subject, now, ct);
            if (hold is null) return Conflict(new { error = "Slot hold limit reached or slot already held; no hold placed." });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new { offerId = offer.Id, state = "ACCEPTED_HELD", holdExpiresAtUtc = hold.ExpiresAtUtc, replay = false, inventoryMutated = false });
        }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent hold on this slot; retry to read the winner." }); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    // The release names the exact hold the operator saw (generation and hold id from the slot ledger) and the reason.
    public sealed record ReleaseRequest(Guid OfferId, int Generation, Guid HoldId, string? Reason, bool Confirmed);

    // AGM-019 Task 6: end this offer's active hold before expiry, with a recorded reason. Append-only release record bound
    // to the exact hold generation (one per generation); the slot's IsAvailable flag is not changed. Same flag and staff
    // gate as holds. Replay only for the same generation, hold and reason; a stale request (another generation, even of the
    // same offer) is refused. A slot with an unreadable ledger is never released (it stays held until a human repairs it).
    [HttpPost("offer/hold/release")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(512)]
    public async Task<IActionResult> Release([FromBody] ReleaseRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!CommercialPlacementOffer.Enabled(config) || !auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value; if (string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        if (request.OfferId == Guid.Empty || !request.Confirmed || request.Reason is null || !InventoryHoldLedger.ReleaseReasons.Contains(request.Reason)
            || request.Generation is < 0 or >= CommercialPlacementOffer.MaxHoldGenerations || request.HoldId == Guid.Empty) return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var offer = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.OfferId && x.Action == CommercialPlacementOffer.OfferAction, ct);
            var terms = CommercialPlacementOffer.Parse(offer?.Detail);
            if (offer?.WorkspaceId is not Guid workspaceId || terms is null || offer.Id != CommercialPlacementOffer.OfferId(terms.ProposalId)
                || !CommercialPlacementOffer.IsOffer(offer, offer.Detail!)) return NotFound();
            var draft = await AdvertiserPlacementOffersController.Draft(db, offer.AdvertiserId, workspaceId, terms, ct);
            if (draft is null) return NotFound();
            var now = DateTime.UtcNow;
            var slot = draft.Basis.InventorySlotId;
            if (request.HoldId != CommercialPlacementOffer.HoldId(slot, request.Generation)) return Conflict(new { error = "The hold id does not name this offer's slot and generation." });
            var reading = await CommercialPlacementOffer.Ledger(db, slot, now, ct);
            if (reading.State == InventoryHoldLedger.State.Invalid) return Conflict(new { error = "Slot hold ledger is unreadable; nothing released." });
            var entry = reading.Entries.SingleOrDefault(e => e.Hold.Generation == request.Generation);
            if (entry is null || entry.Hold.OfferId != offer.Id) return Conflict(new { error = "This offer has no hold of that generation on its slot; nothing released." });
            // Replay: exactly this hold was already released for exactly this reason.
            if (entry.Release is { } done)
            {
                if (done.Reason != request.Reason) return Conflict(new { error = "That hold was already released for a different reason." });
                await tx.CommitAsync(ct);
                return Ok(new { offerId = offer.Id, slotReleased = true, generation = done.Generation, holdId = done.HoldId, reason = done.Reason,
                    releasedAtUtc = done.ReleasedAtUtc, replay = true, inventoryMutated = false });
            }
            if (entry.Status != "HELD") return Conflict(new { error = "That hold already expired; nothing released." });
            var release = await CommercialPlacementOffer.ReleaseHold(db, offer, slot, request.Reason, subject, now, ct, request.Generation);
            if (release is null) return Conflict(new { error = "Stale request: that hold is no longer the active hold of this offer; nothing released." });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            // The freed slot is supply again: wake the automatic reconsideration (no-op when it is off or absent).
            HttpContext?.RequestServices?.GetService<LatentReconsiderationSignal>()?.Notify("HOLD_RELEASED");
            return Ok(new { offerId = offer.Id, slotReleased = true, generation = release.Generation, holdId = release.HoldId, reason = release.Reason,
                releasedAtUtc = release.ReleasedAtUtc, replay = false, state = "ACCEPTED_UNRESERVED", inventoryMutated = false });
        }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent change on this slot; read the ledger again." }); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    // AGM-019 Task 6: expiry and release audit of one slot's hold ledger (read-only). Every generation with its status
    // (HELD, EXPIRED, RELEASED with reason) and the effective state; INVALID when the ledger cannot be read exactly.
    [HttpGet("slot-ledger")]
    public async Task<IActionResult> SlotLedger([FromQuery] Guid slotId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!CommercialPlacementOffer.Enabled(config) || !auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        if (slotId == Guid.Empty) return BadRequest();
        var slot = await db.AdInventorySlots.AsNoTracking().Where(x => x.Id == slotId).Select(x => new { x.IsAvailable }).SingleOrDefaultAsync(ct);
        if (slot is null) return NotFound();
        var now = DateTime.UtcNow;
        var reading = await CommercialPlacementOffer.Ledger(db, slotId, now, ct);
        return Ok(new
        {
            schema = "alpha.inventory-hold-ledger/v1", slotId, observedAtUtc = now, slotIsAvailable = slot.IsAvailable,
            state = reading.State.ToString().ToUpperInvariant(), generations = reading.Generations, maxGenerations = CommercialPlacementOffer.MaxHoldGenerations,
            activeOfferId = reading.State == InventoryHoldLedger.State.Held ? reading.Active?.OfferId : null,
            activeUntilUtc = reading.State == InventoryHoldLedger.State.Held ? reading.Active?.ExpiresAtUtc : null,
            entries = reading.Entries.Select(e => new { generation = e.Hold.Generation, holdId = CommercialPlacementOffer.HoldId(slotId, e.Hold.Generation), offerId = e.Hold.OfferId, heldAtUtc = e.Hold.HeldAtUtc,
                expiresAtUtc = e.Hold.ExpiresAtUtc, status = e.Status, releasedAtUtc = e.Release?.ReleasedAtUtc, releaseReason = e.Release?.Reason }),
            holdDuration = "PT72H", inventoryMutatedByHolds = false, payment = "NOT_COLLECTED", delivery = "NOT_STARTED"
        });
    }

    [HttpGet("offers")]
    public async Task<IActionResult> Read([FromQuery] Guid workspaceId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!CommercialPlacementOffer.Enabled(config) || !auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        if (workspaceId == Guid.Empty) return BadRequest();
        var workspace = await db.WeddingPlannerWorkspaces.AsNoTracking().Where(x => x.Id == workspaceId).Select(x => new { x.AdvertiserId }).SingleOrDefaultAsync(ct);
        if (workspace is null) return NotFound();
        var items = await AdvertiserPlacementOffersController.Offers(db, workspace.AdvertiserId, workspaceId, ct);
        return Ok(new { workspaceId, items, recordsReturned = items.Length, paymentAuthorized = false, inventoryReserved = false, delivery = "NOT_STARTED" });
    }
}
