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
[Route("api/internal/commercial-proposal/lead-generation")]
public sealed class StaffLeadGenerationProposalController(BlissDbContext db,BlissAuthenticationOptions auth):ControllerBase
{
    public sealed record Request(Guid MatchId,Guid WorkspaceId,string Scope,string EvidenceSha256,
        LeadGenerationProposalDraft.Terms Terms,bool TermsReviewed);
    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Prepare([FromBody] Request request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        var subject=User.FindFirst("sub")?.Value;if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        if(request.MatchId==Guid.Empty||request.WorkspaceId==Guid.Empty||!request.TermsReviewed||request.Terms is null
            ||!CreatorCompensationProposal.ValidDocumentHash(request.EvidenceSha256)
            ||request.Scope is not {Length:>0 and <=500}||string.IsNullOrWhiteSpace(request.Scope)||request.Scope.Any(char.IsControl))return BadRequest();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var match=await db.BlissMatches.AsNoTracking().Include(x=>x.Creator).Include(x=>x.RuleVersion)
                .Include(x=>x.AdvertiserOpportunity).ThenInclude(x=>x.AdvertiserProgram)
                .SingleOrDefaultAsync(x=>x.Id==request.MatchId,ct);
            if(match is null||match.Status!="APPROVED"||!match.RuleVersion.IsActive||match.Creator.AuthorityStatus!="VERIFIED"
                ||match.AdvertiserOpportunity.AuthorityStatus!="VERIFIED"||match.AdvertiserOpportunity.Status!="ACTIVE"
                ||match.AdvertiserOpportunity.AdvertiserProgram.Status!="ACTIVE")return Conflict(new{error="Verified current approved commercial match required."});
            var opportunity=match.AdvertiserOpportunity;var program=opportunity.AdvertiserProgram;var advertiserId=program.AdvertiserId;
            var workspaces=await db.WeddingPlannerWorkspaces.AsNoTracking().Where(x=>x.AdvertiserId==advertiserId&&x.Status=="ACTIVE"&&x.IsPrimary)
                .Select(x=>x.Id).Take(2).ToArrayAsync(ct);
            if(workspaces.Length!=1||workspaces[0]!=request.WorkspaceId)return Conflict(new{error="Exactly one current primary advertiser workspace required."});
            var evaluation=await db.MatchEvaluationRuns.AsNoTracking().Where(x=>x.BlissMatchId==match.Id)
                .OrderByDescending(x=>x.StartedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
            var review=await db.MatchReviewDecisions.AsNoTracking().Where(x=>x.BlissMatchId==match.Id)
                .OrderByDescending(x=>x.CompletedAt).ThenByDescending(x=>x.Id).FirstOrDefaultAsync(ct);
            if(evaluation is null||evaluation.Status!="COMPLETED"||evaluation.CompletedAt is null||evaluation.RuleVersionId!=match.RuleVersionId
                ||evaluation.CreatorId!=match.CreatorId||review is null||review.Status!="COMPLETED"
                ||review.CreatorId!=match.CreatorId||review.MatchEvaluationRunId!=evaluation.Id||review.Decision!="APPROVE"
                ||review.ResultingMatchStatus!="APPROVED"||review.CompletedAt<evaluation.CompletedAt)
                return Conflict(new{error="Current completed matching evaluation and approval required."});
            var market=opportunity.MarketCountryCode;var language=opportunity.Language;
            if(market is not {Length:2}||market.Any(c=>c is <'A' or >'Z')
                ||language is not {Length:>0 and <=64}||language.Any(char.IsControl))
                return Conflict(new{error="Verified market and language required."});
            var draft=new LeadGenerationProposalDraft.Draft("LEAD_GENERATION_PARTNERSHIP",
                new(match.Id,evaluation.Id,review.Id,opportunity.Id,match.CreatorId,request.WorkspaceId,program.Id,
                market,language),request.Terms,request.Scope.Trim(),request.EvidenceSha256);
            var detail=LeadGenerationProposalDraft.Canonical(draft);
            if(detail is null)return BadRequest(new{error="Complete bounded reviewed payable-lead, rate, attribution and collection permission evidence required."});
            var id=LeadGenerationProposalDraft.Id(detail);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null&&!LeadGenerationProposalDraft.Matches(prior,advertiserId,request.WorkspaceId,detail))return Conflict();
            if(prior is null){
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=request.WorkspaceId,
                    Action=LeadGenerationProposalDraft.Action,ActorType="OPERATOR",ActorLabel=subject,Outcome="DRAFT_HELD",Detail=detail,OccurredAt=DateTime.UtcNow});
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new{proposalId=id,proposal=draft,status="DRAFT_HELD",replay=prior is not null,
                agreementEstablished=false,delivery="NOT_SENT",paymentAuthorized=false,revenueRecognized=false,
                leadCollectionAuthorized=false,trackingEnabled=false,payableLeadRecorded=false});
        }catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }
}
