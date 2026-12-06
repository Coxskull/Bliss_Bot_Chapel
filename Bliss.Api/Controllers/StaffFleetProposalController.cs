using System.Data;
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

[ApiController]
[Authorize]
[Route("api/internal/commercial-proposal/fleet")]
public sealed class StaffFleetProposalController(BlissDbContext db,BlissAuthenticationOptions auth):ControllerBase
{
    public sealed record Request(Guid MatchId,Guid QuoteId,Guid QuoteVersionId,Guid WorkspaceId,string Scope,string EvidenceSha256,string PlanEvidenceSha256,bool PlanReviewed);
    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Prepare([FromBody] Request request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        var subject=User.FindFirst("sub")?.Value;if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        if(request.MatchId==Guid.Empty||request.QuoteId==Guid.Empty||request.QuoteVersionId==Guid.Empty||request.WorkspaceId==Guid.Empty||!request.PlanReviewed
            ||!CreatorCompensationProposal.ValidDocumentHash(request.EvidenceSha256)
            ||!CreatorCompensationProposal.ValidDocumentHash(request.PlanEvidenceSha256)
            ||request.Scope is not {Length:>0 and <=500}||string.IsNullOrWhiteSpace(request.Scope)||request.Scope.Any(char.IsControl))return BadRequest();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var availabilityNow=DateTime.UtcNow; // Task 7: one instant for every availability check in this operation
            var quote=await db.Quotes.AsNoTracking().Include(x=>x.Versions).ThenInclude(x=>x.LineItems)
                .ThenInclude(x=>x.RateRecommendation).ThenInclude(x=>x.GeographicMarket)
                .SingleOrDefaultAsync(x=>x.Id==request.QuoteId,ct);
            if(quote is null||quote.Status!="APPROVED")return Conflict(new{error="Current approved package quote required."});
            var version=quote.Versions.SingleOrDefault(x=>x.VersionNumber==quote.CurrentVersionNumber);
            var approval=await db.QuoteApprovalDecisions.AsNoTracking().Where(x=>x.QuoteId==quote.Id)
                .OrderByDescending(x=>x.CreatedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
            if(version is null||version.Id!=request.QuoteVersionId||approval is null||approval.QuoteVersionId!=version.Id||approval.Decision!="APPROVED"
                ||version.LineItems.Count<2||version.LineItems.Count>10||version.TotalAmount<=0||version.CurrencyCode!=quote.CurrencyCode)
                return Conflict(new{error="Current approved multi-creator quote version required."});
            var placements=new List<FleetProposalDraft.Placement>();Guid advertiserId=Guid.Empty,opportunityId=Guid.Empty;
            string market="",language="";
            foreach(var line in version.LineItems.OrderBy(x=>x.Id)){
                var rate=line.RateRecommendation;
                if(rate is null||line.Quantity!=1||line.UnitAmount!=line.LineAmount||line.LineAmount<=0||line.CurrencyCode!=version.CurrencyCode
                    ||rate.CurrencyCode!=version.CurrencyCode||rate.AdInventorySlotId is not Guid slot||!rate.GeographicMarket.IsActive)
                    return Conflict(new{error="Each package line must identify one current priced placement."});
                var match=await db.BlissMatches.AsNoTracking().Include(x=>x.Creator).Include(x=>x.RuleVersion)
                    .Include(x=>x.AdvertiserOpportunity).ThenInclude(x=>x.AdvertiserProgram)
                    .SingleOrDefaultAsync(x=>x.Id==rate.BlissMatchId,ct);
                if(match is null||match.Status!="APPROVED"||!match.RuleVersion.IsActive||match.Creator.AuthorityStatus!="VERIFIED"
                    ||match.AdvertiserOpportunity.AuthorityStatus!="VERIFIED"||match.AdvertiserOpportunity.Status!="ACTIVE"
                    ||match.AdvertiserOpportunity.AdvertiserProgram.Status!="ACTIVE")return Conflict(new{error="All placements require verified current approved matches."});
                var opportunity=match.AdvertiserOpportunity;
                if(quote.AdvertiserOpportunityId!=opportunity.Id||rate.AdvertiserOpportunityId!=opportunity.Id||rate.CreatorId!=match.CreatorId
                    ||rate.GeographicMarket.CountryCode!=opportunity.MarketCountryCode)return Conflict(new{error="Package placements must match the quoted opportunity, creator and market."});
                if(advertiserId==Guid.Empty){
                    advertiserId=opportunity.AdvertiserProgram.AdvertiserId;opportunityId=opportunity.Id;
                    market=opportunity.MarketCountryCode??"";language=opportunity.Language??"";
                    var workspaces=await db.WeddingPlannerWorkspaces.AsNoTracking().Where(x=>x.AdvertiserId==advertiserId&&x.Status=="ACTIVE"&&x.IsPrimary)
                        .Select(x=>x.Id).Take(2).ToArrayAsync(ct);
                    if(workspaces.Length!=1||workspaces[0]!=request.WorkspaceId)return Conflict(new{error="Exactly one current primary advertiser workspace required."});
                }else if(advertiserId!=opportunity.AdvertiserProgram.AdvertiserId||opportunityId!=opportunity.Id
                    ||market!=opportunity.MarketCountryCode||language!=opportunity.Language)return Conflict();
                var evaluation=await db.MatchEvaluationRuns.AsNoTracking().Where(x=>x.BlissMatchId==match.Id)
                    .OrderByDescending(x=>x.StartedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
                var review=await db.MatchReviewDecisions.AsNoTracking().Where(x=>x.BlissMatchId==match.Id)
                    .OrderByDescending(x=>x.CompletedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
                if(evaluation is null||evaluation.Status!="COMPLETED"||evaluation.CompletedAt is null||evaluation.RuleVersionId!=match.RuleVersionId
                    ||evaluation.CreatorId!=match.CreatorId||review is null||review.Status!="COMPLETED"||review.CreatorId!=match.CreatorId
                    ||review.MatchEvaluationRunId!=evaluation.Id||review.Decision!="APPROVE"||review.ResultingMatchStatus!="APPROVED"
                    ||review.CompletedAt<evaluation.CompletedAt)return Conflict(new{error="Every placement requires a current matching review."});
                // Task 7: canonical effective availability for every placement.
                if(!await CommercialPlacementOffer.SlotEffectivelyAvailable(db,slot,match.CreatorId,rate.ContentItemId,availabilityNow,ct))
                    return Conflict(new{error="Quoted placement inventory unavailable, held, or its hold ledger is unreadable."});
                placements.Add(new(match.Id,evaluation.Id,review.Id,match.CreatorId,line.Id,slot,line.LineAmount));
            }
            if(!placements.Any(p=>p.MatchId==request.MatchId))return Conflict(new{error="Selected match is not part of this current package."});
            var draft=new FleetProposalDraft.Draft("FLEET_PARTNERSHIP",new(opportunityId,request.WorkspaceId,quote.Id,version.Id,approval.Id,
                market,language,version.CurrencyCode,version.TotalAmount,placements.ToArray()),request.Scope.Trim(),request.EvidenceSha256,request.PlanEvidenceSha256);
            var detail=FleetProposalDraft.Canonical(draft);
            if(detail is null)return Conflict(new{error="Distinct creators, inventory, reconciled package total and reviewed plan required."});
            // The held draft is stored in WeddingPlannerAuditEvents.Detail (varchar(2000)).
            // Refuse explicitly instead of surfacing a database length failure as a bare 409.
            if(detail.Length>FleetProposalDraft.MaxStoredDetailLength)
                return Conflict(new{error="FLEET_DRAFT_EXCEEDS_AUDIT_RECORD_LIMIT: reduce placements or scope.",
                    detailLength=detail.Length,limit=FleetProposalDraft.MaxStoredDetailLength});
            var id=FleetProposalDraft.Id(detail);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null&&!FleetProposalDraft.Matches(prior,advertiserId,request.WorkspaceId,detail))return Conflict();
            if(prior is null){
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=request.WorkspaceId,
                    Action=FleetProposalDraft.Action,ActorType="OPERATOR",ActorLabel=subject,Outcome="DRAFT_HELD",Detail=detail,OccurredAt=DateTime.UtcNow});
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new{proposalId=id,proposal=draft,status="DRAFT_HELD",replay=prior is not null,
                agreementEstablished=false,delivery="NOT_SENT",paymentAuthorized=false,revenueRecognized=false,inventoryReserved=false});
        }catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }
}
