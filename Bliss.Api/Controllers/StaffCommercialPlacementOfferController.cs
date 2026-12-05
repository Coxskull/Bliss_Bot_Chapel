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
            if (!await CommercialPlacementOffer.BasisCurrent(db, advertiserId, draft, ct))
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
        catch (DbUpdateException) { return Conflict(); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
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
