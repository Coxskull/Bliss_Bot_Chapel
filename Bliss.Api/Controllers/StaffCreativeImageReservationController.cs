using System.Data;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.WeddingPlanner;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/internal/creative-image-reservation")]
public sealed class StaffCreativeImageReservationController(BlissDbContext db, BlissAuthenticationOptions auth,
    WeddingPlannerService planner, ControlledAiService ai) : ControllerBase
{
    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Reserve([FromBody] StaffImageReservationRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!auth.StaffCreativePreparationRequested || !auth.AdvertiserCreativeProviderConsentRequested
            || !StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        if(request.Action is "PREPARE_STARTER_VIDEO" or "ADMIT_STARTER_VIDEO_SOURCE" or "READ_STARTER_VIDEO_STATUS" or "PREVIEW_STARTER_VIDEO")return await PrepareVideo(request,ct);
        if(request.VideoPreparation is not null||request.VideoManifestSha256 is not null||request.VideoSourceTransferApproved)return BadRequest();
        if(request.CorrectionPlanSha256 is not null&&request.Action!="RESERVE_PAID_STARTER_RETRY")return BadRequest();
        if(request.Action=="RECONCILE_PAID_ARTWORK_COST")return await ReconcileCost(request,ct);
        if(request.CostEvidence is not null)return BadRequest();
        if(request.Action is "PREVIEW_PAID_ARTWORK" or "RECORD_PAID_ARTWORK_QA")return await ReviewOutput(request,ct);
        if(request.RunId.HasValue||request.ArtworkSha256 is not null||request.ArtworkReview is not null)return BadRequest();
        if (request.CampaignId == Guid.Empty || request.WorkspaceId == Guid.Empty || request.BriefId == Guid.Empty
            || request.BriefSha256 is not { Length: 64 } || request.Action is not ("REVIEW" or "RESERVE" or "REVIEW_PAID_STARTER" or "RESERVE_PAID_STARTER" or "RESERVE_PAID_STARTER_RETRY")
            || (request.Action == "RESERVE" && (request.ConsentReceiptId is null || request.ConsentReceiptId == Guid.Empty
                || !request.OperatorBudgetApproved))) return BadRequest();
        if (request.Action is "REVIEW_PAID_STARTER" or "RESERVE_PAID_STARTER" or "RESERVE_PAID_STARTER_RETRY")
            return await ReviewPaidStarter(request, ct);
        if (request.OfferId.HasValue || request.ReconciliationId.HasValue || request.OutputId is not null || request.CompleteIntakeReviewed)
            return BadRequest(new { error = "Paid Starter references require the dedicated read-only review action." });
        var grant = await CampaignImageAuthorization.Current(db, request.WorkspaceId, request.BriefId, ct);
        if (grant is null || grant.CampaignId != request.CampaignId || grant.CampaignDigest != request.BriefSha256)
            return Conflict(new { error = "Current campaign recipe and active advertiser provider consent required." });
        if (request.Action == "RESERVE" && request.ConsentReceiptId != grant.ReceiptId)
            return Conflict(new { error = "Consent changed. Review the current grant before reserving." });
        var subject = User.FindFirst("sub")!.Value;
        var key = CampaignImageAuthorization.RunKey(request.BriefId);
        var existing = await db.ControlledAiRuns.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == request.WorkspaceId
            && x.IdempotencyKey == key, ct);
        if (existing is not null)
        {
            if (existing.Kind != "IMAGE" || existing.BriefId != request.BriefId
                || CampaignImageAuthorization.ProviderInput(existing.InputSnapshotJson, grant) is null)
                return Conflict(new { error = "A prior image reservation is bound to a different receipt; no additional run can be reserved." });
            return Ok(Receipt(existing.Id, existing.WorkspaceId, request.BriefId, existing.InputSha256, existing.ReservedUsd, existing.Status, grant.ReceiptId));
        }
        if (request.Action == "REVIEW")
            return Ok(new { campaignId = request.CampaignId, consentReceiptId = grant.ReceiptId,
                imagePilotConfigured = ai.RestrictedCampaignBriefAllowed(request.BriefId), readiness = await ai.Readiness(ct),
                dispatchAuthorized = false, release = "HELD", delivery = "NOT_SENT" });
        if (request.ConsentReceiptId != grant.ReceiptId || !ai.RestrictedCampaignBriefAllowed(request.BriefId))
            return Conflict(new { error = "Consent changed or exact pilot configuration unavailable." });
        try
        {
            var workspace = await planner.GetWorkspaceAsync(request.WorkspaceId, true, null, "OPERATOR", subject,
                RequestCorrelation.Resolve(HttpContext), ct);
            var result = await ai.Submit(workspace, new SubmitAiRun("IMAGE", null, request.BriefId, null, "", key, true),
                "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct, grant.ReceiptId, VerifiedPrincipal.From(auth, User));
            return StatusCode(result.Replay ? 200 : 202, Receipt(result.Run.Id, result.Run.WorkspaceId, request.BriefId,
                result.Run.InputSha256, result.Run.ReservedUsd, result.Run.Status, grant.ReceiptId));
        }
        catch (AiQuotaException) { return StatusCode(429, new { error = "Pilot budget or billing reconciliation prevents reservation." }); }
        catch (WeddingPlannerNotFoundException) { return NotFound(); }
        catch (WeddingPlannerForbiddenException) { return StatusCode(403); }
        catch (WeddingPlannerConflictException) { return Conflict(new { error = "Campaign or reservation changed. Review before retry." }); }
        catch (InvalidOperationException) { return Conflict(new { error = "Image reservation prerequisites not satisfied." }); }
    }
    // Read-only server binding for the future paid-order Sunburst lane. The existing
    // historical webhook receipt is NOT a current Stripe or provider budget check.
    public static bool ValidPaidStarterReview(StaffImageReservationRequest request) =>
        request.Action == "REVIEW_PAID_STARTER" && request.OfferId is Guid offer && offer != Guid.Empty
        && request.ReconciliationId is Guid payment && payment != Guid.Empty
        && request.OutputId is ("static_or_carousel_creative_1" or "static_or_carousel_creative_2")
        && request.ConsentReceiptId is Guid receipt && receipt != Guid.Empty && !request.OperatorBudgetApproved && !request.CompleteIntakeReviewed;

    public static bool ValidPaidStarterReservation(StaffImageReservationRequest request) =>
        request.Action == "RESERVE_PAID_STARTER" && request.OperatorBudgetApproved && request.CompleteIntakeReviewed
        && ValidPaidStarterReview(request with {Action="REVIEW_PAID_STARTER",OperatorBudgetApproved=false,CompleteIntakeReviewed=false});

    public static bool ValidPaidStarterRetry(StaffImageReservationRequest request) =>
        request.Action == "RESERVE_PAID_STARTER_RETRY" && CreatorCompensationProposal.ValidDocumentHash(request.CorrectionPlanSha256)
        && ValidPaidStarterReservation(request with {Action="RESERVE_PAID_STARTER",CorrectionPlanSha256=null});

    public static string PaidStarterPreparationKey(Guid offer, Guid reconciliation, string output) =>
        ControlledAiService.Hash($"starter-paid-artwork-preparation/v1\\n{offer:N}\\n{reconciliation:N}\\n{output}\\n0");

    private async Task<IActionResult> ReviewPaidStarter(StaffImageReservationRequest request, CancellationToken ct)
    {
        if (!auth.StarterServiceOfferRequested || !auth.StarterPaymentReconciliationRequested) return StatusCode(403);
        var retry=request.Action=="RESERVE_PAID_STARTER_RETRY";
        var reserve=retry||request.Action=="RESERVE_PAID_STARTER";
        if (retry ? !ValidPaidStarterRetry(request) : reserve ? !ValidPaidStarterReservation(request) : !ValidPaidStarterReview(request)) return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var grant = await CampaignImageAuthorization.Current(db, request.WorkspaceId, request.BriefId, ct, request.OfferId);
            if (grant is null || grant.CampaignId != request.CampaignId || grant.CampaignDigest != request.BriefSha256
                || grant.ReceiptId != request.ConsentReceiptId)
                return Conflict(new { error = "Current recipe and exact active provider consent required." });
            var accepted = await StarterServiceOffer.CurrentAccepted(db, request.CampaignId, request.OfferId!.Value, ct);
            if (accepted is null || accepted.WorkspaceId != request.WorkspaceId)
                return Conflict(new { error = "Current accepted Starter order required in this workspace." });
            var offer = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x => x.Id == accepted.VersionId, ct);
            var terms = StarterServiceOffer.Parse(offer.Detail);
            if (terms is null || StarterServiceOffer.Package(terms) is null || terms.CampaignDigest != grant.CampaignDigest)
                return Conflict(new { error = "Current versioned package and exact accepted brief required." });
            var progress = await StarterServiceOffer.OrderProgressReference(db, accepted, request.CampaignId, ct);
            if (progress.ReconciliationId != request.ReconciliationId)
                return Conflict(new { error = "Matching signed payment reconciliation required." });
            var reconciliation = await StarterArtworkDelivery.Reconciliation(db, accepted.AdvertiserId, accepted.WorkspaceId,
                request.CampaignId, request.ReconciliationId!.Value, ct);
            if (reconciliation is null || string.IsNullOrWhiteSpace(reconciliation.RequestId))
                return Conflict(new { error = "Matching signed payment reconciliation required." });
            var signedReceipt = await StarterArtworkDelivery.FindSignedReceipt(db, reconciliation.RequestId, ct);
            if (signedReceipt is null || !StarterArtworkDelivery.MatchesSignedReceipt(reconciliation, accepted.VersionId, request.CampaignId, signedReceipt))
                return Conflict(new { error = "Matching signed payment reconciliation required." });
            // Any prior package or revision evidence is held for separate review, even if malformed.
            var originalId = StarterPackageEvidence.Id(accepted.VersionId);
            var revisionId = StarterPackageEvidence.RevisionId(accepted.VersionId);
            var revisedId = StarterPackageEvidence.RevisedId(accepted.VersionId);
            if (await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x => x.Id == originalId || x.Id == revisionId || x.Id == revisedId, ct))
                return Conflict(new { error = "Prior package or revision evidence exists; review existing outputs instead." });
            var runKey = CampaignImageAuthorization.RunKey(request.BriefId);
            if (await db.ControlledAiRuns.AsNoTracking().AnyAsync(x => x.WorkspaceId == request.WorkspaceId && x.IdempotencyKey == runKey, ct))
                return Conflict(new { error = "Existing image run requires duplicate review; no new preparation." });
            var payerMatchRecorded=await StarterPayerEvidence.Recorded(db,accepted,request.ReconciliationId!.Value,signedReceipt,ct);
            await tx.CommitAsync(ct);await tx.DisposeAsync();
            // Never keep a database transaction open across remote network reads.
            // This is a point-in-time readback, not a durable dispatch grant.
            var payment = await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(signedReceipt, ct);
            if(reserve)
            {
                if(!payment.Verified||!payerMatchRecorded)return Conflict(new {error="Current settled payment and recorded accepting-customer email match required."});
                // A paid reservation is not a dispatch grant. Recheck every local
                // order binding inside the same transaction as the existing ledger.
                await using var reserveTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                var currentGrant=await CampaignImageAuthorization.Current(db,request.WorkspaceId,request.BriefId,ct,request.OfferId);
                var currentOrder=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,accepted.VersionId,ct);
                if(currentGrant!=grant||currentOrder!=accepted)return Conflict(new{error="Current order or consent changed."});
                var currentProgress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
                var currentReceipt=await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId!,ct);
                if(currentProgress.ReconciliationId!=request.ReconciliationId||currentReceipt!=signedReceipt
                    ||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,request.ReconciliationId!.Value,ct) is null
                    ||!await StarterPayerEvidence.Recorded(db,accepted,request.ReconciliationId.Value,signedReceipt,ct)
                    ||await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x=>x.Id==originalId||x.Id==revisionId||x.Id==revisedId,ct)
                    ||await db.ControlledAiRuns.AsNoTracking().AnyAsync(x=>x.WorkspaceId==request.WorkspaceId&&x.IdempotencyKey==runKey,ct))
                    return Conflict(new{error="Current reconciliation or production state changed."});
                var options=HttpContext.RequestServices.GetRequiredService<BlissRuntimeOptions>().ControlledAi;
                var subject=User.FindFirst("sub")!.Value;
                if(retry){
                    // Task 5: one correction retry, only for a rejected original whose recorded QA yields the exact held plan the
                    // operator approved; same brief and recipe; separate key; the original run and QA stay immutable.
                    var original=await PaidStarterArtworkReview.Find(db,accepted,request.CampaignId,request.ReconciliationId.Value,request.OutputId!,ct);
                    var ob=original is null?null:PaidStarterExecution.Parse(original);
                    if(original is null||ob is null||ob.RevisionRound!=0||ob.BriefId!=request.BriefId||!PaidStarterArtworkReview.ValidArtwork(original)
                        ||ob.CampaignDigest!=grant.CampaignDigest||ob.RecipeDigest!=grant.RecipeDigest)
                        return Conflict(new{error="Exact generated original with the same approved recipe required."});
                    var plan=await PaidStarterArtworkReview.CurrentPlan(db,accepted,original,ct);
                    if(plan is null||PaidStarterCorrectionPlan.Sha256(plan)!=request.CorrectionPlanSha256)
                        return Conflict(new{error="Exact held correction plan from the recorded rejection required."});
                    var again=await PaidStarterReservation.ReserveRetry(db,options,accepted,grant,original,plan,subject,ct);
                    await reserveTx.CommitAsync(ct);
                    return StatusCode(again.Replay?200:202,new{runId=again.Run.Id,retryOfRunId=original.Id,outputId=request.OutputId,revisionRound=1,
                        correctionPlanSha256=request.CorrectionPlanSha256,reservationKey=again.Run.IdempotencyKey,reservedUsd=again.Run.ReservedUsd,
                        status=again.Run.Status,budgetReserved=true,providerCalls=0,dispatchAuthorized=false,release="HELD",delivery="NOT_SENT"});
                }
                var reserved=await PaidStarterReservation.Reserve(db,options,accepted,grant,request.BriefId,request.ReconciliationId.Value,request.OutputId!,subject,ct);
                await reserveTx.CommitAsync(ct);
                return StatusCode(reserved.Replay?200:202,new{runId=reserved.Run.Id,outputId=request.OutputId,revisionRound=0,
                    reservationKey=reserved.Run.IdempotencyKey,reservedUsd=reserved.Run.ReservedUsd,status=reserved.Run.Status,
                    budgetReserved=true,staffIntakeReviewed=true,completeIntakeIndependentlyVerified=false,providerEligibilityVerified=false,
                    dispatchAuthorized=false,release="HELD",delivery="NOT_SENT"});
            }
            return Ok(new { campaignId = request.CampaignId, offerId = accepted.VersionId, workspaceId = accepted.WorkspaceId,
                briefId = request.BriefId, briefSha256 = grant.CampaignDigest, recipeSha256 = grant.RecipeDigest,
                consentReceiptId = grant.ReceiptId, reconciliationId = request.ReconciliationId,
                outputId = request.OutputId, revisionRound = 0,
                preparationKey = PaidStarterPreparationKey(accepted.VersionId, request.ReconciliationId.Value, request.OutputId!),
                model = AdvertiserCampaignDraftsController.PaidStarterConsentModel, quality = AdvertiserCampaignDraftsController.PaidStarterConsentQuality, execution = AdvertiserCampaignDraftsController.PaidStarterConsentExecution,
                status = "CURRENT_ORDER_AND_SIGNED_RECEIPT_BOUND",
                currentStripeStatusVerified = payment.Verified, currentStripeStatus = payment.Status,
                stripeVerifiedAt = payment.VerifiedAt, payerEmailMatchRecorded = payerMatchRecorded,
                currentPayerIdentityVerified = false,
                completeIntakeIndependentlyVerified = false,
                budgetReserved = false, providerEligibilityVerified = false,
                dispatchAuthorized = false, release = "HELD", delivery = "NOT_SENT" });
        }
        catch (AiQuotaException) { return StatusCode(429,new{error="Configured reservation capacity unavailable."}); }
        catch (WeddingPlannerConflictException) { return Conflict(new{error="Existing reservation differs; no new reservation."}); }
        catch (DbUpdateException) { return Conflict(new{error="Reservation changed concurrently; refresh the exact order."}); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    private async Task<IActionResult> PrepareVideo(StaffImageReservationRequest request,CancellationToken ct)
    {
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested)return StatusCode(403);
        if(request.CampaignId==Guid.Empty||request.WorkspaceId==Guid.Empty||request.BriefId==Guid.Empty
            ||request.OfferId is not Guid offer||offer==Guid.Empty||request.ReconciliationId is not Guid rec||rec==Guid.Empty
            ||request.RunId is not Guid runId||runId==Guid.Empty||request.ArtworkSha256 is not {Length:64}
            ||request.OutputId is not ("static_or_carousel_creative_1" or "static_or_carousel_creative_2")
            ||request.OperatorBudgetApproved||request.CompleteIntakeReviewed||request.ArtworkReview is not null||request.CostEvidence is not null
            ||request.VideoPreparation is null||!request.VideoPreparation.ReviewedAgainstApprovedBrief
            ||!StarterVideoManifest.ValidSpec(request.VideoPreparation.Spec))return BadRequest();
        var admit=request.Action=="ADMIT_STARTER_VIDEO_SOURCE";
        if(admit!=request.VideoSourceTransferApproved||request.Action!="PREPARE_STARTER_VIDEO"&&!CreatorCompensationProposal.ValidDocumentHash(request.VideoManifestSha256)
            ||request.Action=="PREPARE_STARTER_VIDEO"&&request.VideoManifestSha256 is not null)return BadRequest();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,offer,ct);
            if(accepted is null||accepted.WorkspaceId!=request.WorkspaceId)return Conflict();
            var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
            var reconciliation=await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,rec,ct);
            if(progress.ReconciliationId!=rec||reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId))return Conflict();
            var receipt=await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
            if(receipt is null||!await StarterPayerEvidence.Recorded(db,accepted,rec,receipt,ct))return Conflict();
            var run=await PaidStarterArtworkReview.FindRun(db,accepted,request.CampaignId,rec,request.OutputId,runId,ct);
            var binding=run is null?null:PaidStarterExecution.Parse(run);
            if(run is null||binding is null||run.Id!=runId||run.OutputSha256!=request.ArtworkSha256
                ||binding.BriefId!=request.BriefId||binding.CampaignDigest!=request.BriefSha256
                ||!await PaidStarterArtworkReview.Passed(db,accepted,run,ct))return Conflict(new{error="Exact approved original artwork required."});
            var grant=await CampaignImageAuthorization.Current(db,accepted.WorkspaceId,binding.BriefId,ct,offer);
            if(grant is null||grant.CampaignDigest!=binding.CampaignDigest||grant.RecipeDigest!=binding.RecipeDigest
                ||grant.ReceiptId!=binding.ConsentReceiptId)return Conflict(new{error="Current approved recipe and consent required."});
            var packageId=StarterPackageEvidence.Id(offer);var revisionId=StarterPackageEvidence.RevisionId(offer);
            if(await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x=>x.Id==packageId||x.Id==revisionId,ct))
                return Conflict(new{error="Original package already recorded; revised video requires separate revision binding."});
            var manifest=StarterVideoManifest.Build(accepted,run,request.VideoPreparation);
            if(manifest is null)return Conflict();
            var serialized=StarterVideoManifest.Serialize(manifest);
            var manifestHash=ControlledAiService.Hash(serialized);
            if(request.Action!="PREPARE_STARTER_VIDEO"&&request.VideoManifestSha256!=manifestHash)return Conflict(new{error="Current exact video manifest changed."});
            await tx.CommitAsync(ct);await tx.DisposeAsync();
            if(request.Action!="PREPARE_STARTER_VIDEO"){
                if(admit){
                    var payment=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(receipt,ct);
                    if(!payment.Verified)return Conflict(new{error="Current payment verification required before private source transfer."});
                    var stored=await StarterFactoryVideoTransfer.Default.Admit(manifest,run.OutputImage!,ct);
                    return stored is null?StatusCode(503,new{error="Factory source custody unconfirmed; no render authorized."}):Ok(stored.Value);
                }
                var status=await StarterFactoryVideoTransfer.Default.ReadStatus(manifest,ct);
                if(status is null)return StatusCode(503,new{error="Exact Factory video status unconfirmed."});
                if(request.Action=="READ_STARTER_VIDEO_STATUS")return Ok(status);
                var video=await StarterFactoryVideoTransfer.Default.ReadVideo(manifest,status,ct);
                if(video is null)return Conflict(new{error="Exact verified MP4 unavailable."});
                Response.Headers["X-Content-Type-Options"]="nosniff";Response.Headers.CacheControl="private, no-store";
                return File(video,"video/mp4");
            }
            return Ok(new{manifest,manifestSha256=manifestHash,canonicalManifest=serialized,
                maxVideoBytes=StarterVideoManifest.MaxVideoBytes,sourceBytesTransferred=false,
                currentStripeStatusVerified=false,renderAuthorized=false,dispatchAuthorized=false,delivery="NOT_SENT"});
        }catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    private async Task<IActionResult> ReconcileCost(StaffImageReservationRequest request,CancellationToken ct)
    {
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested)return StatusCode(403);
        if(request.CampaignId==Guid.Empty||request.WorkspaceId==Guid.Empty||request.BriefId==Guid.Empty
            ||request.OfferId is not Guid offer||offer==Guid.Empty||request.ReconciliationId is not Guid rec||rec==Guid.Empty
            ||request.RunId is not Guid runId||runId==Guid.Empty||request.CostEvidence is null
            ||request.OutputId is not ("static_or_carousel_creative_1" or "static_or_carousel_creative_2")
            ||request.OperatorBudgetApproved||request.CompleteIntakeReviewed||request.ArtworkReview is not null)return BadRequest();
        var subject=User.FindFirst("sub")?.Value;if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,offer,ct);
            if(accepted is null||accepted.WorkspaceId!=request.WorkspaceId)return Conflict();
            var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
            if(progress.ReconciliationId!=rec||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,rec,ct) is null)return Conflict();
            var run=await db.ControlledAiRuns.SingleOrDefaultAsync(x=>x.Id==runId&&x.WorkspaceId==accepted.WorkspaceId,ct);
            var binding=run is null?null:PaidStarterExecution.Parse(run);
            if(run is null||binding is null||binding.OfferId!=offer||binding.ReconciliationId!=rec||binding.CampaignId!=request.CampaignId
                ||binding.BriefId!=request.BriefId||binding.CampaignDigest!=request.BriefSha256||binding.OutputId!=request.OutputId)return Conflict();
            var input=request.CostEvidence;var detail=PaidStarterCostReconciliation.Detail(run,input);
            if(detail is null)return Conflict(new{error="Exact terminal provider request and reviewed billing evidence required; unknown cost is not zero."});
            if(await db.ControlledAiRuns.AsNoTracking().AnyAsync(x=>x.Id!=run.Id&&x.Provider==run.Provider&&x.ProviderRequestId==run.ProviderRequestId,ct))
                return Conflict(new{error="Provider request is already bound to a different run."});
            var id=PaidStarterCostReconciliation.Id(run.Id);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null){
                if(!PaidStarterCostReconciliation.Matches(prior,accepted,run,input))return Conflict(new{error="Immutable reconciliation differs; use financial adjustment."});
            }else{
                if(run.ActualUsd is not null||run.CostStatus!="UNRECORDED")return Conflict();
                run.ActualUsd=input.ActualUsd;run.CostStatus=PaidStarterCostReconciliation.Status(input.ActualUsd!.Value,run.ReservedUsd);
                db.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=accepted.AdvertiserId,WorkspaceId=accepted.WorkspaceId,
                    Action=PaidStarterCostReconciliation.Action,ActorType="OPERATOR",ActorLabel=subject,
                    Outcome=run.CostStatus,Detail=detail,OccurredAt=DateTime.UtcNow});
                db.Add(new ControlledAiEvent{Id=Guid.NewGuid(),RunId=run.Id,Action=PaidStarterCostReconciliation.Action,ActorLabel=subject,CreatedAt=DateTime.UtcNow});
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new{runId=run.Id,reconciliationEvidenceId=id,outputId=binding.OutputId,reservedUsd=run.ReservedUsd,actualUsd=run.ActualUsd,
                costStatus=run.CostStatus,providerReported=false,operatorReviewedExternalEvidence=true,reservationReleased=false,
                dispatchAuthorized=false,release="HELD",delivery="NOT_SENT"});
        }catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    private async Task<IActionResult> ReviewOutput(StaffImageReservationRequest request,CancellationToken ct)
    {
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested)return StatusCode(403);
        if(request.CampaignId==Guid.Empty||request.WorkspaceId==Guid.Empty||request.BriefId==Guid.Empty
            ||request.OfferId is not Guid offer||offer==Guid.Empty||request.ReconciliationId is not Guid rec||rec==Guid.Empty
            ||request.RunId is not Guid runId||runId==Guid.Empty||request.ArtworkSha256 is not {Length:64}
            ||request.OutputId is not ("static_or_carousel_creative_1" or "static_or_carousel_creative_2")
            ||request.OperatorBudgetApproved||request.CompleteIntakeReviewed
            ||(request.Action=="RECORD_PAID_ARTWORK_QA"?!PaidStarterArtworkReview.ValidForRecording(request.ArtworkReview):request.ArtworkReview is not null))return BadRequest();
        var subject=User.FindFirst("sub")?.Value;if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,offer,ct);
            if(accepted is null||accepted.WorkspaceId!=request.WorkspaceId)return Conflict();
            var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
            if(progress.ReconciliationId!=rec||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,rec,ct) is null)return Conflict();
            var run=await PaidStarterArtworkReview.FindRun(db,accepted,request.CampaignId,rec,request.OutputId,runId,ct);
            var binding=run is null?null:PaidStarterExecution.Parse(run);
            if(run is null||binding is null||run.Id!=runId||binding.BriefId!=request.BriefId||binding.CampaignDigest!=request.BriefSha256
                ||run.OutputSha256!=request.ArtworkSha256||!PaidStarterArtworkReview.ValidArtwork(run))return Conflict(new{error="Exact generated artwork unavailable."});
            if(request.Action=="PREVIEW_PAID_ARTWORK"){
                await tx.CommitAsync(ct);Response.Headers["X-Content-Type-Options"]="nosniff";return File(run.OutputImage!,"image/png");
            }
            var detail=PaidStarterArtworkReview.Detail(run,request.ArtworkReview);
            if(detail is null)return BadRequest();
            // The audit record holds at most 2000 characters of escaped JSON; refuse clearly instead of failing the insert.
            if(detail.Length>PaidStarterArtworkReview.MaxDetailLength)
                return BadRequest(new{error="Review rationale is too long once encoded; shorten it (accents and quotes count extra)."});
            var id=PaidStarterArtworkReview.Id(run.Id);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null&&(prior.Detail!=detail||PaidStarterArtworkReview.Read(prior,accepted,run) is null))return Conflict(new{error="Immutable output review already recorded."});
            if(prior is null){
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=accepted.AdvertiserId,WorkspaceId=accepted.WorkspaceId,
                    Action=PaidStarterArtworkReview.Action,ActorType="OPERATOR",ActorLabel=subject,Outcome=request.ArtworkReview!.Decision,
                    Detail=detail,OccurredAt=DateTime.UtcNow});await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new{runId=run.Id,outputId=request.OutputId,artworkSha256=run.OutputSha256,reviewId=id,decision=request.ArtworkReview!.Decision,
                release="HELD",delivery="NOT_SENT",dispatchAuthorized=false});
        }catch(DbUpdateException){return Conflict();}catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    private static object Receipt(Guid runId, Guid workspaceId, Guid briefId, string inputSha256, decimal reservedUsd,
        string status, Guid consentReceiptId) => new { runId, workspaceId, briefId, inputSha256, reservedUsd, status,
            consentReceiptId, dispatchAuthorized = false, release = "HELD", delivery = "NOT_SENT" };
}
public sealed record StaffImageReservationRequest(Guid CampaignId, string BriefSha256, Guid WorkspaceId,
    Guid BriefId, string Action, Guid? ConsentReceiptId, bool OperatorBudgetApproved,
    Guid? OfferId = null, Guid? ReconciliationId = null, string? OutputId = null, bool CompleteIntakeReviewed = false, Guid? RunId = null, string? ArtworkSha256 = null, PaidStarterArtworkReview.Judgment? ArtworkReview = null, PaidStarterCostReconciliation.Input? CostEvidence = null, StarterVideoManifest.Request? VideoPreparation = null, string? VideoManifestSha256 = null, bool VideoSourceTransferApproved = false, string? CorrectionPlanSha256 = null);
