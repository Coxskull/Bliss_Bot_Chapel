using System.Data;
using System.Security.Claims;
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

[ApiController]
[Authorize]
[Route("api/internal/starter-video")]
public sealed class StaffStarterVideoRenderController(BlissDbContext db,BlissAuthenticationOptions auth):ControllerBase
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public sealed record StarterVideoRequest(Guid CampaignId,Guid OfferId,Guid WorkspaceId,Guid ReconciliationId,
        Guid SourceRunId,string SourceOutputId,string SourceArtworkSha256,Guid BriefId,string BriefSha256,
        string ManifestSha256,StarterVideoManifest.Request VideoPreparation,bool OwnerApprovedSingleRender,
        bool NoPaidProviderCallsApproved,Guid? AuthorizationId=null,string? AuthorizationSha256=null);

    private bool OwnerAdmin()
    {
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return false;
        var roles=User.Claims.Where(c=>string.Equals(c.Type,auth.RoleClaimType,StringComparison.OrdinalIgnoreCase)
            ||string.Equals(c.Type,ClaimTypes.Role,StringComparison.OrdinalIgnoreCase)
            ||string.Equals(c.Type,"role",StringComparison.OrdinalIgnoreCase)
            ||string.Equals(c.Type,"roles",StringComparison.OrdinalIgnoreCase)).ToArray();
        return roles.Length==1&&roles[0].Type==auth.RoleClaimType&&roles[0].Issuer==auth.Authority
            &&roles[0].OriginalIssuer==auth.Authority&&roles[0].Value==auth.AdminRole;
    }
    private static bool ValidRequest(StarterVideoRequest r,bool dispatch)
    {
        return r.CampaignId!=Guid.Empty&&r.OfferId!=Guid.Empty&&r.WorkspaceId!=Guid.Empty&&r.ReconciliationId!=Guid.Empty
            &&r.SourceRunId!=Guid.Empty&&r.BriefId!=Guid.Empty
            &&(r.SourceOutputId is "static_or_carousel_creative_1" or "static_or_carousel_creative_2")
            &&CreatorCompensationProposal.ValidDocumentHash(r.SourceArtworkSha256)
            &&CreatorCompensationProposal.ValidDocumentHash(r.BriefSha256)
            &&CreatorCompensationProposal.ValidDocumentHash(r.ManifestSha256)
            &&r.VideoPreparation is {ReviewedAgainstApprovedBrief:true}
            &&r.VideoPreparation.Spec==new StarterVideoManifest.Spec(1080,1920,10000,"h264")
            &&r.OwnerApprovedSingleRender&&r.NoPaidProviderCallsApproved
            &&(dispatch?r.AuthorizationId is Guid id&&id!=Guid.Empty&&CreatorCompensationProposal.ValidDocumentHash(r.AuthorizationSha256)
                :r.AuthorizationId is null&&r.AuthorizationSha256 is null);
    }
    private async Task<(StarterServiceOffer.Accepted Accepted,ControlledAiRun Run,StarterVideoManifest.Manifest Manifest,
        StarterStripeReceipt PaymentReceipt,string PaymentReceiptSha256)?> VerifyOrder(StarterVideoRequest request,CancellationToken ct)
    {
        var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,request.OfferId,ct);
        if(accepted is null||accepted.WorkspaceId!=request.WorkspaceId)return null;
        var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
        var reconciliation=await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,
            request.CampaignId,request.ReconciliationId,ct);
        if(progress.ReconciliationId!=request.ReconciliationId||reconciliation is null
            ||string.IsNullOrWhiteSpace(reconciliation.RequestId))return null;
        var receipt=await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
        if(receipt is null||!StarterArtworkDelivery.MatchesSignedReceipt(reconciliation,accepted.VersionId,request.CampaignId,receipt)
            ||!await StarterPayerEvidence.Recorded(db,accepted,request.ReconciliationId,receipt,ct))return null;
        var run=await PaidStarterArtworkReview.FindRun(db,accepted,request.CampaignId,request.ReconciliationId,request.SourceOutputId,request.SourceRunId,ct);
        var binding=run is null?null:PaidStarterExecution.Parse(run);
        if(run is null||binding is null||run.Id!=request.SourceRunId||run.OutputSha256!=request.SourceArtworkSha256
            ||binding.BriefId!=request.BriefId||binding.CampaignDigest!=request.BriefSha256
            ||!PaidStarterArtworkReview.ValidArtwork(run)||!await PaidStarterArtworkReview.Passed(db,accepted,run,ct))return null;
        var grant=await CampaignImageAuthorization.Current(db,accepted.WorkspaceId,binding.BriefId,ct,request.OfferId);
        if(grant is null||grant.CampaignDigest!=binding.CampaignDigest||grant.RecipeDigest!=binding.RecipeDigest
            ||grant.ReceiptId!=binding.ConsentReceiptId)return null;
        if(await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x=>x.Id==StarterPackageEvidence.Id(request.OfferId)
            ||x.Id==StarterPackageEvidence.RevisionId(request.OfferId),ct))return null;
        var manifest=StarterVideoManifest.Build(accepted,run,request.VideoPreparation);
        if(manifest is null||ControlledAiService.Hash(StarterVideoManifest.Serialize(manifest))!=request.ManifestSha256
            ||!StarterVideoRenderAuthorization.MatchesManifest(manifest))return null;
        var paymentHash=ControlledAiService.Hash(JsonSerializer.Serialize(receipt,Json));
        return (accepted,run,manifest,receipt,paymentHash);
    }

    [HttpPost("render-authorization")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Authorize([FromBody] StarterVideoRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!OwnerAdmin())return StatusCode(403);
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested||!auth.StarterArtworkDeliveryRequested)
            return StatusCode(403);
        if(!ValidRequest(request,false))return BadRequest();
        try{
            (StarterServiceOffer.Accepted Accepted,ControlledAiRun Run,StarterVideoManifest.Manifest Manifest,StarterStripeReceipt PaymentReceipt,string PaymentReceiptSha256) verified;
            await using(var tx=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct)){
                var current=await VerifyOrder(request,ct);
                if(current is null)return Conflict(new{error="Exact accepted order, signed payment, current consent and original PASS artwork required."});
                verified=current.Value;
                await tx.CommitAsync(ct);
            }
            var payment=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(verified.PaymentReceipt,ct);
            if(!payment.Verified)return Conflict(new{error="Current settled payment readback required."});
            var sourceReceipt=await StarterFactoryVideoTransfer.Default.Admit(verified.Manifest,
                verified.Run.OutputImage??[],ct);
            if(sourceReceipt is null)return StatusCode(503,new{error="Exact original artwork not held by Factory."});
            var status=await StarterFactoryVideoTransfer.Default.ReadStatus(verified.Manifest,ct);
            if(status is null||status.State!="SOURCE_HELD")return Conflict(new{error="Factory must confirm exact SOURCE_HELD state before render authorization."});
            var paymentAfterSource=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(verified.PaymentReceipt,ct);
            if(!paymentAfterSource.Verified)return Conflict(new{error="Current settled payment readback changed during source custody verification."});
            var sourceHash=ControlledAiService.Hash(sourceReceipt.Value.GetRawText());
            var authorization=StarterVideoRenderAuthorization.Build(verified.Manifest,sourceHash,
                verified.PaymentReceiptSha256,User.FindFirst("sub")!.Value,DateTimeOffset.UtcNow);
            // Stored compactly (treatment by SHA-256 reference); the canonical form and digest are unchanged.
            var detail=StarterVideoRenderAuthorization.StoredDetail(authorization);
            if(detail is null)return Conflict(new{error="Render authorization does not fit the audit record; nothing was stored."});
            var id=authorization.AuthorizationId;
            await using var tx2=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var reverified=await VerifyOrder(request,ct);
            if(reverified is null||reverified.Value.PaymentReceiptSha256!=verified.PaymentReceiptSha256
                ||!AdvertiserOperatorReviewController.FreshPaymentEvidence(paymentAfterSource,DateTimeOffset.UtcNow))
                return Conflict(new{error="Order/payment evidence changed or expired before authorization record."});
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null){
                var existing=StarterVideoRenderAuthorization.ParseStored(prior.Detail);
                if(existing is null||!StarterVideoRenderAuthorization.Matches(prior,reverified.Value.Accepted.AdvertiserId,
                    request.WorkspaceId,existing)||existing.ManifestSha256!=request.ManifestSha256
                    ||existing.SourceCustodyReceiptSha256!=sourceHash||existing.PaymentReceiptSha256!=verified.PaymentReceiptSha256)
                    return Conflict(new{error="A different one-render authorization already exists for this manifest round."});
                authorization=existing;detail=prior.Detail;
            }else{
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=reverified.Value.Accepted.AdvertiserId,
                    WorkspaceId=request.WorkspaceId,Action=StarterVideoRenderAuthorization.Action,ActorType="OWNER_ADMIN",
                    ActorLabel=authorization.AuthorizedBy,Outcome="AUTHORIZED_ONE_RENDER",Detail=detail,OccurredAt=DateTime.UtcNow});
                await db.SaveChangesAsync(ct);
            }
            await tx2.CommitAsync(ct);
            return Ok(new{authorization,authorizationSha256=StarterVideoRenderAuthorization.Digest(authorization),
                status="AUTHORIZED_ONE_RENDER",renderDispatched=false,renderAuthorized=true,dispatchAuthorized=false,
                paymentAuthorized=false,release="HELD",delivery="NOT_SENT",costBasis=StarterVideoRenderAuthorization.CostBasis,
                maxIncrementalProviderCostUsd=0m});
        }catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    [HttpPost("render-dispatch")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Dispatch([FromBody] StarterVideoRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!OwnerAdmin())return StatusCode(403);
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested||!auth.StarterArtworkDeliveryRequested)
            return StatusCode(403);
        if(!ValidRequest(request,true))return BadRequest();
        try{
            StarterVideoRenderAuthorization.Authorization authorization;
            (StarterServiceOffer.Accepted Accepted,ControlledAiRun Run,StarterVideoManifest.Manifest Manifest,StarterStripeReceipt PaymentReceipt,string PaymentReceiptSha256) verified;
            await using(var tx=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct)){
                var current=await VerifyOrder(request,ct);
                if(current is null)return Conflict(new{error="Exact accepted order and current payment evidence required."});
                verified=current.Value;
                var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==request.AuthorizationId,ct);
                var parsed=row is null?null:StarterVideoRenderAuthorization.ParseStored(row.Detail);
                if(row is null||parsed is null||!StarterVideoRenderAuthorization.Matches(row,verified.Accepted.AdvertiserId,
                    request.WorkspaceId,parsed)||parsed.ManifestSha256!=request.ManifestSha256
                    ||StarterVideoRenderAuthorization.Digest(parsed)!=request.AuthorizationSha256
                    ||parsed.SourceRunId!=request.SourceRunId||parsed.SourceArtworkSha256!=request.SourceArtworkSha256
                    ||parsed.AuthorizedBy!=User.FindFirst("sub")?.Value
                    ||parsed.PaymentReceiptSha256!=verified.PaymentReceiptSha256)
                    return Conflict(new{error="Current immutable owner render authorization required."});
                authorization=parsed;
                await tx.CommitAsync(ct);
            }
            var payment=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(verified.PaymentReceipt,ct);
            if(!payment.Verified)return Conflict(new{error="Current settled payment readback required before render dispatch."});
            var sourceReceipt=await StarterFactoryVideoTransfer.Default.Admit(verified.Manifest,verified.Run.OutputImage??[],ct);
            if(sourceReceipt is null)return StatusCode(503,new{error="Factory source custody could not be reconfirmed."});
            if(ControlledAiService.Hash(sourceReceipt.Value.GetRawText())!=authorization.SourceCustodyReceiptSha256)
                return Conflict(new{error="Factory source custody receipt differs from the owner authorization."});
            var status=await StarterFactoryVideoTransfer.Default.ReadStatus(verified.Manifest,ct);
            if(status is null)return StatusCode(503,new{error="Factory status unavailable; no render request sent."});
            var paymentAfterSource=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(verified.PaymentReceipt,ct);
            if(!paymentAfterSource.Verified)return Conflict(new{error="Current settled payment readback changed during source custody verification."});
            if(status.State is "RENDER_QUEUED" or "RENDERED" or "RENDER_FAILED")
                return Ok(new{status,renderRequestSent=false,automaticRetry=false,delivery="NOT_SENT",release="HELD"});
            if(status.State!="SOURCE_HELD")return Conflict(new{error="Factory is not in SOURCE_HELD state."});
            // External custody calls may take time. Revalidate the entire order and the
            // immutable one-render authorization after them, before any dispatch.
            await using(var finalSnapshot=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct)){
                var current=await VerifyOrder(request,ct);
                var stored=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==request.AuthorizationId,ct);
                var parsed=stored is null?null:StarterVideoRenderAuthorization.ParseStored(stored.Detail);
                if(current is null||current.Value.PaymentReceiptSha256!=verified.PaymentReceiptSha256
                    ||stored is null||parsed is null||!StarterVideoRenderAuthorization.Matches(stored,current.Value.Accepted.AdvertiserId,request.WorkspaceId,parsed)
                    ||StarterVideoRenderAuthorization.Digest(parsed)!=request.AuthorizationSha256
                    ||parsed.AuthorizedBy!=User.FindFirst("sub")?.Value
                    ||!AdvertiserOperatorReviewController.FreshPaymentEvidence(paymentAfterSource,DateTimeOffset.UtcNow))
                    return Conflict(new{error="Order, consent, render authorization or current payment evidence changed before dispatch."});
                await finalSnapshot.CommitAsync(ct);
            }
            if(!AdvertiserOperatorReviewController.FreshPaymentEvidence(paymentAfterSource,DateTimeOffset.UtcNow))
                return Conflict(new{error="Current payment evidence expired before dispatch."});
            var render=await StarterFactoryVideoTransfer.Default.Render(authorization,ct);
            if(render is null)return StatusCode(503,new{authorizationId=authorization.AuthorizationId,
                authorizationSha256=StarterVideoRenderAuthorization.Digest(authorization),
                renderRequestSent="UNKNOWN_OR_NOT_ACCEPTED",automaticRetry=false,
                nextAction="Read Factory status before any further action."});
            return Ok(new{authorizationId=authorization.AuthorizationId,authorizationSha256=StarterVideoRenderAuthorization.Digest(authorization),
                renderReceipt=render,renderRequestSent=true,automaticRetry=false,release="HELD",delivery="NOT_SENT",
                dispatchAuthorized=false,paymentAuthorized=false});
        }catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    // AGM-019-T10: record a terminal Factory render failure as a durable held review.
    // Never retries, never issues a new manifest or authorization; recovery eligibility is a
    // proposal for an owner decision only. Replays return the same record.
    [HttpPost("render-exception")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> RecordException([FromBody] StarterVideoRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!OwnerAdmin())return StatusCode(403);
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested||!auth.StarterArtworkDeliveryRequested)
            return StatusCode(403);
        if(!ValidRequest(request,true))return BadRequest();
        var subject=User.FindFirst("sub")?.Value;
        if(string.IsNullOrWhiteSpace(subject)||subject.Length>128)return StatusCode(403);
        try{
            StarterVideoRenderAuthorization.Authorization authorization;
            StarterVideoManifest.Manifest manifest;
            await using(var tx=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct)){
                var current=await VerifyOrder(request,ct);
                if(current is null)return Conflict(new{error="Exact accepted order and recorded payment evidence required."});
                var parsed=await RecordedAuthorization(request,current.Value.Accepted.AdvertiserId,ct);
                if(parsed is null)return Conflict(new{error="Current immutable owner render authorization required."});
                authorization=parsed;manifest=current.Value.Manifest;
                await tx.CommitAsync(ct);
            }
            var status=await StarterFactoryVideoTransfer.Default.ReadStatus(manifest,ct);
            if(status is null)return StatusCode(503,new{error="Factory status unavailable; nothing recorded."});
            if(status.State!="RENDER_FAILED")return Conflict(new{error="Factory does not report a terminal render failure.",state=status.State});
            var lookup=await StarterFactoryVideoTransfer.Default.ReadFailure(authorization,ct);
            if(lookup is null)return StatusCode(503,new{error="Factory failure classification unavailable or not bound to this order; nothing recorded."});
            // The failure receipt must agree with the status just read.
            if(lookup.State!=status.State||lookup.Failure is null)
                return Conflict(new{error="Factory failure lookup does not agree with its status; nothing recorded.",state=lookup.State});
            var record=StarterRenderException.Build(authorization,lookup.Failure,subject,DateTimeOffset.UtcNow);
            var detail=StarterRenderException.Canonical(record);
            if(detail is null)return Conflict(new{error="Exception record invalid; nothing recorded."});
            await using var write=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var reverified=await VerifyOrder(request,ct);
            if(reverified is null||await RecordedAuthorization(request,reverified.Value.Accepted.AdvertiserId,ct) is null)
                return Conflict(new{error="Order or render authorization changed; nothing recorded."});
            var id=StarterRenderException.Id(authorization.AuthorizationId);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            var existing=prior is null?null:StarterRenderException.Read(prior,reverified.Value.Accepted.AdvertiserId,request.WorkspaceId);
            var decision=StarterRenderException.Decide(prior is not null,existing,record);
            if(decision==StarterRenderException.ReplayDecision.Conflict)
                return Conflict(new{error="A different render exception is already recorded for this authorization."});
            if(decision==StarterRenderException.ReplayDecision.Replay){
                record=existing!;
            }else{
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=reverified.Value.Accepted.AdvertiserId,
                    WorkspaceId=request.WorkspaceId,Action=StarterRenderException.Action,ActorType="OWNER_ADMIN",ActorLabel=subject,
                    Outcome=StarterRenderException.Outcome,Detail=detail,OccurredAt=DateTime.UtcNow});
                await db.SaveChangesAsync(ct);
            }
            await write.CommitAsync(ct);
            return Ok(new{exception=record,status=StarterRenderException.Outcome,recoveryAuthorized=false,automaticRetry=false,
                renderRequestSent=false,release="HELD",delivery="NOT_SENT",
                nextAction=record.HeldReviewEligible
                    ?"Held review open. Any recovery needs a separate owner decision; nothing was retried."
                    :"Staff review required; this failure class is not eligible for a recovery proposal."});
        }catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    private async Task<StarterVideoRenderAuthorization.Authorization?> RecordedAuthorization(StarterVideoRequest request,Guid advertiserId,CancellationToken ct)
    {
        var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==request.AuthorizationId,ct);
        var parsed=row is null?null:StarterVideoRenderAuthorization.ParseStored(row.Detail);
        return row is not null&&parsed is not null&&StarterVideoRenderAuthorization.Matches(row,advertiserId,request.WorkspaceId,parsed)
            &&parsed.ManifestSha256==request.ManifestSha256&&StarterVideoRenderAuthorization.Digest(parsed)==request.AuthorizationSha256
            &&parsed.SourceRunId==request.SourceRunId&&parsed.SourceArtworkSha256==request.SourceArtworkSha256?parsed:null;
    }
}
