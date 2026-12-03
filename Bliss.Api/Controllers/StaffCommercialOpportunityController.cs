using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/internal/commercial-opportunities")]
public sealed class StaffCommercialOpportunityController(BlissDbContext db,BlissAuthenticationOptions auth):ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Read([FromQuery] Guid? opportunityId,[FromQuery] int limit=20,CancellationToken ct=default)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(limit is <1 or >100||opportunityId==Guid.Empty)return BadRequest();
        // Exclude known synthetic fixtures and unverified records from candidate
        // results. Query only existing records; no new research or match formation.
        var query=db.BlissMatches.AsNoTracking().Where(m=>m.Creator.AuthorityStatus=="VERIFIED"
            &&m.AdvertiserOpportunity.AuthorityStatus=="VERIFIED"&&m.AdvertiserOpportunity.Status=="ACTIVE"
            &&m.AdvertiserOpportunity.AdvertiserProgram.Status=="ACTIVE");
        if(opportunityId.HasValue)query=query.Where(m=>m.AdvertiserOpportunityId==opportunityId);
        var rows=await query.OrderByDescending(m=>m.OverallScore).ThenByDescending(m=>m.ConfidenceScore).ThenBy(m=>m.Id)
            .Take(limit).Select(m=>new{matchId=m.Id,creatorId=m.CreatorId,opportunityId=m.AdvertiserOpportunityId,
                programId=m.AdvertiserOpportunity.AdvertiserProgramId,advertiserId=m.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId,
                m.Status,m.OverallScore,m.ConfidenceScore,market=m.AdvertiserOpportunity.MarketCountryCode,language=m.AdvertiserOpportunity.Language,
                commissionPercentage=m.AdvertiserOpportunity.CommissionPercentage,affiliateFixedFee=m.AdvertiserOpportunity.FixedFee,
                commissionType=m.AdvertiserOpportunity.CommissionType,
                programAccess=m.AdvertiserOpportunity.AdvertiserProgram.ProgramAccesses.Any(a=>a.Status=="APPROVED"&&a.ApprovedAt!=null)
                    &&!m.AdvertiserOpportunity.AdvertiserProgram.ProgramAccesses.Any(a=>a.Status!="APPROVED"),
                networkAccess=m.AdvertiserOpportunity.AdvertiserProgram.Advertiser.NetworkAccesses.Any(a=>a.Status=="APPROVED"&&a.ApprovedAt!=null)
                    &&!m.AdvertiserOpportunity.AdvertiserProgram.Advertiser.NetworkAccesses.Any(a=>a.Status!="APPROVED"),
                evaluation=db.MatchEvaluationRuns.Where(e=>e.BlissMatchId==m.Id&&e.Status=="COMPLETED").OrderByDescending(e=>e.CompletedAt)
                    .ThenByDescending(e=>e.Id).Select(e=>new{e.Id,e.RuleVersionId}).FirstOrDefault(),
                review=db.MatchReviewDecisions.Where(e=>e.BlissMatchId==m.Id&&e.Status=="COMPLETED").OrderByDescending(e=>e.CompletedAt)
                    .ThenByDescending(e=>e.Id).Select(e=>new{e.MatchEvaluationRunId,e.Decision,e.ResultingMatchStatus}).FirstOrDefault(),
                m.RuleVersionId}).ToListAsync(ct);
        var items=rows.Select(m=>{
            var currentApproval=m.Status=="APPROVED"&&m.evaluation is not null&&m.evaluation.RuleVersionId==m.RuleVersionId
                &&m.review?.MatchEvaluationRunId==m.evaluation.Id&&m.review.Decision=="APPROVE"&&m.review.ResultingMatchStatus=="APPROVED";
            return new{m.matchId,m.creatorId,m.opportunityId,m.programId,m.advertiserId,m.Status,m.OverallScore,m.ConfidenceScore,m.market,m.language,
                currentApproval,affiliateTerms=new{m.commissionPercentage,m.affiliateFixedFee,m.commissionType,
                    fixedFeeCurrency=(string?)null,programAccessRecorded=m.programAccess,networkAccessRecorded=m.networkAccess},
                models=CommercialMarriageAssessment.Assess(new(true,true,true,true,m.programAccess,m.networkAccess,currentApproval,
                    m.commissionPercentage,m.affiliateFixedFee,m.commissionType,m.market,m.language))};
        }).ToArray();
        return Ok(new{recordsReturned=items.Length,distinctCreators=items.Select(x=>x.creatorId).Distinct().Count(),
            distinctOpportunities=items.Select(x=>x.opportunityId).Distinct().Count(),items,
            scope="EXISTING_VERIFIED_MATCHES_ONLY",limit,proposalPrepared=false,agreementEstablished=false,
            paymentAuthorized=false,deliveryAuthorized=false,revenueRecognized=false});
    }
}
