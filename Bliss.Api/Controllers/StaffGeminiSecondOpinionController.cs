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
[Route("api/internal/creative-readiness/second-opinion")]
public sealed class StaffGeminiSecondOpinionController(BlissDbContext db,BlissAuthenticationOptions auth,BlissRuntimeOptions runtime):ControllerBase
{
    public sealed record Request(Guid WorkspaceId,string Topic,Guid AuthorizationId,bool ApprovedOneCall);
    private bool Owner()=>StaffCreativeReadinessController.IsStaff(User,auth)
        && User.Claims.Any(c=>c.Type==auth.RoleClaimType&&c.Value==auth.AdminRole&&c.Issuer==auth.Authority&&c.OriginalIssuer==auth.Authority);
    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Advise(Request request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!Owner())return StatusCode(403);
        var prompt=GeminiSecondOpinion.Prompt(request.Topic);
        if(prompt is null||!request.ApprovedOneCall||request.WorkspaceId==Guid.Empty||request.AuthorizationId==Guid.Empty)return BadRequest();
        var key=Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        // A configured credential does not authorize spend. The existing operator must pin one exact authorization and workspace.
        if(Environment.GetEnvironmentVariable("GEMINI_SECOND_OPINION_ENABLED")!="YES"||string.IsNullOrWhiteSpace(key)
            ||!Guid.TryParse(Environment.GetEnvironmentVariable("GEMINI_SECOND_OPINION_AUTHORIZATION_ID"),out var permit)||permit!=request.AuthorizationId
            ||!Guid.TryParse(Environment.GetEnvironmentVariable("GEMINI_SECOND_OPINION_WORKSPACE_ID"),out var workspace)||workspace!=request.WorkspaceId)
            return Conflict(new{error="Exact Gemini call authority not configured.",providerCall=false});
        var options=runtime.ControlledAi;
        var reserve=options.TextReservationUsd;
        if(!options.Enabled||reserve<0.003m||reserve>GeminiSecondOpinion.MaxReservationUsd||decimal.Round(reserve,6)!=reserve
            ||options.MaxCallsPerDay<=0||options.DailyBudgetUsd<=0||options.TotalBudgetUsd<=0)
            return Conflict(new{error="Existing controlled AI text budget does not authorize this call.",providerCall=false});
        var fingerprint=ControlledAiService.Hash(prompt);
        var actor=User.FindFirst("sub")!.Value;
        ControlledAiRun run;
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var previous=await db.ControlledAiRuns.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==permit,ct);
            if(previous is not null){
                if(previous.Provider!=GeminiSecondOpinion.Provider||previous.WorkspaceId!=workspace||previous.RequestSha256!=fingerprint)return Conflict();
                return Ok(new{runId=previous.Id,status=previous.Status,model=previous.Model,advice=previous.OutputText,previous.InputTokens,previous.OutputTokens,previous.ActualUsd,previous.CostStatus,replay=true,providerCall=false,executionAuthorized=false});
            }
            if(!await db.WeddingPlannerWorkspaces.AsNoTracking().AnyAsync(x=>x.Id==workspace&&x.Status=="ACTIVE",ct))return NotFound();
            if(await db.ControlledAiRuns.AnyAsync(x=>x.CostStatus=="OVER_RESERVATION"||(x.Provider==GeminiSecondOpinion.Provider&&x.CostStatus=="UNRECORDED")||(options.ImagePilotEnabled&&x.Kind=="IMAGE"&&x.Model=="gpt-image-2.5-flare"&&x.Status!="QUEUED"&&x.Status!="RUNNING"&&x.CostStatus!="PROVIDER_REPORTED"),ct))
                return Conflict(new{error="Unreconciled Gemini or over-reservation cost.",providerCall=false});
            var day=DateTime.UtcNow.Date;
            var daily=await db.ControlledAiDailyUsage.SingleOrDefaultAsync(x=>x.Day==day,ct);
            var total=await db.ControlledAiBudgetLedgers.SingleOrDefaultAsync(x=>x.Id==1,ct);
            if((daily?.Calls??0)>=options.MaxCallsPerDay||(daily?.ReservedUsd??0)+reserve>options.DailyBudgetUsd||(total?.ReservedUsd??0)+reserve>options.TotalBudgetUsd)
                return Conflict(new{error="Existing AI budget exhausted.",providerCall=false});
            if(daily is null){daily=new ControlledAiDailyUsage{Day=day};db.Add(daily);}
            if(total is null){total=new ControlledAiBudgetLedger();db.Add(total);}
            daily.Calls++;daily.ReservedUsd+=reserve;daily.Revision++;total.Calls++;total.ReservedUsd+=reserve;total.Revision++;
            var now=DateTime.UtcNow;
            run=new ControlledAiRun{Id=permit,WorkspaceId=workspace,Kind="TEXT",Provider=GeminiSecondOpinion.Provider,Model=GeminiSecondOpinion.Model,
                PromptVersion=GeminiSecondOpinion.PromptVersion,InputSnapshotJson=System.Text.Json.JsonSerializer.Serialize(new{topic=request.Topic}),
                InputSha256=fingerprint,RequestSha256=fingerprint,ExecutionConfigSha256=ControlledAiService.Hash(GeminiSecondOpinion.Endpoint),
                IdempotencyKey=GeminiSecondOpinion.Prefix+permit.ToString("N"),ActorLabel=actor,ReservedUsd=reserve,Status="RUNNING",CreatedAt=now,StartedAt=now,DeadlineAt=now.AddSeconds(30)};
            run.InputSha256=ControlledAiService.Hash(run.InputSnapshotJson);
            db.Add(run);db.Add(new ControlledAiEvent{Id=Guid.NewGuid(),RunId=run.Id,Action="RUNNING",ActorLabel=actor,CreatedAt=now});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
        }catch(DbUpdateException){return Conflict(new{error="Reservation conflict; inspect original authorization.",providerCall=false});}
        catch(System.Data.Common.DbException){return StatusCode(503,new{error="Reservation unavailable.",providerCall=false});}
        GeminiSecondOpinion.Reply? reply=null;string failure="";
        try{reply=await GeminiSecondOpinion.Execute(prompt,key,ct);}
        catch(AiProviderException ex){failure=ex.Code;}
        catch(OperationCanceledException){failure="GEMINI_INTERRUPTED";}
        catch(Exception){failure="GEMINI_PROVIDER_FAILURE";}
        // Never retry a provider request or treat missing billing evidence as zero.
        try{
            await db.Entry(run).ReloadAsync(CancellationToken.None);
            if(run.Status!="RUNNING")return Conflict(new{runId=run.Id,status=run.Status,providerCall="ATTEMPTED",executionAuthorized=false});
            run.Status=reply is null?"FAILED":"SUCCEEDED_PENDING_REVIEW";run.FailureCode=failure;run.FinishedAt=DateTime.UtcNow;
            if(reply is not null){
                run.OutputText=reply.Text;run.OutputSha256=ControlledAiService.Hash(reply.Text);
                run.ProviderRequestId=reply.ResponseId;run.InputTokens=reply.InputTokens;run.OutputTokens=reply.OutputTokens;
                if(reply.MeteredEstimateUsd>reserve)run.CostStatus="OVER_RESERVATION";
            }
            db.Add(new ControlledAiEvent{Id=Guid.NewGuid(),RunId=run.Id,Action=run.Status,ActorLabel=actor,CreatedAt=DateTime.UtcNow});
            await db.SaveChangesAsync(CancellationToken.None);
        }catch(DbUpdateException){return StatusCode(503,new{runId=run.Id,providerCall="ATTEMPTED",status="RECONCILIATION_REQUIRED",automaticRetry=false});}
        catch(System.Data.Common.DbException){return StatusCode(503,new{runId=run.Id,providerCall="ATTEMPTED",status="RECONCILIATION_REQUIRED",automaticRetry=false});}
        return Ok(new{runId=run.Id,run.Status,run.Model,advice=run.OutputText,run.ProviderRequestId,run.InputTokens,run.OutputTokens,run.ReservedUsd,run.ActualUsd,run.CostStatus,meteredEstimateUsd=reply?.MeteredEstimateUsd,run.FailureCode,providerCall="ATTEMPTED",automaticRetry=false,executionAuthorized=false,release="HELD",delivery="NOT_SENT"});
    }
}
