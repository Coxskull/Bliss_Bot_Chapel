using System.Data;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
namespace Bliss.Api.Controllers;

// Author a draft in the existing Economics quote ledger; never approve it here.
[ApiController]
[Authorize]
[Route("api/internal/commercial-fleet-quote")]
public sealed class StaffFleetQuoteController(BlissDbContext db,QuoteService quotes,BlissAuthenticationOptions auth):ControllerBase
{
    private const string Source="BLISS_FLEET_DESK";
    public sealed record Request(Guid OpportunityId,Guid WorkspaceId,Guid[] RecommendationIds,
        string PlanEvidenceSha256,bool PlanReviewed);
    private bool Staff()=>auth.StaffCreativePreparationRequested&&StaffCreativeReadinessController.IsStaff(User,auth);
    [HttpGet]
    public async Task<IActionResult> Read([FromQuery]Guid opportunityId,[FromQuery]Guid workspaceId,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!Staff())return StatusCode(403);
        if(opportunityId==Guid.Empty||workspaceId==Guid.Empty)return BadRequest();
        if(!await WorkspaceMatches(opportunityId,workspaceId,ct))return Conflict();
        var rows=await db.RateRecommendations.AsNoTracking()
            .Where(r=>r.AdvertiserOpportunityId==opportunityId&&r.RangeTarget>0&&r.BlissMatchId!=null
                &&r.AdInventorySlotId!=null&&r.AdInventorySlot!.IsAvailable&&r.GeographicMarket.IsActive
                &&r.BlissMatch!.Status=="APPROVED"&&r.BlissMatch.RuleVersion.IsActive
                &&r.Creator.AuthorityStatus=="VERIFIED"&&r.BlissMatch.CreatorId==r.CreatorId
                &&r.BlissMatch.AdvertiserOpportunityId==opportunityId
                &&r.AdInventorySlot.ContentItem.CreatorId==r.CreatorId
                &&r.GeographicMarket.CountryCode==r.AdvertiserOpportunity!.MarketCountryCode)
            .OrderByDescending(r=>r.CreatedAt).ThenBy(r=>r.Id).Take(50)
            .Select(r=>new{recommendationId=r.Id,matchId=r.BlissMatchId,creatorId=r.CreatorId,
                creatorName=r.Creator.Name,inventorySlotId=r.AdInventorySlotId,currency=r.CurrencyCode,amount=r.RangeTarget})
            .ToArrayAsync(ct);
        // Task 7: only candidates whose slot is effectively available per the canonical hold ledger.
        var placeable=await CommercialPlacementOffer.LedgerAvailableSlots(db,rows.Select(x=>x.inventorySlotId!.Value).ToArray(),DateTime.UtcNow,ct); // one instant for the whole list
        if(placeable is null)return Conflict(new{error="Inventory ledger bound exceeded; no candidates shown."});
        rows=rows.Where(x=>placeable.Contains(x.inventorySlotId!.Value)).ToArray();
        return Ok(new{opportunityId,workspaceId,items=rows,scope="EXISTING_RATE_CANDIDATES_ONLY",approvalGranted=false,inventoryReserved=false});
    }
    private async Task<bool> WorkspaceMatches(Guid opportunityId,Guid workspaceId,CancellationToken ct)
    {
        var o=await db.AdvertiserOpportunities.AsNoTracking().Include(x=>x.AdvertiserProgram)
            .SingleOrDefaultAsync(x=>x.Id==opportunityId,ct);
        if(o is null||o.AuthorityStatus!="VERIFIED"||o.Status!="ACTIVE"||o.AdvertiserProgram.Status!="ACTIVE")return false;
        var ws=await db.WeddingPlannerWorkspaces.AsNoTracking().Where(x=>x.AdvertiserId==o.AdvertiserProgram.AdvertiserId
            &&x.Status=="ACTIVE"&&x.IsPrimary).Select(x=>x.Id).Take(2).ToArrayAsync(ct);
        return ws.Length==1&&ws[0]==workspaceId;
    }
    public sealed record ReviewRequest(Guid OpportunityId,Guid WorkspaceId,Guid QuoteId,Guid QuoteVersionId,
        string Decision,string Rationale,bool TermsReviewed);
    [HttpGet("review")]
    [Authorize(Policy=BlissAuthorization.ReviewPolicy)]
    public async Task<IActionResult> ReadReview([FromQuery]Guid opportunityId,[FromQuery]Guid workspaceId,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!Staff()||!BlissAuthorization.CanReviewWorkspace(User,auth,workspaceId))return StatusCode(403);
        if(!await WorkspaceMatches(opportunityId,workspaceId,ct))return Conflict();
        var rows=await db.Quotes.AsNoTracking().Where(q=>q.AdvertiserOpportunityId==opportunityId&&q.SourceSystem==Source&&q.Status=="DRAFT")
            .SelectMany(q=>q.Versions.Where(v=>v.VersionNumber==q.CurrentVersionNumber&&v.SourceSystem==Source),(q,v)=>new{q,v})
            .OrderByDescending(x=>x.v.CreatedAt).ThenBy(x=>x.q.Id).Take(20)
            .Select(x=>new{quoteId=x.q.Id,quoteVersionId=x.v.Id,currency=x.v.CurrencyCode,amount=x.v.TotalAmount,
                plan=x.v.RevisionReason,placements=x.v.LineItems.OrderBy(l=>l.Id).Select(l=>new{recommendationId=l.RateRecommendationId,
                    creatorId=l.RateRecommendation.CreatorId,creatorName=l.RateRecommendation.Creator.Name,
                    inventorySlotId=l.RateRecommendation.AdInventorySlotId,amount=l.LineAmount}).ToArray()}).ToArrayAsync(ct);
        return Ok(new{opportunityId,workspaceId,items=rows,scope="FLEET_QUOTE_DRAFTS_ONLY",inventoryReserved=false,paymentAuthorized=false});
    }
    [HttpPost("review")]
    [Authorize(Policy=BlissAuthorization.ReviewPolicy)]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Review([FromBody]ReviewRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!Staff()||!BlissAuthorization.CanReviewWorkspace(User,auth,request.WorkspaceId))return StatusCode(403);
        var subject=User.FindFirst("sub")?.Value;
        if(string.IsNullOrWhiteSpace(subject)||subject.Length>128)return StatusCode(403);
        if(request.QuoteId==Guid.Empty||request.QuoteVersionId==Guid.Empty||!request.TermsReviewed
            ||request.Decision is not ("APPROVED" or "REJECTED")||string.IsNullOrWhiteSpace(request.Rationale)
            ||request.Rationale.Length>1000||request.Rationale.Any(char.IsControl))return BadRequest();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var availabilityNow=DateTime.UtcNow; // Task 7: one instant for every availability check in this operation
            if(!await WorkspaceMatches(request.OpportunityId,request.WorkspaceId,ct))return Conflict();
            var q=await db.Quotes.AsNoTracking().Include(x=>x.Versions).ThenInclude(v=>v.LineItems)
                .ThenInclude(l=>l.RateRecommendation).SingleOrDefaultAsync(x=>x.Id==request.QuoteId,ct);
            var v=q?.Versions.SingleOrDefault(x=>x.VersionNumber==q.CurrentVersionNumber);
            if(q is null||v is null||q.AdvertiserOpportunityId!=request.OpportunityId||q.SourceSystem!=Source
                ||v.SourceSystem!=Source||v.Id!=request.QuoteVersionId||v.LineItems.Count<2||v.LineItems.Count>10)return Conflict();
            // Task 7: approval re-checks every placement's inventory with the canonical predicate (rejection does not need it).
            if(request.Decision=="APPROVED")
                foreach(var l in v.LineItems)
                    if(l.RateRecommendation.AdInventorySlotId is not Guid ls||!await CommercialPlacementOffer.SlotEffectivelyAvailable(db,ls,
                        l.RateRecommendation.CreatorId,l.RateRecommendation.ContentItemId,availabilityNow,ct))
                        return Conflict(new{error="A placement's inventory is unavailable, held, or its hold ledger is unreadable; nothing approved."});
            var key=ControlledAiService.Hash(q.Id.ToString("D")+":"+v.Id.ToString("D")+":"+request.Decision+":"+request.Rationale.Trim());
            var result=await quotes.DecideApprovalAsync(new DecideQuoteApprovalCommand(q.Id,v.Id,request.Decision,
                subject,request.Rationale.Trim(),"BLISS_FLEET_REVIEW",key),ct);
            var decision=await db.QuoteApprovalDecisions.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==result.ActionId,ct);
            if(decision is null||decision.QuoteId!=q.Id||decision.QuoteVersionId!=v.Id||decision.Decision!=request.Decision
                ||result.Quote.Status!=request.Decision)return Conflict();
            await tx.CommitAsync(ct);
            return Ok(new{quoteId=q.Id,quoteVersionId=v.Id,decisionId=decision.Id,status=decision.Decision,
                amount=v.TotalAmount,currency=v.CurrencyCode,replay=result.IsReplay,inventoryReserved=false,paymentAuthorized=false,revenueRecognized=false});
        }catch(InvalidOperationException){return Conflict();}catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }
    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Create([FromBody]Request request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!Staff())return StatusCode(403);
        var subject=User.FindFirst("sub")?.Value;if(string.IsNullOrWhiteSpace(subject)||subject.Length>128)return StatusCode(403);
        if(request.OpportunityId==Guid.Empty||request.WorkspaceId==Guid.Empty||!request.PlanReviewed
            ||!CreatorCompensationProposal.ValidDocumentHash(request.PlanEvidenceSha256)
            ||request.RecommendationIds is not {Length:>=2 and <=10}
            ||request.RecommendationIds.Any(x=>x==Guid.Empty)||request.RecommendationIds.Distinct().Count()!=request.RecommendationIds.Length)return BadRequest();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var availabilityNow=DateTime.UtcNow; // Task 7: one instant for every availability check in this operation
            if(!await WorkspaceMatches(request.OpportunityId,request.WorkspaceId,ct))return Conflict();
            var rates=await db.RateRecommendations.AsNoTracking().Include(r=>r.GeographicMarket)
                .Include(r=>r.AdvertiserOpportunity).Include(r=>r.Creator).Include(r=>r.BlissMatch).ThenInclude(m=>m!.RuleVersion)
                .Where(r=>request.RecommendationIds.Contains(r.Id)).OrderBy(r=>r.Id).ToArrayAsync(ct);
            if(rates.Length!=request.RecommendationIds.Length||rates.Select(r=>r.CreatorId).Distinct().Count()!=rates.Length
                ||rates.Select(r=>r.AdInventorySlotId).Distinct().Count()!=rates.Length||rates.Select(r=>r.CurrencyCode).Distinct().Count()!=1)return Conflict();
            foreach(var r in rates){
                var m=r.BlissMatch;var o=r.AdvertiserOpportunity;
                if(m is null||o is null||r.AdvertiserOpportunityId!=request.OpportunityId||m.AdvertiserOpportunityId!=o.Id
                    ||m.CreatorId!=r.CreatorId||m.Status!="APPROVED"||!m.RuleVersion.IsActive||r.Creator.AuthorityStatus!="VERIFIED"
                    ||!r.GeographicMarket.IsActive||r.GeographicMarket.CountryCode!=o.MarketCountryCode
                    ||r.AdInventorySlotId is not Guid slot||r.RangeTarget<=0||decimal.Round(r.RangeTarget,2)!=r.RangeTarget
                    ||r.CurrencyCode is not {Length:3}||r.CurrencyCode.Any(c=>c is <'A' or >'Z'))return Conflict();
                var evaluation=await db.MatchEvaluationRuns.AsNoTracking().Where(x=>x.BlissMatchId==m.Id)
                    .OrderByDescending(x=>x.StartedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
                var review=await db.MatchReviewDecisions.AsNoTracking().Where(x=>x.BlissMatchId==m.Id)
                    .OrderByDescending(x=>x.CompletedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
                if(evaluation is null||evaluation.Status!="COMPLETED"||evaluation.CompletedAt is null||evaluation.RuleVersionId!=m.RuleVersionId
                    ||evaluation.CreatorId!=m.CreatorId||review is null||review.Status!="COMPLETED"||review.CreatorId!=m.CreatorId
                    ||review.MatchEvaluationRunId!=evaluation.Id||review.Decision!="APPROVE"||review.ResultingMatchStatus!="APPROVED"
                    ||review.CompletedAt<evaluation.CompletedAt)return Conflict(new{error="Current approved match review required."});
                // Task 7: canonical effective availability (slot flag, ownership and hold ledger).
                if(!await CommercialPlacementOffer.SlotEffectivelyAvailable(db,slot,r.CreatorId,r.ContentItemId,availabilityNow,ct))
                    return Conflict(new{error="Fleet placement inventory unavailable, held, or its hold ledger is unreadable."});
            }
            var key=ControlledAiService.Hash(request.OpportunityId.ToString("D")+":"+request.WorkspaceId.ToString("D")+":"
                +request.PlanEvidenceSha256+":"+string.Join(",",rates.Select(r=>r.Id.ToString("D"))));
            var lines=rates.Select(r=>new QuoteLineCommand(r.Id,"Fleet creator placement",1m,r.RangeTarget)).ToArray();
            var result=await quotes.CreateAsync(new CreateQuoteCommand(request.OpportunityId,subject,
                "Reviewed fleet market and inventory plan SHA-256: "+request.PlanEvidenceSha256,lines,Source,key),ct);
            var q=result.Quote;var v=q.Versions.SingleOrDefault(x=>x.Id==result.NewQuoteVersionId);
            if(q.AdvertiserOpportunityId!=request.OpportunityId||v is null||v.LineItems.Count!=rates.Length
                ||v.TotalAmount!=rates.Sum(r=>r.RangeTarget)||v.CurrencyCode!=rates[0].CurrencyCode
                ||rates.Any(r=>!v.LineItems.Any(l=>l.RateRecommendationId==r.Id&&l.Quantity==1&&l.UnitAmount==r.RangeTarget&&l.LineAmount==r.RangeTarget)))
                return Conflict();
            await tx.CommitAsync(ct);
            return Ok(new{quoteId=q.Id,quoteVersionId=v.Id,status=q.Status,amount=v.TotalAmount,currency=v.CurrencyCode,
                placementCount=v.LineItems.Count,replay=result.IsReplay,approvalGranted=false,inventoryReserved=false,paymentAuthorized=false,revenueRecognized=false});
        }catch(InvalidOperationException){return Conflict();}catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }
}
