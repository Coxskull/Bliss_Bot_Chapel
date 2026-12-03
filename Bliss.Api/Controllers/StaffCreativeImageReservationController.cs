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
using Npgsql;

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
        if(request.Action is "PREPARE_STARTER_VIDEO" or "ADMIT_STARTER_VIDEO_SOURCE" or "READ_STARTER_VIDEO_STATUS" or "PREVIEW_STARTER_VIDEO"
            or "AUTHORIZE_STARTER_VIDEO_RENDER" or "DISPATCH_STARTER_VIDEO_RENDER")return await PrepareVideo(request,ct);
        if(request.VideoPreparation is not null||request.VideoManifestSha256 is not null||request.VideoSourceTransferApproved
            ||request.RenderAuthorizationReviewed||request.RenderAuthorizationId.HasValue||request.RenderAuthorizationSha256 is not null)return BadRequest();
        if(request.Action=="RECONCILE_PAID_ARTWORK_COST")return await ReconcileCost(request,ct);
        if(request.CostEvidence is not null)return BadRequest();
        if(request.Action is "PREVIEW_PAID_ARTWORK" or "RECORD_PAID_ARTWORK_QA")return await ReviewOutput(request,ct);
        if(request.RunId.HasValue||request.ArtworkSha256 is not null||request.ArtworkReview is not null)return BadRequest();
        if (request.CampaignId == Guid.Empty || request.WorkspaceId == Guid.Empty || request.BriefId == Guid.Empty
            || request.BriefSha256 is not { Length: 64 } || request.Action is not ("REVIEW" or "RESERVE" or "REVIEW_PAID_STARTER" or "RESERVE_PAID_STARTER")
            || (request.Action == "RESERVE" && (request.ConsentReceiptId is null || request.ConsentReceiptId == Guid.Empty
                || !request.OperatorBudgetApproved))) return BadRequest();
        if (request.Action is "REVIEW_PAID_STARTER" or "RESERVE_PAID_STARTER")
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
                "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct, grant.ReceiptId);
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

    public static string PaidStarterPreparationKey(Guid offer, Guid reconciliation, string output) =>
        ControlledAiService.Hash($"starter-paid-artwork-preparation/v1\\n{offer:N}\\n{reconciliation:N}\\n{output}\\n0");

    private async Task<IActionResult> ReviewPaidStarter(StaffImageReservationRequest request, CancellationToken ct)
    {
        if (!auth.StarterServiceOfferRequested || !auth.StarterPaymentReconciliationRequested) return StatusCode(403);
        var reserve=request.Action=="RESERVE_PAID_STARTER";
        if (reserve ? !ValidPaidStarterReservation(request) : !ValidPaidStarterReview(request)) return BadRequest();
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

    private bool IsOwnerAdmin()=>StaffCreativeReadinessController.IsStaff(User,auth)
        &&string.Equals(User.FindFirst(auth.RoleClaimType)?.Value,auth.AdminRole,StringComparison.Ordinal);

    // Caller owns the serializable transaction. Re-derive every source, payment,
    // consent and immutable authorization binding after remote readbacks.
    private async Task<bool> VideoEvidenceCurrent(StaffImageReservationRequest request,string manifestHash,
        string? authorizationSha256,CancellationToken ct)
    {
        var offer=request.OfferId!.Value;var rec=request.ReconciliationId!.Value;
        if(await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x=>x.Id==StarterPackageEvidence.Id(offer)
            ||x.Id==StarterPackageEvidence.RevisionId(offer),ct))return false;
        var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,offer,ct);
        if(accepted is null||accepted.WorkspaceId!=request.WorkspaceId)return false;
        var offerRow=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==offer,ct);
        var terms=StarterServiceOffer.Parse(offerRow?.Detail);
        if(terms is null||StarterServiceOffer.Package(terms) is null)return false;
        var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
        var reconciliation=await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,rec,ct);
        var receipt=reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId)
            ?null:await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
        if(progress.ReconciliationId!=rec||receipt is null
            ||!StarterArtworkDelivery.MatchesSignedReceipt(reconciliation!,accepted.VersionId,request.CampaignId,receipt)
            ||!await StarterPayerEvidence.Recorded(db,accepted,rec,receipt,ct))return false;
        var run=await PaidStarterArtworkReview.Find(db,accepted,request.CampaignId,rec,request.OutputId!,ct);
        var binding=run is null?null:PaidStarterExecution.Parse(run);
        if(run is null||binding is null||run.Id!=request.RunId||run.OutputSha256!=request.ArtworkSha256
            ||binding.BriefId!=request.BriefId||binding.CampaignDigest!=request.BriefSha256
            ||!await PaidStarterArtworkReview.Passed(db,accepted,run,ct))return false;
        var grant=await CampaignImageAuthorization.Current(db,accepted.WorkspaceId,binding.BriefId,ct,offer);
        if(grant is null||grant.CampaignDigest!=binding.CampaignDigest||grant.RecipeDigest!=binding.RecipeDigest
            ||grant.ReceiptId!=binding.ConsentReceiptId)return false;
        var manifest=StarterVideoManifest.Build(accepted,run,request.VideoPreparation);
        if(manifest is null||ControlledAiService.Hash(StarterVideoManifest.Serialize(manifest))!=manifestHash
            ||!StarterVideoRenderAuthorization.MatchesManifest(manifest))return false;
        if(authorizationSha256 is not null){
            if(request.RenderAuthorizationId is not Guid authId)return false;
            var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==authId,ct);
            var authorization=StarterVideoRenderAuthorization.Parse(row?.Detail);
            var subject=User.FindFirst("sub")?.Value;
            if(authorization is null||row is null||!StarterVideoRenderAuthorization.Matches(row,accepted.AdvertiserId,accepted.WorkspaceId,authorization)
                ||authorization.AuthorizationId!=authId||StarterVideoRenderAuthorization.Digest(authorization)!=authorizationSha256
                ||authorization.ManifestSha256!=manifestHash||authorization.OfferId!=offer||authorization.CampaignId!=request.CampaignId
                ||authorization.WorkspaceId!=request.WorkspaceId||authorization.ReconciliationId!=rec
                ||authorization.SourceRunId!=run.Id||authorization.SourceArtworkSha256!=run.OutputSha256
                ||authorization.AuthorizedBy!=subject)return false;
        }
        return true;
    }

    private async Task<IActionResult> PrepareVideo(StaffImageReservationRequest request,CancellationToken ct)
    {
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested||!auth.StarterArtworkDeliveryRequested)return StatusCode(403);
        var authorize=request.Action=="AUTHORIZE_STARTER_VIDEO_RENDER";
        var dispatch=request.Action=="DISPATCH_STARTER_VIDEO_RENDER";
        if((authorize||dispatch)&&(!request.RenderAuthorizationReviewed||!IsOwnerAdmin()))return StatusCode(403);
        if(!authorize&&!dispatch&&(request.RenderAuthorizationReviewed||request.RenderAuthorizationId.HasValue
            ||request.RenderAuthorizationSha256 is not null))return BadRequest();
        if(authorize&&(request.RenderAuthorizationId.HasValue||request.RenderAuthorizationSha256 is not null)
            ||dispatch&&(request.RenderAuthorizationId is not Guid renderAuthorizationId||renderAuthorizationId==Guid.Empty
                ||!CreatorCompensationProposal.ValidDocumentHash(request.RenderAuthorizationSha256)))return BadRequest();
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
            var run=await PaidStarterArtworkReview.Find(db,accepted,request.CampaignId,rec,request.OutputId,ct);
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
            if((authorize||dispatch)&&!StarterVideoRenderAuthorization.MatchesManifest(manifest))
                return Conflict(new{error="Owner-selected Treatment C is bound only to the exact 1080x1920, 10-second round-zero manifest."});
            StarterVideoRenderAuthorization.Authorization? priorAuthorization=null;
            if(dispatch){
                var priorRow=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==request.RenderAuthorizationId,ct);
                priorAuthorization=StarterVideoRenderAuthorization.Parse(priorRow?.Detail);
                var subject=User.FindFirst("sub")?.Value;
                if(priorAuthorization is null||priorRow is null||!StarterVideoRenderAuthorization.Matches(priorRow,accepted.AdvertiserId,accepted.WorkspaceId,priorAuthorization)
                    ||priorAuthorization.AuthorizationId!=request.RenderAuthorizationId||StarterVideoRenderAuthorization.Digest(priorAuthorization)!=request.RenderAuthorizationSha256
                    ||priorAuthorization.ManifestSha256!=manifestHash||priorAuthorization.AuthorizedBy!=subject)
                    return Conflict(new{error="Exact current owner-bound one-render authorization required."});
            }
            await tx.CommitAsync(ct);await tx.DisposeAsync();
            if(request.Action=="PREPARE_STARTER_VIDEO")
                return Ok(new{manifest,manifestSha256=manifestHash,canonicalManifest=serialized,maxVideoBytes=StarterVideoManifest.MaxVideoBytes,
                    sourceBytesTransferred=false,currentStripeStatusVerified=false,renderAuthorized=false,dispatchAuthorized=false,delivery="NOT_SENT"});
            if(admit){
                var payment=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(receipt,ct);
                if(!payment.Verified)return Conflict(new{error="Current payment verification required before private source transfer."});
                var stored=await StarterFactoryVideoTransfer.Default.Admit(manifest,run.OutputImage!,ct);
                return stored is null?StatusCode(503,new{error="Factory source custody unconfirmed; no render authorized."}):Ok(stored.Value);
            }
            if(authorize||dispatch){
                var paymentBefore=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(receipt,ct);
                if(!paymentBefore.Verified)return Conflict(new{error="Current settled Stripe readback required."});
                var sourceReceipt=await StarterFactoryVideoTransfer.Default.Admit(manifest,run.OutputImage!,ct);
                if(sourceReceipt is null)return StatusCode(503,new{error="Exact private Factory source custody receipt unavailable."});
                var sourceReceiptSha256=StarterVideoRenderAuthorization.SourceReceiptSha256(sourceReceipt.Value);
                var sourceStatus=await StarterFactoryVideoTransfer.Default.ReadStatus(manifest,ct);
                if(sourceStatus is null)return StatusCode(503,new{error="Exact Factory video status unavailable."});
                var paymentAfter=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(receipt,ct);
                if(!paymentAfter.Verified)return Conflict(new{error="Current settled Stripe status changed or could not be reverified."});
                var paymentReceiptSha256=StarterVideoRenderAuthorization.PaymentReceiptSha256(receipt);
                var subject=User.FindFirst("sub")?.Value;if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
                if(authorize){
                    if(sourceStatus.State!="SOURCE_HELD")return Conflict(new{error="Exact source must remain privately held before owner render authorization."});
                    await using var authTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                    if(!await VideoEvidenceCurrent(request,manifestHash,null,ct))return Conflict(new{error="Order, payer, consent or PASS artwork changed before authorization."});
                    var authId=StarterVideoRenderAuthorization.Id(manifestHash,manifest.RevisionRound);
                    var priorRow=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==authId,ct);
                    if(priorRow is not null){
                        var existing=StarterVideoRenderAuthorization.Parse(priorRow.Detail);
                        if(existing is null||!StarterVideoRenderAuthorization.Matches(priorRow,accepted.AdvertiserId,accepted.WorkspaceId,existing)
                            ||existing.AuthorizedBy!=subject||existing.SourceCustodyReceiptSha256!=sourceReceiptSha256
                            ||existing.PaymentReceiptSha256!=paymentReceiptSha256||existing.ManifestSha256!=manifestHash)
                            return Conflict(new{error="An immutable render authorization already exists with different evidence."});
                        await authTx.CommitAsync(ct);
                        return Ok(new{authorizationId=existing.AuthorizationId,authorizationSha256=StarterVideoRenderAuthorization.Digest(existing),
                            manifestSha256=existing.ManifestSha256,treatmentSha256=existing.TreatmentSha256,status=existing.Status,
                            renderAuthorized=true,dispatchAuthorized=false,paymentAuthorized=false,providerCostUsd=0m,
                            renderLimit=1,release=existing.Release,delivery=existing.Delivery,replay=true});
                    }
                    var authorization=StarterVideoRenderAuthorization.Build(manifest,sourceReceiptSha256,paymentReceiptSha256,subject,DateTimeOffset.UtcNow);
                    var detail=StarterVideoRenderAuthorization.Canonical(authorization);
                    if(detail is null)return Conflict(new{error="Exact owner-selected treatment and one-render authorization could not be canonicalized."});
                    db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=authorization.AuthorizationId,
                        AdvertiserId=accepted.AdvertiserId,WorkspaceId=accepted.WorkspaceId,Action=StarterVideoRenderAuthorization.Action,
                        ActorType="OWNER_ADMIN",ActorLabel=subject,Outcome="AUTHORIZED_ONE_RENDER",Detail=detail,OccurredAt=DateTime.UtcNow});
                    await db.SaveChangesAsync(ct);await authTx.CommitAsync(ct);
                    return Ok(new{authorizationId=authorization.AuthorizationId,authorizationSha256=StarterVideoRenderAuthorization.Digest(authorization),
                        manifestSha256=authorization.ManifestSha256,treatmentSha256=authorization.TreatmentSha256,status=authorization.Status,
                        renderAuthorized=true,dispatchAuthorized=false,paymentAuthorized=false,providerCostUsd=0m,
                        renderLimit=1,release=authorization.Release,delivery=authorization.Delivery,replay=false});
                }
                if(sourceReceiptSha256!=priorAuthorization!.SourceCustodyReceiptSha256
                    ||paymentReceiptSha256!=priorAuthorization.PaymentReceiptSha256)
                    return Conflict(new{error="Source custody or current payment receipt differs from the owner authorization."});
                await using(var verifyTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct)){
                    if(!await VideoEvidenceCurrent(request,manifestHash,request.RenderAuthorizationSha256,ct))
                        return Conflict(new{error="Order, payer, consent, artwork or owner authorization changed before render dispatch."});
                    await verifyTx.CommitAsync(ct);
                }
                if(sourceStatus.State=="RENDER_FAILED")return Conflict(new{error="Render failed. Automatic retries are disabled; do not repeat the render."});
                if(sourceStatus.State is "RENDER_QUEUED" or "RENDERED")
                    return Ok(new{status=sourceStatus.State,manifestSha256=manifestHash,treatmentSha256=priorAuthorization.TreatmentSha256,
                        renderAuthorized=true,dispatchAuthorized=false,paymentAuthorized=false,release="HELD",delivery="NOT_SENT",replay=true});
                var render=await StarterFactoryVideoTransfer.Default.Render(priorAuthorization,ct);
                if(render is null)return StatusCode(503,new{error="Factory render endpoint did not return the exact signed one-render receipt; no success is claimed."});
                var dispatchDetail=System.Text.Json.JsonSerializer.Serialize(render,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                var dispatchId=StarterArtworkDelivery.StableId("STARTER_VIDEO_RENDER_DISPATCHED",priorAuthorization.AuthorizationId.ToString("N"));
                await using(var dispatchTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct)){
                    var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==dispatchId,ct);
                    if(prior is not null&&prior.Detail!=dispatchDetail)return Conflict(new{error="A different immutable render receipt already exists."});
                    if(prior is null){
                        db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=dispatchId,AdvertiserId=accepted.AdvertiserId,
                            WorkspaceId=accepted.WorkspaceId,Action="STARTER_VIDEO_RENDER_DISPATCHED",ActorType="OWNER_ADMIN",
                            ActorLabel=subject,Outcome=render.State,Detail=dispatchDetail,OccurredAt=DateTime.UtcNow});
                        await db.SaveChangesAsync(ct);
                    }
                    await dispatchTx.CommitAsync(ct);
                }
                return Ok(new{renderReceipt=render,dispatchRecorded=true,customerRelease=false,delivery=render.Delivery});
            }
            var status=await StarterFactoryVideoTransfer.Default.ReadStatus(manifest,ct);
            if(status is null)return StatusCode(503,new{error="Exact Factory video status unconfirmed."});
            if(request.Action=="READ_STARTER_VIDEO_STATUS")return Ok(status);
            var video=await StarterFactoryVideoTransfer.Default.ReadVideo(manifest,status,ct);
            if(video is null)return Conflict(new{error="Exact verified MP4 unavailable."});
            Response.Headers["X-Content-Type-Options"]="nosniff";Response.Headers.CacheControl="private, no-store";
            return File(video,"video/mp4");
        }catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure||pg.SqlState==PostgresErrorCodes.UniqueViolation){return Conflict();}
        catch(DbUpdateException){return Conflict();}
        catch(System.Data.Common.DbException){return StatusCode(503);}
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
            ||(request.Action=="RECORD_PAID_ARTWORK_QA"?!PaidStarterArtworkReview.Valid(request.ArtworkReview):request.ArtworkReview is not null))return BadRequest();
        var subject=User.FindFirst("sub")?.Value;if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,offer,ct);
            if(accepted is null||accepted.WorkspaceId!=request.WorkspaceId)return Conflict();
            var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
            if(progress.ReconciliationId!=rec||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,rec,ct) is null)return Conflict();
            var run=await PaidStarterArtworkReview.Find(db,accepted,request.CampaignId,rec,request.OutputId,ct);
            var binding=run is null?null:PaidStarterExecution.Parse(run);
            if(run is null||binding is null||run.Id!=runId||binding.BriefId!=request.BriefId||binding.CampaignDigest!=request.BriefSha256
                ||run.OutputSha256!=request.ArtworkSha256||!PaidStarterArtworkReview.ValidArtwork(run))return Conflict(new{error="Exact generated artwork unavailable."});
            if(request.Action=="PREVIEW_PAID_ARTWORK"){
                await tx.CommitAsync(ct);Response.Headers["X-Content-Type-Options"]="nosniff";return File(run.OutputImage!,"image/png");
            }
            var detail=PaidStarterArtworkReview.Detail(run,request.ArtworkReview);
            if(detail is null)return BadRequest();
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
    Guid? OfferId = null, Guid? ReconciliationId = null, string? OutputId = null, bool CompleteIntakeReviewed = false, Guid? RunId = null, string? ArtworkSha256 = null, PaidStarterArtworkReview.Judgment? ArtworkReview = null, PaidStarterCostReconciliation.Input? CostEvidence = null, StarterVideoManifest.Request? VideoPreparation = null, string? VideoManifestSha256 = null, bool VideoSourceTransferApproved = false, bool RenderAuthorizationReviewed = false, Guid? RenderAuthorizationId = null, string? RenderAuthorizationSha256 = null);
