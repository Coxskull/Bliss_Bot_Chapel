using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

// Historical private proposals, not current approvals, bookings or agreements.
[ApiController]
[Authorize]
[Route("api/internal/commercial-proposal/drafts")]
public sealed class StaffCommercialDraftReadbackController(BlissDbContext db,BlissAuthenticationOptions auth):ControllerBase
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public sealed record SavedDraft(Guid ProposalId,Guid WorkspaceId,DateTime RecordedAt,JsonElement Proposal,string ProposalSha256);
    public static SavedDraft? ReadDraft(WeddingPlannerAuditEvent row,Guid advertiserId,Guid workspaceId)
    {
        if(row.Detail is not {Length:>0 and <=8192} detail||row.WorkspaceId!=workspaceId||row.AdvertiserId!=advertiserId)return null;
        try
        {
            string? canonical=null;bool matched=false;
            switch(row.Action)
            {
                case CommercialProposalDraft.Action:
                    var commercial=JsonSerializer.Deserialize<CommercialProposalDraft.Draft>(detail,Json);
                    canonical=CommercialProposalDraft.Canonical(commercial);
                    matched=canonical!=null&&commercial?.Basis.WorkspaceId==workspaceId&&CommercialProposalDraft.Matches(row,advertiserId,workspaceId,canonical);break;
                case AffiliateProposalDraft.Action:
                    var affiliate=JsonSerializer.Deserialize<AffiliateProposalDraft.Draft>(detail,Json);
                    canonical=AffiliateProposalDraft.Canonical(affiliate);
                    matched=canonical!=null&&affiliate?.Basis.WorkspaceId==workspaceId&&AffiliateProposalDraft.Matches(row,advertiserId,workspaceId,canonical);break;
                case LeadGenerationProposalDraft.Action:
                    var lead=JsonSerializer.Deserialize<LeadGenerationProposalDraft.Draft>(detail,Json);
                    canonical=LeadGenerationProposalDraft.Canonical(lead);
                    matched=canonical!=null&&lead?.Basis.WorkspaceId==workspaceId&&LeadGenerationProposalDraft.Matches(row,advertiserId,workspaceId,canonical);break;
                case FleetProposalDraft.Action:
                    var fleet=JsonSerializer.Deserialize<FleetProposalDraft.Draft>(detail,Json);
                    canonical=FleetProposalDraft.Canonical(fleet);
                    matched=canonical!=null&&fleet?.Basis.WorkspaceId==workspaceId&&FleetProposalDraft.Matches(row,advertiserId,workspaceId,canonical);break;
            }
            if(!matched||canonical!=detail)return null;
            using var doc=JsonDocument.Parse(detail);
            return new(row.Id,workspaceId,row.OccurredAt,doc.RootElement.Clone(),ControlledAiService.Hash(detail));
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or ArgumentException or OverflowException){return null;}
    }
    [HttpGet]
    public async Task<IActionResult> Read([FromQuery] Guid workspaceId,[FromQuery] int limit=20,CancellationToken ct=default)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(workspaceId==Guid.Empty||limit is <1 or >50)return BadRequest();
        var workspace=await db.WeddingPlannerWorkspaces.AsNoTracking().Where(x=>x.Id==workspaceId)
            .Select(x=>new{x.Id,x.AdvertiserId}).SingleOrDefaultAsync(ct);
        if(workspace is null)return NotFound();
        var rows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.WorkspaceId==workspaceId&&x.AdvertiserId==workspace.AdvertiserId
            &&(x.Action==CommercialProposalDraft.Action||x.Action==AffiliateProposalDraft.Action||x.Action==LeadGenerationProposalDraft.Action||x.Action==FleetProposalDraft.Action))
            .OrderByDescending(x=>x.OccurredAt).ThenByDescending(x=>x.Id).Take(limit+1).ToListAsync(ct);
        var items=rows.Take(limit).Select(x=>ReadDraft(x,workspace.AdvertiserId,workspaceId)).Where(x=>x!=null).ToArray();
        return Ok(new{workspaceId,items,recordsReturned=items.Length,rejectedRecords=Math.Min(rows.Count,limit)-items.Length,hasMore=rows.Count>limit,
            scope="HISTORICAL_PRIVATE_DRAFTS",status="DRAFT_HELD",delivery="NOT_SENT",currentEligibilityVerified=false,
            agreementEstablished=false,paymentAuthorized=false,revenueRecognized=false});
    }
}
