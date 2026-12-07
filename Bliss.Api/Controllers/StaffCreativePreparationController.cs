using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
using Bliss.Domain.Entities;
using Npgsql;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.WeddingPlanner;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

// Reuse the existing primary workspace and production brief service. No provider
// consent, financial authorization, queued job or release is implied.
[ApiController]
[Authorize]
[Route("api/internal/creative-preparation")]
public sealed class StaffCreativePreparationController(
    BlissDbContext db, BlissAuthenticationOptions auth,
    WeddingPlannerService planner, AcademyProductionService production, WeddingPlannerBrandDnaService brands) : ControllerBase
{
    public static string CampaignDigest(Guid id, string name, string brief) =>
        ControlledAiService.Hash(id.ToString("D") + "\n" + name + "\n" + brief);

    public static bool ValidBrandAction(StaffCampaignPreparationRequest request)
    {
        if (request.BrandAction is null)
            return request.BrandFields is null && request.BrandExpectedVersion is null
                && request.BrandIdempotencyKey is null && !request.CustomerBrandApproved;
        if (request.BrandDnaId is not null || request.Family is not null || request.Headline is not null || request.Cta is not null
            || request.BrandExpectedVersion is null or < 0 || !Guid.TryParseExact(request.BrandIdempotencyKey, "D", out var key)
            || key == Guid.Empty) return false;
        return request.BrandAction switch
        {
            "SAVE_DRAFT" => request.BrandFields is not null && !request.CustomerBrandApproved,
            "CONFIRM_DRAFT" => request.BrandFields is null && request.BrandExpectedVersion > 0 && request.CustomerBrandApproved,
            _ => false
        };
    }

    // Existing staff authorization only. No workspace creation, customer consent,
    // or provider dispatch on this read. Limit to eligible current drafts.
    [HttpGet("queue")]
    public async Task<IActionResult> Queue([FromQuery] Guid? campaignId, CancellationToken ct, [FromQuery] bool includeProgress = false)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User, auth))
            return StatusCode(403);
        if (campaignId == Guid.Empty) return BadRequest();
        var eligible = from m in db.AdvertiserAccountMemberships.AsNoTracking()
            join receipt in db.AdvertiserRegistrationReceipts.AsNoTracking()
                on new { m.Subject, m.AdvertiserId } equals new { receipt.Subject, receipt.AdvertiserId }
            where m.Status == "ACTIVE" && receipt.ProcessingConsent && receipt.TermsAccepted
                && receipt.PrivacyNoticeVersion == AdvertiserRegistrationController.PrivacyNoticeVersion
                && receipt.TermsVersion == AdvertiserRegistrationController.TermsVersion
            select m.AdvertiserId;
        var rows = await db.Campaigns.AsNoTracking().Where(c => c.Status == "DRAFT" && c.AuthorityStatus == "UNVERIFIED"
            && (!campaignId.HasValue || c.Id == campaignId.Value)
            && c.AdvertiserOpportunity != null && c.AdvertiserOpportunity.Description != null
            && c.AdvertiserOpportunity.Status == "DRAFT" && c.AdvertiserOpportunity.AuthorityStatus == "UNVERIFIED"
            && c.AdvertiserOpportunity.AdvertiserProgram.Status == "DRAFT"
            && c.AdvertiserOpportunity.AdvertiserProgram.ExternalProgramId == "alpha:customer-campaign-draft:v1"
            && eligible.Contains(c.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId))
            .OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Id).Take(50)
            .Select(c => new { c.Id, c.Name, Brief = c.AdvertiserOpportunity!.Description!, AdvertiserId = c.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId }).ToListAsync(ct);
        var families = production.References().Select(x => x.NicheKey).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        var progress = new Dictionary<Guid, string>();
        var orderProgress = new Dictionary<Guid, string>();
        var deliveryProgress = new Dictionary<Guid, string>();
        // Optional bounded progress readback; normal campaign listing remains unchanged.
        // These are recorded milestones, not an assertion of current consent or authorization.
        if (includeProgress)
        {
            foreach (var row in rows.Take(20))
            {
                var digest = CampaignDigest(row.Id, row.Name, row.Brief);
                if (auth.StarterServiceOfferRequested)
                {
                    var offerId = StarterServiceOffer.OfferId(row.Id, digest);
                    var offer = await db.WeddingPlannerAuditEvents.AsNoTracking()
                        .Where(x => x.Id == offerId && x.AdvertiserId == row.AdvertiserId)
                        .Select(x => new { x.Action, x.Outcome, x.ActorType, x.Detail, x.WorkspaceId }).SingleOrDefaultAsync(ct);
                    if (offer is null) orderProgress[row.Id] = "OFFER_NOT_RECORDED";
                    else
                    {
                        var terms = StarterServiceOffer.Parse(offer.Detail);
                        if (offer.Action != StarterServiceOffer.OfferAction || offer.Outcome != "OFFERED"
                            || offer.ActorType != "OPERATOR" || terms?.CampaignId != row.Id || terms.CampaignDigest != digest
                            || !await db.WeddingPlannerWorkspaces.AnyAsync(w => w.Id == offer.WorkspaceId
                                && w.AdvertiserId == row.AdvertiserId && w.IsPrimary && w.Status == "ACTIVE", ct))
                            orderProgress[row.Id] = "REVIEW_REQUIRED";
                        else
                        {
                            var accepted = await StarterServiceOffer.CurrentAccepted(db, row.Id, offerId, ct);
                            orderProgress[row.Id] = accepted is not null
                                ? await StarterServiceOffer.OrderProgress(db, accepted, row.Id, ct)
                                : await db.WeddingPlannerAuditEvents.AnyAsync(x => x.Id == StarterServiceOffer.AcceptanceId(offerId), ct)
                                    ? "REVIEW_REQUIRED" : "AWAITING_ACCEPTANCE";
                        }
                    }
                }
                var recipe = await CampaignRecipeRevision.ForCampaign(
                    from p in db.AcademyProductionBriefs.AsNoTracking()
                    join w in db.WeddingPlannerWorkspaces.AsNoTracking() on p.WorkspaceId equals w.Id
                    where w.AdvertiserId == row.AdvertiserId && w.IsPrimary && w.Status == "ACTIVE"
                    select p, row.Id, digest).Select(x => new { x.Id, x.WorkspaceId }).FirstOrDefaultAsync(ct);
                if (recipe is null) { progress[row.Id] = "RECIPE_NOT_RECORDED"; continue; }
                var run = await db.ControlledAiRuns.AsNoTracking().Where(x => x.WorkspaceId == recipe.WorkspaceId
                    && x.BriefId == recipe.Id && x.Kind == "IMAGE"
                    && x.IdempotencyKey == CampaignImageAuthorization.RunKey(recipe.Id))
                    .Select(x => new { x.Id, x.Status, x.OutputSha256 }).SingleOrDefaultAsync(ct);
                if (run is null) { progress[row.Id] = "RECIPE_RECORDED"; continue; }
                if (run.Status != "SUCCEEDED_PENDING_REVIEW") { progress[row.Id] = "IMAGE_RUN_RECORDED"; continue; }
                var candidate = await db.AcademyProductionCandidates.AsNoTracking().Where(x => x.BriefId == recipe.Id)
                    .OrderByDescending(x => x.Version).Select(x => new { x.Id, x.ImageSha256, x.IdempotencyKey }).FirstOrDefaultAsync(ct);
                if (candidate is null || candidate.ImageSha256 != run.OutputSha256 || candidate.IdempotencyKey != "ai-run-" + run.Id)
                { progress[row.Id] = "IMAGE_RECORDED"; continue; }
                var review = await db.AcademyProductionReviews.AsNoTracking().Where(x => x.CandidateId == candidate.Id)
                    .OrderByDescending(x => x.Version).Select(x => new { x.Id, x.Decision }).FirstOrDefaultAsync(ct);
                if (review is null) { progress[row.Id] = "STAFF_REVIEW_PENDING"; continue; }
                if (review.Decision == "REVISE") { progress[row.Id] = "STAFF_REVISION_RECORDED"; continue; }
                if (review.Decision != "PASS") { progress[row.Id] = "STAFF_REVIEW_RECORDED"; continue; }
                var approval = await db.CandidateApprovalDecisions.AsNoTracking().Where(x => x.CandidateId == candidate.Id
                    && x.ScopeKey == "ADVERTISER").OrderByDescending(x => x.Version)
                    .Select(x => new { x.Id, x.ReviewId, x.Decision, x.ActorSubject }).FirstOrDefaultAsync(ct);
                progress[row.Id] = approval?.ReviewId != review.Id ? "ADVERTISER_REVIEW_PENDING"
                    : approval.Decision == "WITHHOLD" ? "ADVERTISER_REVISION_RECORDED"
                    : approval.Decision == "APPROVE" ? "ADVERTISER_APPROVAL_RECORDED" : "ADVERTISER_REVIEW_PENDING";
                // Historical evidence only, scoped to this exact current artwork. Never authorize release from this projection.
                if (!auth.StarterArtworkDeliveryRequested || !auth.AdvertiserCreativeArtworkRequested || !auth.StarterPaymentReconciliationRequested) continue;
                if (approval is null || approval.ReviewId != review.Id || approval.Decision != "APPROVE" || string.IsNullOrWhiteSpace(approval.ActorSubject)) continue;
                var suffix = StarterArtworkDelivery.Suffix(row.Id,candidate.Id,review.Id,approval.Id,candidate.ImageSha256);
                var releases = await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.AdvertiserId == row.AdvertiserId
                    && x.WorkspaceId == recipe.WorkspaceId && x.Action == StarterArtworkDelivery.ReleaseAction
                    && x.Detail != null && x.Detail.EndsWith(suffix)).Take(2).ToListAsync(ct);
                if (releases.Count == 0) { deliveryProgress[row.Id] = "NO_MATCHING_RELEASE_RECORDED"; continue; }
                if (releases.Count != 1) { deliveryProgress[row.Id] = "DELIVERY_REVIEW_REQUIRED"; continue; }
                var release = releases[0];
                var prefix = release.Detail![..^suffix.Length];
                if (!Guid.TryParseExact(prefix,"N",out var paymentId) || paymentId == Guid.Empty
                    || release.Id != StarterArtworkDelivery.StableId(StarterArtworkDelivery.ReleaseAction,prefix)
                    || release.ActorType != "OPERATOR" || release.Outcome != "RELEASED")
                { deliveryProgress[row.Id] = "DELIVERY_REVIEW_REQUIRED"; continue; }
                var customer = approval.ActorSubject;
                var downloadId = StarterArtworkDelivery.DownloadRequestId(release.Id,customer);
                var ackId = StarterArtworkDelivery.AcknowledgmentId(release.Id,customer);
                var evidence = await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.Id == downloadId || x.Id == ackId).ToListAsync(ct);
                var download = evidence.SingleOrDefault(x => x.Id == downloadId);
                var ack = evidence.SingleOrDefault(x => x.Id == ackId);
                if ((download is not null && !StarterArtworkDelivery.MatchesDownloadRequest(download,row.AdvertiserId,recipe.WorkspaceId,release.Id,customer))
                    || (ack is not null && (download is null || !StarterArtworkDelivery.MatchesAcknowledgment(ack,row.AdvertiserId,recipe.WorkspaceId,release.Id,customer,candidate.ImageSha256))))
                { deliveryProgress[row.Id] = "DELIVERY_REVIEW_REQUIRED"; continue; }
                deliveryProgress[row.Id] = ack is not null ? "RECEIPT_ACKNOWLEDGED_RECORDED"
                    : download is not null ? "DOWNLOAD_REQUEST_RECORDED" : "RELEASE_RECORDED";
            }
        }
        return Ok(new { campaigns = rows.Select(x => new { campaignId = x.Id, campaignName = x.Name,
            creativeBrief = x.Brief, briefSha256 = CampaignDigest(x.Id, x.Name, x.Brief),
            creativeMilestone = progress.GetValueOrDefault(x.Id, "NOT_LOADED"),
            orderMilestone = orderProgress.GetValueOrDefault(x.Id, "NOT_LOADED"),
            deliveryMilestone = deliveryProgress.GetValueOrDefault(x.Id, "NOT_LOADED") }),
            families, dispatchAuthorized = false, release = "HELD", delivery = "NOT_SENT" });
    }

    public const string StarterCheckoutIssued = "STARTER_CHECKOUT_INSTRUCTIONS_ISSUED";
    // Exact existing live Stripe link, verified against merchant and line items.
    // A reusable link is not a single-use payment authorization or payer identity.
    public static string CheckoutInstructions(Guid offerId) =>
        "https://buy.stripe.com/14A00j8fN6El79Q8Df0Jq00?client_reference_id=" + offerId.ToString("D");

    [HttpPost("starter-checkout")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> StarterCheckout([FromBody] StaffStarterCheckoutRequest request,
        [FromServices] StarterLivePaymentReadback stripe,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested || !auth.StarterCheckoutInstructionsRequested
            || !auth.StarterPaymentReconciliationRequested || !auth.StaffCreativePreparationRequested
            || !StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(request.CampaignId==Guid.Empty || request.OfferId==Guid.Empty
            || !request.MerchantPriceAndTaxVerified || !request.NoPriorOrOpenPaymentVerified)
            return BadRequest(new{error="Review current merchant, price, tax and prior/open checkouts before issuing payment instructions."});
        // No customer may be sent to pay unless ALPHA can verify the payment: issuance and recovery both
        // require live merchant identity through the existing restricted read (one read per issuance, not per poll).
        var merchant=await stripe.ReadMerchantAsync(ct);
        if(merchant.MerchantVerified!=true)
            return StatusCode(503,new{error="Payment verification is not ready (Stripe restricted read: "+merchant.Reason+"). Do not issue a payment link.",
                merchantStatus=merchant.Status,merchantReason=merchant.Reason});
        var subject=User.FindFirst("sub")!.Value;
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,request.OfferId,ct);
            if(accepted is null)return Conflict(new{error="Current customer-accepted service offer required."});
            await using(var cmd=db.Database.GetDbConnection().CreateCommand()){
                cmd.Transaction=tx.GetDbTransaction();cmd.CommandTimeout=10;
                cmd.CommandText="SELECT EXISTS(SELECT 1 FROM public.alpha_starter_stripe_receipts WHERE lower(quote_reference) IN (@d,@n))";
                foreach(var (name,value) in new[]{("d",request.OfferId.ToString("D")),("n",request.OfferId.ToString("N"))}){
                    var param=cmd.CreateParameter();param.ParameterName=name;param.DbType=DbType.String;param.Value=value;cmd.Parameters.Add(param);
                }
                if(await cmd.ExecuteScalarAsync(ct) is not false)return Conflict(new{error="A signed payment notification already exists. Reconcile instead of issuing checkout."});
            }
            var prefix="quote:"+request.OfferId.ToString("N")+":";
            if(await db.WeddingPlannerAuditEvents.AnyAsync(x=>x.Action==AdvertiserOperatorReviewController.StarterReconciliationAction
                && x.Detail!=null && x.Detail.StartsWith(prefix),ct))return Conflict(new{error="Order already reconciled."});
            var id=StarterArtworkDelivery.StableId(StarterCheckoutIssued,request.OfferId.ToString("N"));
            var detail=request.OfferId.ToString("N")+":"+request.CampaignId.ToString("N")+":"+StarterStripeReceipt.PaymentLinkId;
            var previous=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(previous is not null){
                // Recovery returns the identical order-bound instruction, never another issuance.
                // The same current acceptance, signed-payment absence and explicit Stripe checks above still apply.
                if(!StarterServiceOffer.CanRecoverInstructions(accepted,request.CampaignId,previous))
                    return Conflict(new{error="Existing payment instruction evidence does not match the current order."});
                await tx.CommitAsync(ct);
                return Ok(new{campaignId=request.CampaignId,offerId=request.OfferId,instructionsId=id,
                    paymentUrl=CheckoutInstructions(request.OfferId),amountCents=14900,currency="usd",
                    status="INSTRUCTIONS_RECOVERED",replay=true,paymentInitiated=false,fulfillmentAuthorized=false,release="HELD"});
            }
            db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=accepted.AdvertiserId,WorkspaceId=accepted.WorkspaceId,
                Action=StarterCheckoutIssued,ActorType="OPERATOR",ActorLabel=subject,Outcome="ISSUED",Detail=detail,OccurredAt=DateTime.UtcNow});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
            return Ok(new{campaignId=request.CampaignId,offerId=request.OfferId,instructionsId=id,
                paymentUrl=CheckoutInstructions(request.OfferId),amountCents=14900,currency="usd",
                status="INSTRUCTIONS_ISSUED",replay=false,paymentInitiated=false,fulfillmentAuthorized=false,release="HELD"});
        }catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure || pg.SqlState==PostgresErrorCodes.UniqueViolation){return Conflict();}
        catch(DbUpdateException){return Conflict();}
        catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    // AGM-019 Task 5: ACA-6 learning tally of recorded paid-output QA (counts only; no subjects, rationale, images or
    // customer identifiers). Each review counts only when bound to its canonical paid run by metadata (image bytes are not
    // loaded). Bounded; over the bound the tally is refused rather than partial; a read failure is unavailable, never zero.
    public const int MaxQualityReviews=2000;
    [HttpGet("quality-rejections")]
    public async Task<IActionResult> QualityRejections([FromServices] BlueprintPhaseService blueprint,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested||!auth.StaffCreativePreparationRequested
            ||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        PaidStarterCorrectionPlan.Tally tally;
        try{
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
            var rows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Action==PaidStarterArtworkReview.Action)
                .OrderBy(x=>x.Id).Take(MaxQualityReviews+1).ToListAsync(ct);
            if(rows.Count>MaxQualityReviews){await tx.RollbackAsync(ct);return Conflict(new{error="Quality tally bound exceeded; nothing counted.",bound=MaxQualityReviews});}
            var runIds=rows.Select(r=>{try{return System.Text.Json.JsonSerializer.Deserialize<PaidStarterArtworkReview.Evidence>(r.Detail??"")?.RunId;}
                catch(System.Text.Json.JsonException){return null;}}).OfType<Guid>().Distinct().ToArray();
            // Metadata only: never the stored image bytes.
            var runs=await db.ControlledAiRuns.AsNoTracking().Where(x=>runIds.Contains(x.Id)).Select(x=>new ControlledAiRun{Id=x.Id,WorkspaceId=x.WorkspaceId,
                BriefId=x.BriefId,Kind=x.Kind,Provider=x.Provider,Model=x.Model,IdempotencyKey=x.IdempotencyKey,InputSnapshotJson=x.InputSnapshotJson,
                InputSha256=x.InputSha256,RequestSha256=x.RequestSha256,ReservedUsd=x.ReservedUsd,ActorLabel=x.ActorLabel,Status=x.Status,
                OutputSha256=x.OutputSha256}).ToDictionaryAsync(x=>x.Id,ct);
            var workspaceIds=rows.Select(r=>r.WorkspaceId).OfType<Guid>().Distinct().ToArray();
            var advertisers=await db.WeddingPlannerWorkspaces.AsNoTracking().Where(w=>workspaceIds.Contains(w.Id))
                .ToDictionaryAsync(w=>w.Id,w=>w.AdvertiserId,ct);
            await tx.CommitAsync(ct);
            tally=PaidStarterCorrectionPlan.Count(rows.Select(r=>{
                Guid? id=null;try{id=System.Text.Json.JsonSerializer.Deserialize<PaidStarterArtworkReview.Evidence>(r.Detail??"")?.RunId;}catch(System.Text.Json.JsonException){}
                return (r,id is Guid g&&runs.TryGetValue(g,out var run)?run:null,
                    r.WorkspaceId is Guid w&&advertisers.TryGetValue(w,out var adv)?adv:(Guid?)null);}));
        }catch(Exception e) when(e is System.Data.Common.DbException or InvalidOperationException or DbUpdateException)
        {return StatusCode(503,new{error="Quality tally unavailable; nothing is reported as zero."});}
        var regression=blueprint.ReadRegressionSuite();
        return Ok(new{schema="alpha.starter-artwork-quality-tally/v1",reviews=tally.Reviews,pass=tally.Pass,revise=tally.Revise,fail=tally.Fail,
            unreadable=tally.Unreadable,withoutRecordedReasons=tally.WithoutRecordedReasons,
            independence=new{independentOfRequester=tally.Independent,samePrincipalAsRequester=tally.SamePrincipal,unknownIdentity=tally.UnknownIdentity},
            byRejectionCode=tally.ByCode,byFailedGate=tally.ByFailedGate,
            validation="METADATA_BOUND_TO_CANONICAL_PAID_RUN_NOT_IMAGE_BYTES",observations="HUMAN_STAFF_QA_NO_AUTOMATIC_VISUAL_EVALUATION",
            basis="RECORDED_STAFF_QA_ACA6",learning="REJECTED_WORK_IS_NEVER_A_POSITIVE_REFERENCE",
            // Owner-accepted Academy regression baselines: evidence only; no baseline is accepted and no comparison is invented here.
            regression=new{status=regression.Suite.Status,passed=regression.Suite.Passed,briefs=regression.Suite.Cases.Count,
                acceptedBaselines=regression.Suite.Cases.Count(c=>c.BaselineAsset!="BASELINE_NOT_RECORDED"),
                proposedRows=regression.ProposedRows,baselineFilePresent=regression.BaselineFilePresent,notice=regression.Suite.Notice},
            providerCalls=0});
    }

    [HttpGet("starter-country-closure-report")]
    public async Task<IActionResult> CountryClosureReport([FromQuery] string? from,[FromQuery] string? through,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested||!auth.StaffCreativePreparationRequested
            ||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(!DateOnly.TryParseExact(from,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out var start)
            ||!DateOnly.TryParseExact(through,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out var end)
            ||end<start||end.DayNumber-start.DayNumber>30||end==DateOnly.MaxValue)return BadRequest(new{error="Choose an inclusive UTC period up to 31 days."});
        var first=start.ToDateTime(TimeOnly.MinValue,DateTimeKind.Utc);
        var last=end.AddDays(1).ToDateTime(TimeOnly.MinValue,DateTimeKind.Utc);
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
            var rows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Action==StarterOrderCompletion.ClosureAction
                &&x.OccurredAt>=first&&x.OccurredAt<last).OrderBy(x=>x.OccurredAt).ThenBy(x=>x.Id).Take(101).ToArrayAsync(ct);
            if(rows.Length>100)return BadRequest(new{error="More than 100 closure records; select a shorter period."});
            var snapshots=new List<StarterOrderCompletion.Snapshot>();
            var evidence=new List<(StarterOrderCompletion.Snapshot Snapshot,StarterStripeReceipt? Receipt,StarterVideoRenderAuthorization.Authorization? Render,bool RenderValid)>();
            foreach(var row in rows){
                var offerId=StarterOrderCompletion.CandidateOfferId(row);
                if(offerId is null)continue;
                var offer=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==offerId,ct);
                var terms=StarterServiceOffer.Parse(offer?.Detail);
                if(terms is null)continue;
                var accepted=await StarterServiceOffer.CurrentAccepted(db,terms.CampaignId,offerId.Value,ct);
                if(accepted is null)continue;
                var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,terms.CampaignId,ct);
                if(progress.ReconciliationId is not Guid rid||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,terms.CampaignId,rid,ct) is null)continue;
                var original=await StarterPackageEvidence.Recorded(db,terms,accepted,rid,ct);
                if(original is null)continue;
                var revision=await StarterPackageEvidence.RecordedRevision(db,accepted,original,ct);
                var revised=revision is null?null:await StarterPackageEvidence.RecordedRevised(db,terms,accepted,rid,original,ct);
                if(revision is not null&&revised is null)continue;
                var current=revised??original;
                var receipt=await StarterPackageEvidence.RecordedReceipt(db,accepted,current,ct);
                var approval=receipt is null?null:await StarterOrderCompletion.RecordedApproval(db,accepted,current,receipt,ct);
                if(approval is null)continue;
                var snapshot=StarterOrderCompletion.ReadSnapshot(accepted,rid,approval,row);
                if(snapshot is null)continue;
                snapshots.Add(snapshot);
                var (render,renderValid)=await RecordedRenderAuthorization(accepted,snapshot.OfferId,rid,ct);
                evidence.Add((snapshot,await SignedReceiptFor(accepted,terms.CampaignId,rid,ct),render,renderValid));
            }
            await tx.CommitAsync(ct);
            await tx.DisposeAsync();
            // Historical operator snapshot totals stay as reported. The separate current section
            // applies live Stripe reversals and Factory cost evidence; unknown stays null.
            object? currentSection=null;
            if(evidence.Count<=MaxPaymentStatusOrders){
                var reader=HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>();
                var evaluated=new List<(StarterOrderCompletion.Snapshot Snapshot,long? Current)>();
                foreach(var item in evidence){
                    var stripe=item.Receipt is null?new StarterLivePaymentReadback.CurrentState(StarterLivePaymentReadback.Mismatch,null,null,null)
                        :await reader.ReadCurrent(item.Receipt,ct);
                    var factory=!item.RenderValid?new StarterProfitability.FactoryCost(StarterProfitability.CostMismatch,null,null,null,null)
                        :item.Render is null?StarterProfitability.NotRendered:await StarterFactoryVideoTransfer.Default.ReadCost(item.Render,ct);
                    evaluated.Add((item.Snapshot,StarterProfitability.CurrentContribution(item.Snapshot,stripe,factory)));
                }
                var totals=StarterProfitability.AggregateCurrent(evaluated);
                var unknown=evaluated.Count(x=>x.Current is null);
                currentSection=new{basis=StarterProfitability.ContributionBasis,observedUtc=DateTimeOffset.UtcNow,
                    known=evaluated.Count-unknown,unknown,
                    currentContributionCents=unknown==0?evaluated.Sum(x=>x.Current!.Value):(long?)null,
                    countries=totals,operatorRefundCostReplacedByStripeRefund=true,computeCostKnown=false,
                    processorFeeSource="OPERATOR_REPORTED",netProfit=(long?)null};
            }
            return Ok(new{from,through,currency="USD",moneyUnit="cents",source="VALIDATED_OPERATOR_REPORTED_CLOSURE_SNAPSHOTS",
                inspected=rows.Length,validated=snapshots.Count,reviewRequired=rows.Length-snapshots.Count,
                countries=StarterOrderCompletion.Aggregate(snapshots),countriesBasis="HISTORICAL_OPERATOR_REPORTED_AT_CLOSURE_NOT_CURRENT",
                ledgerPosted=false,currentStripeStatusVerified=currentSection is not null,
                current=currentSection,currentUnavailableReason=currentSection is null?"MORE_THAN_25_SNAPSHOTS_SELECT_SHORTER_PERIOD":null,
                funnelMetricsAvailable=false});
        }catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    // AGM-019-T09: current Stripe reversal state of every reconciled Starter order.
    // Aggregate only (no order, payer or Stripe identifiers), read-only GETs with the
    // existing restricted key, no payment, refund or ledger mutation. Every eligible
    // reconciled order must resolve to one distinct signed receipt or the report is
    // INCOMPLETE with null exact totals; it is never conflated with an empty set.
    public const int MaxPaymentStatusOrders=25;
    public const string StarterPaymentReviewRequired="REVIEW_REQUIRED";
    [HttpGet("starter-payment-status")]
    public async Task<IActionResult> StarterPaymentStatus(CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested||!auth.StaffCreativePreparationRequested
            ||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        StarterProfitability.LinkSet links;
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
            var (linked,malformed)=await ReconciledReceiptLinks(ct);
            if(linked is null)return StatusCode(503,new{error="Offer volume exceeds the bounded read; engineering review required."});
            await tx.CommitAsync(ct);
            links=StarterProfitability.Collect(linked,malformed);
        }catch(System.Data.Common.DbException){return StatusCode(503);}
        if(links.EligibleReconciledOrders>MaxPaymentStatusOrders)
            return StatusCode(503,new{error="More reconciled orders than the bounded live read; engineering review required."});
        var reader=HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>();
        var states=new List<StarterLivePaymentReadback.CurrentState>();
        foreach(var receipt in links.Receipts)states.Add(await reader.ReadCurrent(receipt,ct));
        return Ok(StarterProfitability.ProjectPaymentStatus(links,states,DateTimeOffset.UtcNow));
    }

    // One entry per eligible reconciled order: its signed receipt, or null when the
    // reconciliation link cannot be resolved. Malformed offer rows are counted separately.
    private async Task<(List<StarterStripeReceipt?>? Links,int Malformed)> ReconciledReceiptLinks(CancellationToken ct)
    {
        var offers=await db.WeddingPlannerAuditEvents.AsNoTracking()
            .Where(x=>x.Action==StarterServiceOffer.OfferAction&&x.Outcome=="OFFERED"&&x.ActorType=="OPERATOR")
            .OrderBy(x=>x.Id).Select(x=>new{x.Id,x.Detail}).Take(501).ToArrayAsync(ct);
        if(offers.Length>500)return (null,0);
        var links=new List<StarterStripeReceipt?>();var malformed=0;
        foreach(var offer in offers){
            var terms=StarterServiceOffer.Parse(offer.Detail);
            if(terms is null||offer.Id!=StarterServiceOffer.OfferId(terms.CampaignId,terms.CampaignDigest)
                ||terms.AmountCents!=14900||terms.Currency!="usd"){malformed++;continue;}
            var accepted=await StarterServiceOffer.CurrentAccepted(db,terms.CampaignId,offer.Id,ct);
            if(accepted is null)continue;
            var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,terms.CampaignId,ct);
            // Conflicting or malformed reconciliation rows may hide a real payment: count them as
            // unresolved so the report is INCOMPLETE rather than silently omitting the order.
            if(progress.Milestone==StarterPaymentReviewRequired){links.Add(null);continue;}
            if(progress.Milestone!="RECONCILIATION_RECORDED")continue;
            links.Add(await SignedReceiptFor(accepted,terms.CampaignId,progress.ReconciliationId,ct));
        }
        return (links,malformed);
    }

    // The order's recorded one-render authorization, if any. Valid=false when a stored
    // authorization in this workspace cannot be verified, so cost stays unknown.
    private async Task<(StarterVideoRenderAuthorization.Authorization? Render,bool Valid)> RecordedRenderAuthorization(
        StarterServiceOffer.Accepted accepted,Guid offerId,Guid reconciliationId,CancellationToken ct)
    {
        var rows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Action==StarterVideoRenderAuthorization.Action
            &&x.AdvertiserId==accepted.AdvertiserId&&x.WorkspaceId==accepted.WorkspaceId).Take(21).ToArrayAsync(ct);
        if(rows.Length>20)return (null,false);
        StarterVideoRenderAuthorization.Authorization? found=null;
        foreach(var row in rows){
            var a=StarterVideoRenderAuthorization.ParseStored(row.Detail);
            if(a is null||!StarterVideoRenderAuthorization.Matches(row,accepted.AdvertiserId,accepted.WorkspaceId,a))return (null,false);
            if(a.OfferId!=offerId)continue;
            if(found is not null||a.ReconciliationId!=reconciliationId)return (null,false);
            found=a;
        }
        return (found,true);
    }

    private async Task<StarterStripeReceipt?> SignedReceiptFor(StarterServiceOffer.Accepted accepted,Guid campaignId,Guid? reconciliationId,CancellationToken ct)
    {
        if(reconciliationId is not Guid rid)return null;
        var reconciliation=await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,campaignId,rid,ct);
        return reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId)?null
            :await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
    }

    [HttpPost("starter-order-closure")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> RecordOrderClosure([FromBody] StaffStarterClosureRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested||!auth.StaffCreativePreparationRequested
            ||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        var subject=User.FindFirst("sub")?.Value;
        if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        if(request.CampaignId==Guid.Empty||request.OfferId==Guid.Empty||request.ApprovalId==Guid.Empty
            ||request.ReconciliationId==Guid.Empty||!request.AllActualCostsReviewed||!request.CurrentPaymentReviewed
            ||!request.NoOpenDisputeOrRefundRequest||!StarterOrderCompletion.ValidCountry(request.CountryCode)||!request.TerritoryVerified)return BadRequest();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,request.OfferId,ct);
            if(accepted is null)return Conflict();
            var offer=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==request.OfferId,ct);
            var terms=StarterServiceOffer.Parse(offer.Detail);
            var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
            if(terms is null||progress.ReconciliationId!=request.ReconciliationId
                ||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,request.ReconciliationId,ct) is null)
                return Conflict();
            var original=await StarterPackageEvidence.Recorded(db,terms,accepted,request.ReconciliationId,ct);
            if(original is null)return Conflict();
            var revision=await StarterPackageEvidence.RecordedRevision(db,accepted,original,ct);
            var revised=revision is null?null:await StarterPackageEvidence.RecordedRevised(db,terms,accepted,request.ReconciliationId,original,ct);
            if(revision is not null&&revised is null)return Conflict();
            var current=revised??original;
            var receipt=await StarterPackageEvidence.RecordedReceipt(db,accepted,current,ct);
            var approval=receipt is null?null:await StarterOrderCompletion.RecordedApproval(db,accepted,current,receipt,ct);
            if(approval is null||approval.ApprovalId!=request.ApprovalId)return Conflict(new{error="Final approval of the latest acknowledged package required."});
            var approvalRow=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==approval.ApprovalId,ct);
            if(approvalRow.ActorLabel==subject)return StatusCode(403);
            var detail=StarterOrderCompletion.Canonical(accepted,request.ReconciliationId,approval,request.Costs,request.EvidenceReference,request.CountryCode);
            if(detail is null||detail.Length>2000)return BadRequest(new{error="Seven actual USD cost components and a private evidence reference required."});
            var id=StarterOrderCompletion.ClosureId(request.OfferId);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null&&(prior.Detail!=detail||StarterOrderCompletion.ReadClosure(accepted,request.ReconciliationId,approval,prior) is null))
                return Conflict(new{error="Immutable closure already recorded; use the financial adjustment process for changes."});
            var row=prior??new WeddingPlannerAuditEvent{Id=id,AdvertiserId=accepted.AdvertiserId,WorkspaceId=accepted.WorkspaceId,
                Action=StarterOrderCompletion.ClosureAction,ActorType="OPERATOR",ActorLabel=subject,Outcome="REPORTED",Detail=detail,OccurredAt=DateTime.UtcNow};
            if(prior is null){db.WeddingPlannerAuditEvents.Add(row);await db.SaveChangesAsync(ct);}
            await tx.CommitAsync(ct);
            return Ok(new{offerId=request.OfferId,campaignId=request.CampaignId,closure=StarterOrderCompletion.ReadClosure(accepted,request.ReconciliationId,approval,row),
                revenueRecognized=false,ledgerPosted=false});
        }catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure||pg.SqlState==PostgresErrorCodes.UniqueViolation){return Conflict();}
        catch(DbUpdateException){return Conflict();}
        catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    [HttpPost("starter-package-file")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(12*1024*1024)]
    public async Task<IActionResult> StorePackageFile([FromBody] StaffStarterPackageFileRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!StarterPackageFileCustody.Enabled||!auth.StarterArtworkDeliveryRequested||!auth.StarterServiceOfferRequested
            ||!auth.StarterPaymentReconciliationRequested||!auth.StaffCreativePreparationRequested
            ||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        var video=request.VideoRunId.HasValue||request.VideoSourceOutputId is not null
            ||request.VideoManifestSha256 is not null||request.VideoPreparation is not null;
        if(request.CampaignId==Guid.Empty||request.OfferId==Guid.Empty||request.EvidenceId==Guid.Empty
            ||!request.CurrentPaymentReviewed||!request.PrivateCopyApproved
            ||(request.SourceRunId.HasValue&&request.SourceCopyId.HasValue)
            ||request.OutputId is null||StarterPackageFileCustody.MediaType(request.OutputId) is null)return BadRequest();
        if(video){
            if(request.OutputId!="short_vertical_or_social_video"||request.VideoRunId is not Guid videoRun||videoRun==Guid.Empty
                ||request.VideoSourceOutputId is not ("static_or_carousel_creative_1" or "static_or_carousel_creative_2")
                ||request.VideoManifestSha256 is not {Length:64}||!CreatorCompensationProposal.ValidDocumentHash(request.VideoManifestSha256)
                ||request.VideoPreparation is null||!request.VideoPreparation.ReviewedAgainstApprovedBrief
                ||!StarterVideoManifest.ValidSpec(request.VideoPreparation.Spec)||request.ContentBase64 is not null
                ||request.SourceRunId.HasValue||request.SourceCopyId.HasValue)return BadRequest();
        }else if((request.SourceRunId.HasValue||request.SourceCopyId.HasValue
                ?request.SourceRunId==Guid.Empty||request.SourceCopyId==Guid.Empty||request.ContentBase64 is not null
                :request.ContentBase64 is not {Length:>0 and <=11184812})
            ||request.VideoRunId.HasValue||request.VideoSourceOutputId is not null||request.VideoManifestSha256 is not null
            ||request.VideoPreparation is not null)return BadRequest();
        byte[]? bytes=null;
        if(!video&&!request.SourceRunId.HasValue&&!request.SourceCopyId.HasValue)
            try{bytes=Convert.FromBase64String(request.ContentBase64!);}catch(FormatException){return BadRequest();}
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,request.OfferId,ct);
            if(accepted is null)return Conflict();
            var offer=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==request.OfferId,ct);
            var terms=StarterServiceOffer.Parse(offer.Detail);
            var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
            if(terms is null||progress.ReconciliationId is not Guid rid)return Conflict();
            var reconciliation=await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,rid,ct);
            if(reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId))return Conflict();
            var original=await StarterPackageEvidence.Recorded(db,terms,accepted,rid,ct);
            if(original is null)return Conflict();
            var revision=await StarterPackageEvidence.RecordedRevision(db,accepted,original,ct);
            var revised=revision is null?null:await StarterPackageEvidence.RecordedRevised(db,terms,accepted,rid,original,ct);
            if(revision is not null&&revised is null)return Conflict(new{error="Await revised handoff before storing current copies."});
            var current=revised??original;
            var output=current.Outputs.SingleOrDefault(x=>x.Id==request.OutputId);
            if(current.EvidenceId!=request.EvidenceId||current.ManifestSha256!=request.ManifestSha256||output is null)
                return Conflict(new{error="Exact current handoff required."});
            if(video){
                var receipt=await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
                if(receipt is null||!StarterArtworkDelivery.MatchesSignedReceipt(reconciliation,accepted.VersionId,request.CampaignId,receipt)
                    ||!await StarterPayerEvidence.Recorded(db,accepted,rid,receipt,ct))return Conflict(new{error="Exact signed payment and recorded payer evidence required."});
                if(revised is not null)return Conflict(new{error="Starter video revision requires a separately bound revision manifest."});
                var run=request.VideoRunId is Guid selectedVideoRun?await PaidStarterArtworkReview.FindRun(db,accepted,request.CampaignId,rid,request.VideoSourceOutputId!,selectedVideoRun,ct):null;
                var binding=run is null?null:PaidStarterExecution.Parse(run);
                if(run is null||run.Id!=request.VideoRunId||!PaidStarterArtworkReview.ValidArtwork(run)
                    ||!await PaidStarterArtworkReview.Passed(db,accepted,run,ct))return Conflict(new{error="Exact original PASS artwork required."});
                var grant=await CampaignImageAuthorization.Current(db,accepted.WorkspaceId,binding!.BriefId,ct,accepted.VersionId);
                if(grant is null||grant.CampaignDigest!=binding.CampaignDigest||grant.RecipeDigest!=binding.RecipeDigest
                    ||grant.ReceiptId!=binding.ConsentReceiptId)return Conflict(new{error="Current approved recipe and consent required."});
                var manifest=StarterVideoManifest.Build(accepted,run,request.VideoPreparation);
                if(manifest is null||manifest.SourceRunId!=request.VideoRunId
                    ||ControlledAiService.Hash(StarterVideoManifest.Serialize(manifest))!=request.VideoManifestSha256)
                    return Conflict(new{error="Exact current video manifest required."});
                await tx.CommitAsync(ct);await tx.DisposeAsync();
                // Network operations happen outside the database transaction.
                var payment=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(receipt,ct);
                if(!payment.Verified)return Conflict(new{error="Current settled payment readback required."});
                var status=await StarterFactoryVideoTransfer.Default.ReadStatus(manifest,ct);
                if(status is null||status.State!="RENDERED"||status.VideoSha256!=output.Sha256
                    ||status.VideoBytes is not int size||size>StarterPackageFileCustody.MaxBytes)
                    return Conflict(new{error="Exact rendered MP4 and matching package hash required."});
                bytes=await StarterFactoryVideoTransfer.Default.ReadVideo(manifest,status,ct);
                if(bytes is null||!StarterPackageFileCustody.Valid(output.Id,output.Sha256,bytes))
                    return Conflict(new{error="Private MP4 readback failed custody validation."});
                var paymentAfterReadback=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(receipt,ct);
                if(!paymentAfterReadback.Verified)return Conflict(new{error="Payment status changed or could not be reverified after MP4 retrieval."});
                await using var verifyTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                var verifyAccepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,request.OfferId,ct);
                if(verifyAccepted is null||verifyAccepted.AdvertiserId!=accepted.AdvertiserId||verifyAccepted.WorkspaceId!=accepted.WorkspaceId)return Conflict();
                var verifyProgress=await StarterServiceOffer.OrderProgressReference(db,verifyAccepted,request.CampaignId,ct);
                var verifyReconciliation=await StarterArtworkDelivery.Reconciliation(db,verifyAccepted.AdvertiserId,verifyAccepted.WorkspaceId,request.CampaignId,rid,ct);
                var verifyReceipt=verifyReconciliation is null||string.IsNullOrWhiteSpace(verifyReconciliation.RequestId)
                    ?null:await StarterArtworkDelivery.FindSignedReceipt(db,verifyReconciliation.RequestId,ct);
                if(verifyProgress.ReconciliationId!=rid||verifyReceipt is null
                    ||!StarterArtworkDelivery.MatchesSignedReceipt(verifyReconciliation!,verifyAccepted.VersionId,request.CampaignId,verifyReceipt)
                    ||!await StarterPayerEvidence.Recorded(db,verifyAccepted,rid,verifyReceipt,ct))return Conflict(new{error="Current order payment and payer evidence changed during retrieval."});
                var verifyOriginal=await StarterPackageEvidence.Recorded(db,terms,verifyAccepted,rid,ct);
                var verifyRevision=verifyOriginal is null?null:await StarterPackageEvidence.RecordedRevision(db,verifyAccepted,verifyOriginal,ct);
                var verifyRevised=verifyRevision is null||verifyOriginal is null?null:await StarterPackageEvidence.RecordedRevised(db,terms,verifyAccepted,rid,verifyOriginal,ct);
                var verifyCurrent=verifyRevised??verifyOriginal;
                var verifyOutput=verifyCurrent?.Outputs.SingleOrDefault(x=>x.Id==request.OutputId);
                if(verifyCurrent is null||verifyRevision is not null||verifyCurrent.EvidenceId!=request.EvidenceId
                    ||verifyCurrent.ManifestSha256!=request.ManifestSha256||verifyOutput?.Sha256!=status.VideoSha256)
                    return Conflict(new{error="Package evidence changed during private retrieval."});
                if(!await StarterPackageFileCustody.Store(verifyAccepted.VersionId,verifyCurrent.EvidenceId,output.Id,output.Sha256,bytes,ct))
                    return StatusCode(503);
                await verifyTx.CommitAsync(ct);
                return Ok(new{campaignId=request.CampaignId,offerId=request.OfferId,evidenceId=verifyCurrent.EvidenceId,
                    outputId=output.Id,sha256=output.Sha256,status="PRIVATE_COPY_STORED",deliveryExecuted=false,
                    factoryManifestSha256=request.VideoManifestSha256,qaReceiptSha256=status.QaReceiptSha256});
            }
            if(request.SourceRunId.HasValue){
                if(revised is not null||output.Id is not ("static_or_carousel_creative_1" or "static_or_carousel_creative_2"))return Conflict();
                var run=await PaidStarterArtworkReview.FindRun(db,accepted,request.CampaignId,rid,output.Id,request.SourceRunId.Value,ct);
                if(run is null||run.Id!=request.SourceRunId||run.OutputSha256!=output.Sha256
                    ||!await PaidStarterArtworkReview.Passed(db,accepted,run,ct))return Conflict(new{error="Exact generated output and PASS review required."});
                bytes=run.OutputImage;
            }
            if(request.SourceCopyId.HasValue){
                if(!StarterPackageCopySource.IsCopy(output.Id)||request.SourceCopyId!=StarterPackageCopySource.Id(current.EvidenceId,output.Id))return Conflict();
                var copy=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==request.SourceCopyId,ct);
                bytes=StarterPackageCopySource.Read(copy,accepted,current.EvidenceId,output.Id,output.Sha256);
            }
            if(bytes is null||!StarterPackageFileCustody.Valid(output.Id,output.Sha256,bytes))
                return Conflict(new{error="Exact original file exceeds custody capacity or failed verification; no truncation."});
            if(!await StarterPackageFileCustody.Store(accepted.VersionId,current.EvidenceId,output.Id,output.Sha256,bytes,ct))return StatusCode(503);
            await tx.CommitAsync(ct);
            return Ok(new{campaignId=request.CampaignId,offerId=request.OfferId,evidenceId=current.EvidenceId,outputId=output.Id,
                sha256=output.Sha256,status="PRIVATE_COPY_STORED",deliveryExecuted=false});
        }catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure){return Conflict();}
        catch(System.Data.Common.DbException){return StatusCode(503);}
    }

        [HttpPost("starter-package-evidence")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> RecordPackageEvidence([FromBody] StaffStarterPackageEvidenceRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested || !auth.StarterPaymentReconciliationRequested
            || !auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        var subject=User.FindFirst("sub")?.Value;
        if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        if(request.CampaignId==Guid.Empty || request.OfferId==Guid.Empty || request.ReconciliationId==Guid.Empty
            || !request.CurrentPaymentReviewed || !request.ActualHandoffReviewed)return BadRequest();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,request.CampaignId,request.OfferId,ct);
            if(accepted is null)return Conflict();
            var offer=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==request.OfferId,ct);
            var terms=StarterServiceOffer.Parse(offer.Detail);
            if(terms is null)return Conflict();
            var detail=StarterPackageEvidence.Canonical(terms,request.OfferId,request.ReconciliationId,request.Outputs);
            if(detail is null || detail.Length>2000)return BadRequest(new{error="Exact six distinct output hashes required for the current package."});
            var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,request.CampaignId,ct);
            if(progress.ReconciliationId!=request.ReconciliationId ||
                await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,request.CampaignId,request.ReconciliationId,ct) is null)
                return Conflict(new{error="Matching signed payment reconciliation required."});
            var revised=request.RevisionId.HasValue;
            if(!revised){
                var staticOutputs=request.Outputs!.Where(x=>x.Id.StartsWith("static_or_carousel_creative_",StringComparison.Ordinal)).ToArray();
                foreach(var output in staticOutputs){
                    var key=PaidStarterReservation.Key(accepted.VersionId,request.ReconciliationId,output.Id);
                    if(await db.ControlledAiRuns.AsNoTracking().AnyAsync(x=>x.WorkspaceId==accepted.WorkspaceId&&x.IdempotencyKey==key,ct)){
                        // The approved run: a PASSed correction retry, else the PASSed original.
                        var run=await PaidStarterArtworkReview.Approved(db,accepted,request.CampaignId,request.ReconciliationId,output.Id,ct);
                        if(run is null||run.OutputSha256!=output.Sha256||!await PaidStarterArtworkReview.Passed(db,accepted,run,ct))
                            return Conflict(new{error="Generated paid artwork requires exact PASS quality review and matching output hash."});
                    }
                }
            }
            if(revised){
                var original=await StarterPackageEvidence.Recorded(db,terms,accepted,request.ReconciliationId,ct);
                var revision=original is null?null:await StarterPackageEvidence.RecordedRevision(db,accepted,original,ct);
                if(original is null||revision is null||revision.RevisionId!=request.RevisionId
                    || ControlledAiService.Hash(detail)==original.ManifestSha256)return Conflict(new{error="A matching revision request and changed package are required."});
            }
            var action=revised?StarterPackageEvidence.RevisedAction:StarterPackageEvidence.Action;
            var id=revised?StarterPackageEvidence.RevisedId(request.OfferId):StarterPackageEvidence.Id(request.OfferId);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null && (prior.Detail!=detail || StarterPackageEvidence.Read(terms,accepted,request.ReconciliationId,prior,revised) is null))
                return Conflict(new{error="Existing immutable evidence differs; do not overwrite."});
            var row=prior??new WeddingPlannerAuditEvent{Id=id,AdvertiserId=accepted.AdvertiserId,WorkspaceId=accepted.WorkspaceId,
                Action=action,ActorType="OPERATOR",ActorLabel=subject,Outcome="REPORTED",Detail=detail,OccurredAt=DateTime.UtcNow};
            var copyInputs=request.ApprovedCopySets??[];
            if(copyInputs.Length>3||copyInputs.Any(x=>x is null||!StarterPackageCopySource.IsCopy(x.OutputId))
                ||copyInputs.Select(x=>x.OutputId).Distinct(StringComparer.Ordinal).Count()!=copyInputs.Length)return BadRequest(new{error="Distinct reviewed copy sets required."});
            foreach(var input in copyInputs){
                var hash=request.Outputs!.Single(x=>x.Id==input.OutputId).Sha256;
                var copyDetail=StarterPackageCopySource.Detail(id,input,hash);
                if(copyDetail is null)return BadRequest(new{error="Reviewed copy must match exact UTF-8 output hash and size."});
                var copyId=StarterPackageCopySource.Id(id,input.OutputId);
                var previous=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==copyId,ct);
                if(previous is not null&&(previous.Detail!=copyDetail||StarterPackageCopySource.Read(previous,accepted,id,input.OutputId,hash) is null))return Conflict();
                if(previous is null)db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=copyId,AdvertiserId=accepted.AdvertiserId,
                    WorkspaceId=accepted.WorkspaceId,Action=StarterPackageCopySource.Action,ActorType="OPERATOR",ActorLabel=subject,
                    Outcome="APPROVED",Detail=copyDetail,OccurredAt=DateTime.UtcNow});
            }
            if(prior is null)db.WeddingPlannerAuditEvents.Add(row);
            await db.SaveChangesAsync(ct);
            var readback=StarterPackageEvidence.Read(terms,accepted,request.ReconciliationId,row,revised)!;
            var copySources=await StarterPackageCopySource.Recorded(db,accepted,readback,ct);
            await tx.CommitAsync(ct);
            return Ok(new{campaignId=request.CampaignId,offerId=request.OfferId,copySources,packageEvidence=StarterPackageEvidence.Read(terms,accepted,request.ReconciliationId,row,revised),
                customerAcknowledged=false,deliveryExecuted=false,revenueRecognized=false});
        }catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure || pg.SqlState==PostgresErrorCodes.UniqueViolation){return Conflict();}
        catch(DbUpdateException){return Conflict();}
        catch(System.Data.Common.DbException){return StatusCode(503);}
    }

    // Append-only commercial provenance for one existing offer version (genuine customer vs test/fixture),
    // grounded in existing records or the configured owner's explicit evidence approval (StarterOfferProvenance).
    // Never edits the offer or its history. A reconciled (paid) offer cannot be recorded as a test.
    [HttpPost("starter-offer-provenance")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> OfferProvenance([FromBody] StaffStarterOfferProvenanceRequest request,
        [FromServices] IHostEnvironment host,[FromServices] IConfiguration config,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested || !auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(request.OfferId==Guid.Empty || request.Provenance is not (StarterOfferProvenance.Live or StarterOfferProvenance.Test) || !request.ProvenanceReviewed
            || request.OwnerEvidenceSha256 is not null && !StarterOfferProvenance.ValidEvidence(request.OwnerEvidenceSha256))return BadRequest();
        var subject=User.FindFirst("sub")!.Value;
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var offer=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==request.OfferId
                && x.Action==StarterServiceOffer.OfferAction && x.Outcome=="OFFERED" && x.ActorType=="OPERATOR",ct);
            var terms=StarterServiceOffer.Parse(offer?.Detail);
            if(offer is null || terms is null || offer.WorkspaceId is null || request.OfferId!=StarterServiceOffer.OfferId(terms.CampaignId,terms.CampaignDigest))
                return NotFound(new{error="Existing valid offer version required."});
            var binding=new StarterOfferProvenance.Binding(request.OfferId,terms.CampaignId,offer.AdvertiserId,offer.WorkspaceId.Value);
            var accepted=await StarterServiceOffer.CurrentAccepted(db,terms.CampaignId,request.OfferId,ct);
            var acceptance=accepted is null?null:await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==StarterServiceOffer.AcceptanceId(request.OfferId),ct);
            var owner=config["Runtime:GeminiMcp:OwnerSubject"];
            string basis,evidence;
            if(request.Provenance==StarterOfferProvenance.Live){
                // Grounded only in existing production records; never a test/sandbox host or a staff/test/owner acceptance.
                if(!host.IsProduction() || acceptance is null || request.OwnerEvidenceSha256 is not null
                    || auth.ApprovedTestSubjects.Contains(acceptance.ActorLabel,StringComparer.Ordinal)
                    || auth.ApprovedRegistrationOperatorSubjects.Contains(acceptance.ActorLabel,StringComparer.Ordinal)
                    || string.Equals(owner,acceptance.ActorLabel,StringComparison.Ordinal))
                    return Conflict(new{error="No existing production customer acceptance proves this offer is genuine."});
                basis=StarterOfferProvenance.CustomerBasis;evidence=StarterOfferProvenance.AcceptanceEvidence(binding,acceptance);
            }else{
                var prefix="quote:"+request.OfferId.ToString("N")+":";
                if(await db.WeddingPlannerAuditEvents.AnyAsync(x=>x.Action==AdvertiserOperatorReviewController.StarterReconciliationAction
                    && x.Detail!=null && x.Detail.StartsWith(prefix),ct))
                    return Conflict(new{error="A reconciled payment exists for this offer; it cannot be recorded as a test."});
                if(acceptance is not null && auth.ApprovedTestSubjects.Contains(acceptance.ActorLabel,StringComparer.Ordinal) && request.OwnerEvidenceSha256 is null){
                    basis=StarterOfferProvenance.TestSubjectBasis;evidence=StarterOfferProvenance.AcceptanceEvidence(binding,acceptance);
                }else if(!string.IsNullOrWhiteSpace(owner) && string.Equals(owner,subject,StringComparison.Ordinal) && request.OwnerEvidenceSha256 is not null){
                    basis=StarterOfferProvenance.OwnerBasis;evidence=request.OwnerEvidenceSha256;
                }else return Conflict(new{error="No existing record proves this is a test. Only the configured owner may approve it with private evidence."});
            }
            var id=StarterOfferProvenance.Id(request.OfferId);
            var detail=StarterOfferProvenance.Detail(binding,basis,evidence);
            var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(prior is not null){
                if(prior.Outcome!=request.Provenance || prior.Detail!=detail || StarterOfferProvenance.Read(binding,prior) is null)
                    return Conflict(new{error="A different provenance is already recorded for this offer and cannot be changed."});
                await tx.CommitAsync(ct);
                return Ok(new{offerId=request.OfferId,provenance=request.Provenance,basis,replay=true});
            }
            db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=binding.AdvertiserId,WorkspaceId=binding.WorkspaceId,
                Action=StarterOfferProvenance.Action,ActorType="OPERATOR",ActorLabel=subject,Outcome=request.Provenance,Detail=detail,OccurredAt=DateTime.UtcNow});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
            return Ok(new{offerId=request.OfferId,provenance=request.Provenance,basis,replay=false});
        }catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure || pg.SqlState==PostgresErrorCodes.UniqueViolation){return Conflict();}
        catch(DbUpdateException){return Conflict();}
    }

    [HttpPost("starter-offer")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Offer([FromBody] StaffStarterOfferRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested || !auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(request.CampaignId==Guid.Empty || request.WorkspaceId==Guid.Empty || request.BriefSha256 is not {Length:64}
            || request.Scope is not {Length:>0 and <=1000} || request.Terms is not {Length:>0 and <=700}
            || !request.ScopeAndTermsApproved || !request.TaxTreatmentApproved)return BadRequest();
        var scope=request.Scope.Trim();
        var terms=new StarterServiceOffer.Terms(request.CampaignId,request.BriefSha256,scope,request.Terms.Trim(),14900,"usd",StarterServiceOffer.VersionForScope(scope));
        var detail=StarterServiceOffer.Serialize(terms);
        if(StarterServiceOffer.Parse(detail) is null)return BadRequest(new{error="Complete scope and terms required (max 2000 serialized characters)."});
        var subject=User.FindFirst("sub")!.Value;
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var campaign=await db.Campaigns.AsNoTracking().Where(x=>x.Id==request.CampaignId && x.Status=="DRAFT" && x.AuthorityStatus=="UNVERIFIED"
                && x.AdvertiserOpportunity!=null && x.AdvertiserOpportunity.Status=="DRAFT" && x.AdvertiserOpportunity.AuthorityStatus=="UNVERIFIED"
                && x.AdvertiserOpportunity.AdvertiserProgram.Status=="DRAFT"
                && x.AdvertiserOpportunity.AdvertiserProgram.ExternalProgramId=="alpha:customer-campaign-draft:v1")
                .Select(x=>new{x.Name,Brief=x.AdvertiserOpportunity!.Description,AdvertiserId=x.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId}).SingleOrDefaultAsync(ct);
            if(campaign?.Brief is null || CampaignDigest(request.CampaignId,campaign.Name,campaign.Brief)!=request.BriefSha256
                || !await StarterServiceOffer.ActiveMember(db,campaign.AdvertiserId,null,ct)
                || !await db.WeddingPlannerWorkspaces.AnyAsync(x=>x.Id==request.WorkspaceId && x.AdvertiserId==campaign.AdvertiserId && x.IsPrimary && x.Status=="ACTIVE",ct))return Conflict();
            var id=StarterServiceOffer.OfferId(request.CampaignId,request.BriefSha256);
            var existing=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            // Preserve the exact previously stored bytes and acceptance hash on an idempotent legacy retry.
            if(existing is not null){
                var prior=StarterServiceOffer.Parse(existing.Detail);
                if(existing.Action!=StarterServiceOffer.OfferAction || existing.ActorType!="OPERATOR" || existing.Outcome!="OFFERED"
                    || existing.AdvertiserId!=campaign.AdvertiserId || existing.WorkspaceId!=request.WorkspaceId
                    || (existing.Detail!=detail && !(prior is not null && prior.PackageVersion is null
                        && prior == (terms with {PackageVersion=null}))))
                    return Conflict(new{error="Existing immutable offer differs; do not overwrite."});
                detail=existing.Detail!;
            }
            if(existing is null){
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=campaign.AdvertiserId,WorkspaceId=request.WorkspaceId,
                    Action=StarterServiceOffer.OfferAction,ActorType="OPERATOR",ActorLabel=subject,Outcome="OFFERED",Detail=detail,OccurredAt=DateTime.UtcNow});
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new{campaignId=request.CampaignId,offerId=id,offerSha256=ControlledAiService.Hash(detail),amountCents=14900,currency="usd",status="OFFERED",paymentAuthorized=false,release="HELD"});
        }catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure){return Conflict();}
        catch(DbUpdateException){return Conflict();}
    }

    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(16 * 1024)]
    public async Task<IActionResult> Prepare([FromBody] StaffCampaignPreparationRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!auth.StaffCreativePreparationRequested || !StaffCreativeReadinessController.IsStaff(User, auth))
            return StatusCode(403);
        if (request.CampaignId == Guid.Empty || request.BriefSha256 is not { Length: 64 }
            || request.BriefSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            || !request.OperatorReviewedCampaign)
            return BadRequest(new { error = "Exact campaign digest and explicit staff review required." });
        if (!ValidBrandAction(request))
            return BadRequest(new { error = "Invalid brand action. Confirmation requires explicit customer brand approval." });
        // A saved recipe is optional; if requested, all inputs must be provided.
        var saveRecipe = request.BrandDnaId.HasValue;
        if(request.RevisionReviewId.HasValue && (!saveRecipe || request.RevisionReviewId==Guid.Empty || request.PreviousBriefId is null || request.PreviousBriefId==Guid.Empty)
            || !request.RevisionReviewId.HasValue && request.PreviousBriefId.HasValue)
            return BadRequest(new {error="Exact previous brief and saved revision review required."});
        if (saveRecipe ? request.BrandDnaId == Guid.Empty || string.IsNullOrWhiteSpace(request.Family)
            || string.IsNullOrWhiteSpace(request.Headline) || string.IsNullOrWhiteSpace(request.Cta)
            : request.Family is not null || request.Headline is not null || request.Cta is not null)
            return BadRequest(new { error = "Provide an existing confirmed brand and complete production copy, or prepare only the workspace." });
        var draft = await db.Campaigns.AsNoTracking().Where(c => c.Id == request.CampaignId
            && c.Status == "DRAFT" && c.AuthorityStatus == "UNVERIFIED"
            && c.AdvertiserOpportunity != null
            && c.AdvertiserOpportunity.Status == "DRAFT" && c.AdvertiserOpportunity.AuthorityStatus == "UNVERIFIED"
            && c.AdvertiserOpportunity.AdvertiserProgram.Status == "DRAFT"
            && c.AdvertiserOpportunity.AdvertiserProgram.ExternalProgramId == "alpha:customer-campaign-draft:v1")
            .Select(c => new { c.Id, c.Name, Brief = c.AdvertiserOpportunity!.Description,
                AdvertiserId = c.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId })
            .SingleOrDefaultAsync(ct);
        if (draft is null || draft.Brief is null
            || CampaignDigest(draft.Id, draft.Name, draft.Brief) != request.BriefSha256)
            return NotFound(new { error = "Matching current campaign draft not found." });
        var eligible = await (from m in db.AdvertiserAccountMemberships.AsNoTracking()
            join r in db.AdvertiserRegistrationReceipts.AsNoTracking()
                on new { m.Subject, m.AdvertiserId } equals new { r.Subject, r.AdvertiserId }
            where m.AdvertiserId == draft.AdvertiserId && m.Status == "ACTIVE"
                && r.ProcessingConsent && r.TermsAccepted
                && r.PrivacyNoticeVersion == AdvertiserRegistrationController.PrivacyNoticeVersion
                && r.TermsVersion == AdvertiserRegistrationController.TermsVersion
            select m.Id).AnyAsync(ct);
        if (!eligible) return Conflict(new { error = "Active membership with current registration consent required." });
        var subject = User.FindFirst("sub")!.Value;
        try
        {
            var workspace = await planner.OpenPrimaryWorkspaceAsync(draft.AdvertiserId,
                "STAFF_CAMPAIGN_PREPARATION", draft.AdvertiserId.ToString("N"), true,
                null, "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct);
            if (workspace.AdvertiserId != draft.AdvertiserId || workspace.Status != "ACTIVE" || !workspace.IsPrimary)
                return Conflict(new { error = "Active primary workspace required." });
            var brand = await db.WeddingPlannerBrandDna.AsNoTracking()
                .Where(b => b.WorkspaceId == workspace.WorkspaceId)
                .OrderByDescending(b => b.Version).FirstOrDefaultAsync(ct);
            if (request.BrandAction is not null)
            {
                var confirm = request.BrandAction == "CONFIRM_DRAFT";
                var revision = await brands.AppendAsync(workspace, request.BrandFields, request.BrandExpectedVersion!.Value,
                    request.BrandIdempotencyKey, confirm, "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct);
                brand = await db.WeddingPlannerBrandDna.AsNoTracking().Where(b => b.WorkspaceId == workspace.WorkspaceId)
                    .OrderByDescending(b => b.Version).FirstOrDefaultAsync(ct);
                if (brand is null || brand.Id != revision.Revision.Id)
                    return Conflict(new { error = "Brand changed after the requested revision. Refresh before continuing." });
            }
            Guid? productionBriefId = null;
            string? recipeSha256 = null;
            string? recipeFamily = null, recipeHeadline = null, recipeCta = null;
            if (saveRecipe)
            {
                if (brand is null || brand.Status != "CONFIRMED" || brand.Id != request.BrandDnaId)
                    return Conflict(new { error = "Latest confirmed brand DNA required; no recipe created." });
                await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                var current=await CampaignRecipeRevision.ForCampaign(db.AcademyProductionBriefs.AsNoTracking()
                    .Where(x=>x.WorkspaceId==workspace.WorkspaceId),draft.Id,request.BriefSha256).FirstOrDefaultAsync(ct);
                var key=CampaignRecipeRevision.OriginalKey(draft.Id,request.BriefSha256);
                AcademyProductionReview? revision=null;
                if(request.RevisionReviewId is Guid reviewId){
                    key=CampaignRecipeRevision.Key(draft.Id,request.BriefSha256,reviewId);
                    // Permit exact replays only; never let a stale review fork a newer recipe.
                    var source=await db.AcademyProductionBriefs.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==request.PreviousBriefId
                        && x.WorkspaceId==workspace.WorkspaceId && x.BrandDnaId==brand.Id,ct);
                    if(source is null || !CampaignRecipeRevision.Matches(source.IdempotencyKey,draft.Id,request.BriefSha256)
                        || current is null || (current.Id!=source.Id && current.IdempotencyKey!=key))
                        return Conflict(new{error="The selected review is no longer the current recipe."});
                    var candidate=await db.AcademyProductionCandidates.AsNoTracking().Where(x=>x.BriefId==source.Id)
                        .OrderByDescending(x=>x.Version).FirstOrDefaultAsync(ct);
                    if(candidate is null)return Conflict();
                    revision=await db.AcademyProductionReviews.AsNoTracking().Where(x=>x.CandidateId==candidate.Id)
                        .OrderByDescending(x=>x.Version).FirstOrDefaultAsync(ct);
                    if(revision?.Id!=reviewId || revision.Decision!="REVISE" || string.IsNullOrWhiteSpace(revision.Repair))
                        return Conflict(new{error="Latest saved REVISE decision required."});
                    var generated=await db.ControlledAiRuns.AsNoTracking().AnyAsync(x=>x.WorkspaceId==workspace.WorkspaceId && x.BriefId==source.Id
                        && x.Kind=="IMAGE" && x.Status=="SUCCEEDED_PENDING_REVIEW" && x.CostStatus=="PROVIDER_REPORTED"
                        && x.OutputSha256==candidate.ImageSha256 && x.IdempotencyKey==CampaignImageAuthorization.RunKey(source.Id),ct);
                    if(!generated)return Conflict(new{error="Verified generated candidate required."});
                    if(await db.WeddingPlannerAuditEvents.AnyAsync(x=>x.WorkspaceId==workspace.WorkspaceId
                        && x.Action==StarterArtworkDelivery.ReleaseAction && x.Detail!=null && x.Detail.Contains(":"+candidate.Id.ToString("N")+":"),ct))
                        return Conflict(new{error="Artwork already released; use a separate order."});
                }else if(current is not null && current.IdempotencyKey!=key)
                    return Conflict(new{error="Use the latest reviewed revision instead of overwriting the original recipe."});
                var result = await production.CreateAsync(workspace,
                    new CreateProductionBrief(brand.Id, request.Family!, request.Headline!, request.Cta!, key),
                    "OPERATOR", subject, RequestCorrelation.Resolve(HttpContext), ct,revision);
                productionBriefId = result.Row.Id;
                recipeSha256 = result.Row.RecipeSha256;
                recipeFamily = result.Row.Family; recipeHeadline = result.Row.Headline; recipeCta = result.Row.Cta;
                await tx.CommitAsync(ct);
            }
            if (!saveRecipe && brand?.Status == "CONFIRMED")
            {
                var existingRecipe = await CampaignRecipeRevision.ForCampaign(db.AcademyProductionBriefs.AsNoTracking()
                    .Where(x=>x.WorkspaceId==workspace.WorkspaceId),draft.Id,request.BriefSha256)
                    .Where(x=>x.BrandDnaId==brand.Id).Select(x => new { x.Id, x.RecipeSha256, x.Family, x.Headline, x.Cta }).FirstOrDefaultAsync(ct);
                productionBriefId = existingRecipe?.Id;
                recipeSha256 = existingRecipe?.RecipeSha256;
                recipeFamily = existingRecipe?.Family; recipeHeadline = existingRecipe?.Headline; recipeCta = existingRecipe?.Cta;
            }
            object? currentOrder = null;
            if (auth.StarterServiceOfferRequested)
            {
                var offerId = StarterServiceOffer.OfferId(draft.Id,request.BriefSha256);
                var offer = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==offerId
                    && x.AdvertiserId==draft.AdvertiserId && x.WorkspaceId==workspace.WorkspaceId && x.Action==StarterServiceOffer.OfferAction
                    && x.ActorType=="OPERATOR" && x.Outcome=="OFFERED",ct);
                var terms=StarterServiceOffer.Parse(offer?.Detail);
                if (offer is not null && terms is not null && terms.CampaignId==draft.Id
                    && terms.CampaignDigest==request.BriefSha256)
                {
                    var accepted=await StarterServiceOffer.CurrentAccepted(db,draft.Id,offerId,ct);
                    var recorded=accepted is null ? null : await StarterServiceOffer.OrderProgressReference(db,accepted,draft.Id,ct);
                    var milestone=recorded?.Milestone ?? (await db.WeddingPlannerAuditEvents.AnyAsync(x=>x.Id==StarterServiceOffer.AcceptanceId(offerId),ct)
                            ? "REVIEW_REQUIRED" : "AWAITING_ACCEPTANCE");
                    var originalPackage=accepted is null?null:await StarterPackageEvidence.Recorded(db,terms,accepted,recorded?.ReconciliationId,ct);
                    var packageRevision=accepted is null||originalPackage is null?null:await StarterPackageEvidence.RecordedRevision(db,accepted,originalPackage,ct);
                    var revisedPackage=accepted is null||originalPackage is null||packageRevision is null||recorded?.ReconciliationId is not Guid rid
                        ?null:await StarterPackageEvidence.RecordedRevised(db,terms,accepted,rid,originalPackage,ct);
                    var currentPackage=revisedPackage??originalPackage;
                    var packageReceipt=accepted is null||currentPackage is null?null:await StarterPackageEvidence.RecordedReceipt(db,accepted,currentPackage,ct);
                    var packageApproval=accepted is null||currentPackage is null||packageReceipt is null||packageRevision is not null&&revisedPackage is null
                        ?null:await StarterOrderCompletion.RecordedApproval(db,accepted,currentPackage,packageReceipt,ct);
                    StarterOrderCompletion.Closure? packageClosure=null;
                    if(accepted is not null&&packageApproval is not null&&recorded?.ReconciliationId is Guid closeRec){
                        var closeId=StarterOrderCompletion.ClosureId(offerId);
                        var closeRow=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==closeId,ct);
                        packageClosure=StarterOrderCompletion.ReadClosure(accepted,closeRec,packageApproval,closeRow);
                    }
                    var paidArtwork=new List<object>();
                    Guid? paidConsentReceiptId=null;
                    if(accepted is not null&&recorded?.ReconciliationId is Guid paidRec&&StarterServiceOffer.Package(terms) is not null){
                        if(productionBriefId is Guid paidBrief){
                            var paidGrant=await CampaignImageAuthorization.Current(db,accepted.WorkspaceId,paidBrief,ct,accepted.VersionId);
                            paidConsentReceiptId=paidGrant?.ReceiptId;
                        }
                        foreach(var outputId in new[]{"static_or_carousel_creative_1","static_or_carousel_creative_2"}){
                          var original=await PaidStarterArtworkReview.Find(db,accepted,draft.Id,paidRec,outputId,ct);
                          var retryRun=original is null?null:await PaidStarterArtworkReview.FindRetry(db,accepted,draft.Id,paidRec,outputId,ct);
                          // Original first, then its one correction retry (Task 5), each with its own immutable QA.
                          foreach(var run in new[]{original,retryRun}.OfType<ControlledAiRun>()){
                            var binding=PaidStarterExecution.Parse(run)!;
                            var qaId=PaidStarterArtworkReview.Id(run.Id);
                            var qa=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==qaId,ct);
                            var assessment=PaidStarterArtworkReview.Read(qa,accepted,run);
                            // Task 5: evidence-backed correction plan (held, provider-free) and QA separation-of-duties evidence.
                            var correction=PaidStarterCorrectionPlan.For(assessment,qaId);
                            paidArtwork.Add(new{runId=run.Id,outputId,briefId=binding.BriefId,briefSha256=binding.CampaignDigest,
                                status=run.Status,artworkSha256=run.OutputSha256,qualityDecision=assessment?.Review.Decision,
                                rejectionCodes=assessment?.Review.RejectionCodes,
                                qaIndependence=assessment is null?null:PaidStarterCorrectionPlan.Independence(qa!,run),
                                // A plan is actionable only on the original and only while no retry exists (one retry per output).
                                correctionPlan=binding.RevisionRound==0?correction:null,
                                correctionPlanSha256=binding.RevisionRound==0&&correction is not null?PaidStarterCorrectionPlan.Sha256(correction):null,
                                revisionRound=binding.RevisionRound,retryOfRunId=binding.RetryOfRunId,
                                retryReserved=binding.RevisionRound==0&&retryRun is not null,
                                appliedCorrectionLines=binding.CorrectionLines,
                                reservedUsd=run.ReservedUsd,costStatus=run.CostStatus});
                          }
                        }
                    }
                    var copySources=accepted is not null&&currentPackage is not null?await StarterPackageCopySource.Recorded(db,accepted,currentPackage,ct):[];
                    currentOrder=new {paidArtwork,paidConsentReceiptId,copySources,offerId,offerSha256=ControlledAiService.Hash(offer.Detail!),scope=terms.Scope,packageRevision,packageApproval,packageClosure,packageRevisionDelivered=revisedPackage is not null,packageEvidence=revisedPackage??originalPackage,privateCopyAccessEnabled=StarterPackageFileCustody.Enabled&&auth.StarterArtworkDeliveryRequested&&auth.StarterPaymentReconciliationRequested,
                        terms=terms.TermsText,amountCents=14900,currency="usd",milestone,reconciliationId=recorded?.ReconciliationId,package=StarterServiceOffer.Package(terms)};
                }
            }
            return Ok(new { campaignId = draft.Id, briefSha256 = request.BriefSha256,
                workspaceId = workspace.WorkspaceId, brandDnaId = brand?.Id,currentOrder,
                brandStatus = brand?.Status ?? "NOT_PREPARED", productionBriefId, recipeSha256,
                recipeFields = productionBriefId.HasValue ? new { family = recipeFamily, headline = recipeHeadline, cta = recipeCta } : null,
                brandVersion = brand?.Version ?? 0,
                brandFields = brand is null ? null : new BrandDnaFields(brand.BrandName, brand.Niche, brand.Market,
                    brand.Language, brand.Colors, brand.Font, brand.Goals, brand.Restrictions),
                preparation = saveRecipe ? "RECIPE_SAVED" : request.BrandAction == "SAVE_DRAFT" ? "BRAND_DRAFT_SAVED"
                    : request.BrandAction == "CONFIRM_DRAFT" ? "BRAND_CONFIRMED" : "WORKSPACE_READY",
                customerProviderConsent = "NOT_COLLECTED", billingAuthorization = "NOT_GRANTED",
                providerCall = "NOT_REQUESTED", dispatchAuthorized = false, release = "HELD", delivery = "NOT_SENT" });
        }
        catch (WeddingPlannerNotFoundException) { return NotFound(); }
        catch (WeddingPlannerForbiddenException) { return StatusCode(403); }
        catch (WeddingPlannerConflictException) { return Conflict(new { error = "Preparation conflicts with existing state. Refresh before retrying." }); }
        catch (PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure || pg.SqlState==PostgresErrorCodes.UniqueViolation)
        { return Conflict(new { error = "Preparation changed concurrently. Refresh before retrying." }); }
        catch (DbUpdateException) { return Conflict(new { error = "Preparation changed concurrently. Refresh before retrying." }); }
        catch (InvalidOperationException) { return BadRequest(new { error = "Production preparation requirements not met." }); }
    }
}

public sealed record StaffCampaignPreparationRequest(Guid CampaignId, string BriefSha256,
    bool OperatorReviewedCampaign, Guid? BrandDnaId, string? Family, string? Headline, string? Cta,
    string? BrandAction = null, BrandDnaFields? BrandFields = null, int? BrandExpectedVersion = null,
    string? BrandIdempotencyKey = null, bool CustomerBrandApproved = false,
    Guid? PreviousBriefId = null,Guid? RevisionReviewId = null);

public sealed record StaffStarterOfferProvenanceRequest(Guid OfferId,string Provenance,string? OwnerEvidenceSha256,bool ProvenanceReviewed);
public sealed record StaffStarterOfferRequest(Guid CampaignId,string BriefSha256,Guid WorkspaceId,string Scope,string Terms,bool ScopeAndTermsApproved,bool TaxTreatmentApproved);

public sealed record StaffStarterCheckoutRequest(Guid CampaignId,Guid OfferId,bool MerchantPriceAndTaxVerified,bool NoPriorOrOpenPaymentVerified);

public sealed record StaffStarterPackageEvidenceRequest(Guid CampaignId,Guid OfferId,Guid ReconciliationId,StarterPackageEvidence.Output[]? Outputs,bool CurrentPaymentReviewed,bool ActualHandoffReviewed,Guid? RevisionId=null,StarterPackageCopySource.Input[]? ApprovedCopySets=null);

public sealed record StaffStarterPackageFileRequest(Guid CampaignId,Guid OfferId,Guid EvidenceId,string? ManifestSha256,string? OutputId,string? ContentBase64,bool CurrentPaymentReviewed,bool PrivateCopyApproved,Guid? SourceRunId=null,Guid? SourceCopyId=null,Guid? VideoRunId=null,string? VideoSourceOutputId=null,string? VideoManifestSha256=null,StarterVideoManifest.Request? VideoPreparation=null);

public sealed record StaffStarterClosureRequest(Guid CampaignId,Guid OfferId,Guid ReconciliationId,Guid ApprovalId,StarterOrderCompletion.Costs? Costs,string? EvidenceReference,bool AllActualCostsReviewed,bool CurrentPaymentReviewed,bool NoOpenDisputeOrRefundRequest,string? CountryCode=null,bool TerritoryVerified=false);
