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
[Route("api/internal/commercial-proposal")]
public sealed class StaffCommercialProposalController(BlissDbContext db,BlissAuthenticationOptions auth):ControllerBase
{
    public sealed record Request(Guid MatchId,Guid QuoteId,Guid WorkspaceId,string Model,string Scope,
        string EvidenceSha256,bool CommercialScopeReviewed,string? AffiliateEvidenceSha256=null,bool AffiliateTermsReviewed=false);
    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Prepare([FromBody] Request request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        var subject=User.FindFirst("sub")?.Value;if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        if(request.MatchId==Guid.Empty||request.QuoteId==Guid.Empty||request.WorkspaceId==Guid.Empty
            ||request.Model is not ("SPONSORED_PARTNERSHIP" or "HYBRID_PARTNERSHIP")||!request.CommercialScopeReviewed
            ||!CreatorCompensationProposal.ValidDocumentHash(request.EvidenceSha256))return BadRequest();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var availabilityNow=DateTime.UtcNow; // Task 7: one instant for every availability check in this operation
            var match=await db.BlissMatches.AsNoTracking().Include(x=>x.Creator).Include(x=>x.RuleVersion)
                .Include(x=>x.AdvertiserOpportunity).ThenInclude(x=>x.AdvertiserProgram)
                .SingleOrDefaultAsync(x=>x.Id==request.MatchId,ct);
            if(match is null||match.Status!="APPROVED"||!match.RuleVersion.IsActive||match.Creator.AuthorityStatus!="VERIFIED"
                ||match.AdvertiserOpportunity.AuthorityStatus!="VERIFIED"||match.AdvertiserOpportunity.Status!="ACTIVE"
                ||match.AdvertiserOpportunity.AdvertiserProgram.Status!="ACTIVE")return Conflict(new{error="Verified current approved commercial match required."});
            var opportunity=match.AdvertiserOpportunity;var advertiserId=opportunity.AdvertiserProgram.AdvertiserId;
            if(!await db.WeddingPlannerWorkspaces.AsNoTracking().AnyAsync(x=>x.Id==request.WorkspaceId&&x.AdvertiserId==advertiserId
                &&x.Status=="ACTIVE"&&x.IsPrimary,ct))return Conflict(new{error="Current advertiser workspace required."});
            var evaluation=await db.MatchEvaluationRuns.AsNoTracking().Where(x=>x.BlissMatchId==match.Id)
                .OrderByDescending(x=>x.StartedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
            var review=await db.MatchReviewDecisions.AsNoTracking().Where(x=>x.BlissMatchId==match.Id)
                .OrderByDescending(x=>x.CompletedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
            if(evaluation is null||evaluation.Status!="COMPLETED"||evaluation.CompletedAt is null||evaluation.RuleVersionId!=match.RuleVersionId
                ||evaluation.CreatorId!=match.CreatorId||review is null||review.Status!="COMPLETED"||review.CreatorId!=match.CreatorId
                ||review.MatchEvaluationRunId!=evaluation.Id||review.Decision!="APPROVE"||review.ResultingMatchStatus!="APPROVED"
                ||review.CompletedAt<evaluation.CompletedAt)return Conflict(new{error="Current matching review required."});
            var quote=await db.Quotes.AsNoTracking().Include(x=>x.Versions).ThenInclude(x=>x.LineItems)
                .ThenInclude(x=>x.RateRecommendation).ThenInclude(x=>x.GeographicMarket)
                .SingleOrDefaultAsync(x=>x.Id==request.QuoteId,ct);
            if(quote is null||quote.AdvertiserOpportunityId!=opportunity.Id||quote.Status!="APPROVED")return Conflict(new{error="Current approved Economics quote required."});
            var version=quote.Versions.SingleOrDefault(x=>x.VersionNumber==quote.CurrentVersionNumber);
            var approval=await db.QuoteApprovalDecisions.AsNoTracking().Where(x=>x.QuoteId==quote.Id)
                .OrderByDescending(x=>x.CreatedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
            if(version is null||approval is null||approval.QuoteVersionId!=version.Id||approval.Decision!="APPROVED"
                ||version.LineItems.Count!=1||version.TotalAmount<=0||version.CurrencyCode!=quote.CurrencyCode)return Conflict();
            var line=version.LineItems.Single();var rate=line.RateRecommendation;
            if(line.Quantity!=1||line.UnitAmount!=line.LineAmount||line.LineAmount!=version.TotalAmount||line.CurrencyCode!=version.CurrencyCode
                ||rate.CurrencyCode!=version.CurrencyCode||rate.CreatorId!=match.CreatorId||rate.BlissMatchId!=match.Id
                ||rate.AdvertiserOpportunityId!=opportunity.Id||rate.AdInventorySlotId is not Guid slot
                ||!rate.GeographicMarket.IsActive||rate.GeographicMarket.CountryCode!=opportunity.MarketCountryCode)return Conflict(new{error="Exact matching quote, creator, market and inventory required."});
            // Task 7: canonical effective availability (slot flag, ownership and hold ledger), not IsAvailable alone.
            if(!await CommercialPlacementOffer.SlotEffectivelyAvailable(db,slot,match.CreatorId,rate.ContentItemId,availabilityNow,ct))
                return Conflict(new{error="Quoted inventory is unavailable, held, or its hold ledger is unreadable."});
            decimal? percentage=null;string? affiliateEvidence=null;
            if(request.Model=="HYBRID_PARTNERSHIP"){
                // The affiliate leg is a separate reviewed term, never inferred
                // from the independent Economics advertising fee.
                var access=await db.ProgramAccesses.AsNoTracking().Where(x=>x.AdvertiserProgramId==opportunity.AdvertiserProgramId).ToListAsync(ct);
                if(!request.AffiliateTermsReviewed||!CreatorCompensationProposal.ValidDocumentHash(request.AffiliateEvidenceSha256)
                    ||opportunity.CommissionType!="PERCENTAGE"||opportunity.CommissionPercentage is not (>0 and <=100)
                    ||opportunity.FixedFee is >0||access.Count==0||access.Any(x=>x.Status!="APPROVED"||x.ApprovedAt is null))
                    return Conflict(new{error="Exact reviewed percentage-based affiliate terms and program access required."});
                percentage=opportunity.CommissionPercentage;affiliateEvidence=request.AffiliateEvidenceSha256;
            }else if(request.AffiliateTermsReviewed||request.AffiliateEvidenceSha256 is not null)return BadRequest();
            var draft=new CommercialProposalDraft.Draft(request.Model,new(match.Id,evaluation.Id,review.Id,opportunity.Id,match.CreatorId,
                request.WorkspaceId,quote.Id,version.Id,approval.Id,line.Id,slot,opportunity.MarketCountryCode??"",opportunity.Language??"",
                version.CurrencyCode,version.TotalAmount,percentage,affiliateEvidence),request.Scope,request.EvidenceSha256);
            var detail=CommercialProposalDraft.Canonical(draft);if(detail is null)return BadRequest(new{error="Complete bounded proposal scope and evidence required."});
            var id=CommercialProposalDraft.Id(detail);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null&&!CommercialProposalDraft.Matches(prior,advertiserId,request.WorkspaceId,detail))return Conflict();
            if(prior is null){
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=request.WorkspaceId,
                    Action=CommercialProposalDraft.Action,ActorType="OPERATOR",ActorLabel=subject,Outcome="DRAFT_HELD",Detail=detail,OccurredAt=DateTime.UtcNow});
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new{proposalId=id,proposal=draft,status="DRAFT_HELD",replay=prior is not null,
                agreementEstablished=false,delivery="NOT_SENT",paymentAuthorized=false,revenueRecognized=false,inventoryReserved=false});
        }catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }
}
