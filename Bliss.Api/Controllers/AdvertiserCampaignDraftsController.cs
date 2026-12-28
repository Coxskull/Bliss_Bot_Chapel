using Bliss.Api.Operations;
using Bliss.Domain.CreativeAcademy;
using Bliss.Domain.WeddingPlanner;
using System.Security.Cryptography;
using System.Data;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Controllers;

// Customer draft intake only. Never creates placements, spend, creative jobs,
// verified commercial authority or outbound work.
[ApiController]
[Authorize]
[Route("api/advertisers/my-campaign-drafts")]
public sealed class AdvertiserCampaignDraftsController(BlissDbContext db, BlissAuthenticationOptions auth) : ControllerBase
{
    private const string Draft = "DRAFT";
    private const string Unverified = "UNVERIFIED";
    private const string DraftProgramMarker = "alpha:customer-campaign-draft:v1";

    private IQueryable<Guid> ActiveBusiness() => ActiveBusinessFor(db, auth, User);

    // Shared with the placement-offer dashboard so both use the identical membership and consent rule.
    public static IQueryable<Guid> ActiveBusinessFor(BlissDbContext db, BlissAuthenticationOptions auth, System.Security.Claims.ClaimsPrincipal User)
    {
        if (!auth.Enabled || !auth.SupabaseEnabled || !auth.AdvertiserSelfServiceRequested
            || !auth.AdvertiserCampaignDraftsRequested)
            return db.Advertisers.Where(x => false).Select(x => x.Id);

        var membershipLane = BlissAuthorization.CanResolveAdvertiserMembershipProfile(User, auth);
        var legacyLane = BlissAuthorization.TryResolveVerifiedAdvertiserId(User, auth, out var legacyId);
        var subject = User.FindFirst("sub")?.Value;
        if ((!membershipLane && !legacyLane) || string.IsNullOrWhiteSpace(subject))
            return db.Advertisers.Where(x => false).Select(x => x.Id);

        // Unlike the historical profile path, drafts ALWAYS require a registered,
        // live membership and original consent, even for an issuer-approved customer.
        return from m in db.AdvertiserAccountMemberships.AsNoTracking()
               join r in db.AdvertiserRegistrationReceipts.AsNoTracking()
                   on new { m.Subject, m.AdvertiserId } equals new { r.Subject, r.AdvertiserId }
               where m.Subject == subject && m.Status == "ACTIVE"
                   && (membershipLane || m.AdvertiserId == legacyId)
                   && r.ProcessingConsent && r.TermsAccepted
               select m.AdvertiserId;
    }

    // Compose predicates and ordering over mapped EF entities, not over a
    // constructed positional DTO. Project only at the final SQL boundary.
    private IQueryable<Campaign> OwnDrafts(Guid advertiserId) =>
        db.Campaigns.AsNoTracking().Where(c =>
            c.AdvertiserOpportunity != null
            && c.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId == advertiserId
            && c.AdvertiserOpportunity.AdvertiserProgram.ExternalProgramId == DraftProgramMarker
            && c.AdvertiserOpportunity.AdvertiserProgram.Status == Draft
            && c.AdvertiserOpportunity.Status == Draft
            && c.AdvertiserOpportunity.AuthorityStatus == Unverified
            && c.Status == Draft && c.AuthorityStatus == Unverified);

    private static IQueryable<CampaignDraftSummary> Summaries(IQueryable<Campaign> source) =>
        source.Select(c => new CampaignDraftSummary(c.Id, c.Name,
            c.AdvertiserOpportunity!.Description!, c.Status, c.CreatedAt));

    [HttpGet]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var allowed = ActiveBusiness();
        var id = await allowed.SingleOrDefaultAsync(ct);
        if (id == Guid.Empty) return StatusCode(403);
        return Ok(await Summaries(OwnDrafts(id).Where(_ => allowed.Contains(id))
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Take(50)).ToArrayAsync(ct));
    }

    // AGM-015 T02: the customer's own stated budget for ONE of its advertiser opportunities (the scope a quote is written
    // against), exact minor units in one currency, with that opportunity's market country. Same membership and consent
    // rule as drafts. The scope is an owned opportunity, or one of the caller's own drafts (its opportunity); the campaign
    // is kept as provenance. Append-only; the latest statement for the scope is current. Never a price.
    [HttpGet("budget")]
    public async Task<IActionResult> MyBudget([FromQuery] Guid? opportunityId, [FromQuery] Guid? campaignId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var id = await ActiveBusiness().SingleOrDefaultAsync(ct);
        if (id == Guid.Empty) return StatusCode(403);
        var (scoped, scopeError) = await BudgetOpportunityAsync(id, opportunityId, campaignId, ct);
        if (scopeError is not null) return scopeError;
        var opportunity = scoped!.Value;
        if (db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return StatusCode(503, new { error = "BUDGET_STATEMENTS_UNAVAILABLE" });
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        if (!await CustomerBudgetStatements.SchemaPresentAsync(connection, ct))
            return StatusCode(503, new { error = "BUDGET_STATEMENTS_UNAVAILABLE" });
        var latest = await CustomerBudgetStatements.LatestAsync(connection, null, id, opportunity, ct);
        // "stated" is always present: the API omits null members, so "no budget" is explicit rather than a missing field.
        return Ok(new { stated = latest is not null, budget = latest is null ? null : BudgetView(latest) });
    }

    [HttpPost("budget")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> StateBudget([FromBody] CustomerBudgetStatementRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var subject = User.FindFirst("sub")?.Value;
        var id = await ActiveBusiness().SingleOrDefaultAsync(ct);
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        if (request.IdempotencyKey is not { Length: >= 8 and <= 128 } key || key != key.Trim())
            return BadRequest(new { error = "IDEMPOTENCY_KEY_REQUIRED" });
        if (!CustomerBudgetStatements.TryParse(request.Amount, request.Currency, out var minor, out var exponent, out var refusal))
            return BadRequest(new { error = refusal });
        var (scoped, scopeError) = await BudgetOpportunityAsync(id, request.OpportunityId, request.CampaignId, ct);
        if (scopeError is not null) return scopeError;
        var opportunityId = scoped!.Value;
        // Market: the opportunity's recorded market country when it has one (a different stated market is refused);
        // a customer draft records none, so the customer states where the campaign runs. The desk compares it with the
        // quote's market and reports a mismatch; it is never inferred from the business registration.
        static bool Iso2(string? c) => c is { Length: 2 } && c.All(char.IsAsciiLetterUpper);
        var recorded = await OwnOpportunity(id, opportunityId).Select(o => o.MarketCountryCode).SingleAsync(ct);
        var stated = request.MarketCountry?.Trim().ToUpperInvariant();
        if (stated is not null && !Iso2(stated)) return BadRequest(new { error = "MARKET_COUNTRY_INVALID" });
        string country;
        if (Iso2(recorded))
        {
            if (stated is not null && stated != recorded) return Conflict(new { error = "MARKET_COUNTRY_MISMATCH" });
            country = recorded!;
        }
        else if (stated is not null) country = stated;
        else return BadRequest(new { error = "MARKET_COUNTRY_REQUIRED" });
        if (db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return StatusCode(503, new { error = "BUDGET_STATEMENTS_UNAVAILABLE" });
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        if (!await CustomerBudgetStatements.SchemaPresentAsync(connection, ct))
            return StatusCode(503, new { error = "BUDGET_STATEMENTS_UNAVAILABLE" });
        var (outcome, statement) = await CustomerBudgetStatements.StateAsync(connection,
            new CustomerBudgetStatements.Scope(id, opportunityId, country, request.CampaignId), minor,
            request.Currency!.Trim().ToUpperInvariant(), exponent, subject, key, ct);
        return outcome switch
        {
            CustomerBudgetStatements.Outcome.Created => StatusCode(201, new { budget = BudgetView(statement!), replay = false }),
            CustomerBudgetStatements.Outcome.Replay => Ok(new { budget = BudgetView(statement!), replay = true }),
            _ => Conflict(new { error = "IDEMPOTENCY_KEY_REUSED" })
        };
    }

    // The budget scope is one of the caller's own opportunities: given directly, or resolved from one of its own drafts
    // (the draft's opportunity). When both are given they must agree. Never another advertiser's record.
    private async Task<(Guid? Opportunity, IActionResult? Error)> BudgetOpportunityAsync(Guid advertiserId, Guid? opportunityId,
        Guid? campaignId, CancellationToken ct)
    {
        if (opportunityId == Guid.Empty || campaignId == Guid.Empty || opportunityId is null && campaignId is null)
            return (null, BadRequest(new { error = "OPPORTUNITY_SCOPE_REQUIRED" }));
        if (campaignId is Guid campaign)
        {
            var draftOpportunity = await OwnDrafts(advertiserId).Where(c => c.Id == campaign)
                .Select(c => c.AdvertiserOpportunityId).SingleOrDefaultAsync(ct);
            if (draftOpportunity is not Guid resolved || opportunityId is Guid given && given != resolved)
                return (null, NotFound(new { error = "CAMPAIGN_DRAFT_NOT_FOUND" }));
            opportunityId = resolved;
        }
        if (!await OwnOpportunity(advertiserId, opportunityId!.Value).AnyAsync(ct))
            return (null, NotFound(new { error = "OPPORTUNITY_NOT_FOUND" }));
        return (opportunityId, null);
    }

    private IQueryable<AdvertiserOpportunity> OwnOpportunity(Guid advertiserId, Guid opportunityId) =>
        db.AdvertiserOpportunities.AsNoTracking().Where(o => o.Id == opportunityId && o.AdvertiserProgram.AdvertiserId == advertiserId);

    private static object BudgetView(CustomerBudgetStatements.Statement s) => new
    {
        id = s.Id, opportunityId = s.OpportunityId, marketCountry = s.MarketCountryCode, campaignId = s.CampaignId,
        amountMinor = s.AmountMinor, currency = s.CurrencyCode, currencyExponent = s.CurrencyExponent, statedAt = s.StatedAt,
        source = CustomerBudgetStatements.Source
    };

    // Source-only export of a customer-owned DRAFT to the existing offline
    // image/Factory QA workflow. This is data, not an executable AI instruction.
    // No customer-provided ID can select another advertiser's campaign.
    // Pure decision, kept separate for tests: only the accepting customer, only after instructions are recorded,
    // never once a signed payment notification exists (then: received, awaiting reconciliation; do not pay again),
    // and never while the restricted payment readback is unconfigured (ALPHA could not verify the payment).
    // A received notification stays visible even when readback is unconfigured.
    public static (string? PaymentUrl,bool NotificationReceived) CustomerPayment(string milestone,bool acceptingCustomer,
        bool paymentReadbackConfigured,bool signedNotificationExists,Guid offerId)=>
        milestone!="PAYMENT_INSTRUCTIONS_RECORDED"||!acceptingCustomer||offerId==Guid.Empty?(null,false)
        :signedNotificationExists?(null,true)
        :paymentReadbackConfigured?(StaffCreativePreparationController.CheckoutInstructions(offerId),false):(null,false);

    [HttpPost("starter-offer")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> StarterOffer([FromBody] CustomerStarterOfferRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StarterServiceOfferRequested || request.CampaignId==Guid.Empty || request.Action is not ("STATUS" or "ACCEPT" or "ACK_PACKAGE" or "REQUEST_PACKAGE_REVISION" or "DOWNLOAD_PACKAGE_OUTPUT" or "APPROVE_PACKAGE" or "VERIFY_PAYMENT_IDENTITY"))return StatusCode(403);
        var subject=User.FindFirst("sub")?.Value;
        if(string.IsNullOrWhiteSpace(subject))return StatusCode(403);
        try{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var advertiserId=await ActiveBusiness().SingleOrDefaultAsync(ct);
            if(advertiserId==Guid.Empty || !await StarterServiceOffer.ActiveMember(db,advertiserId,subject,ct))return StatusCode(403);
            var draft=await Summaries(OwnDrafts(advertiserId).Where(x=>x.Id==request.CampaignId)).SingleOrDefaultAsync(ct);
            if(draft is null)return NotFound();
            if(StaffCreativePreparationController.BoundCampaignDigest(draft.CampaignId,draft.Name,draft.Brief) is not string digest)return NotFound();
            var offerId=StarterServiceOffer.OfferId(draft.CampaignId,digest);
            var offer=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==offerId && x.AdvertiserId==advertiserId
                && x.Action==StarterServiceOffer.OfferAction && x.ActorType=="OPERATOR" && x.Outcome=="OFFERED",ct);
            var terms=StarterServiceOffer.Parse(offer?.Detail);
            if(offer is null || terms is null || terms.CampaignId!=draft.CampaignId || terms.CampaignDigest!=digest
                || offer.ActorLabel==subject || offer.WorkspaceId is null
                || !await db.WeddingPlannerWorkspaces.AnyAsync(x=>x.Id==offer.WorkspaceId && x.AdvertiserId==advertiserId && x.IsPrimary && x.Status=="ACTIVE",ct))return NotFound();
            var sha=ControlledAiService.Hash(offer.Detail!);
            if(request.Action=="ACCEPT"){
                if(request.OfferId!=offerId || request.OfferSha256!=sha || !request.AcceptedExactTerms)return Conflict();
                var id=StarterServiceOffer.AcceptanceId(offerId);
                var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
                if(prior is not null && (prior.ActorLabel!=subject || prior.Detail!=sha || prior.Action!=StarterServiceOffer.AcceptAction
                    || prior.AdvertiserId!=advertiserId || prior.WorkspaceId!=offer.WorkspaceId || prior.Outcome!="ACCEPTED"))return Conflict();
                if(prior is null){
                    // #891: no NEW acceptance of a fixed-price offer (an identical prior acceptance still replays).
                    if(auth.LegacyStarterIssuanceRetired)return StatusCode(StatusCodes.Status410Gone,LegacyStarterIssuance.Refusal);
                    db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=offer.WorkspaceId,
                        Action=StarterServiceOffer.AcceptAction,ActorType="ADVERTISER",ActorLabel=subject,Outcome="ACCEPTED",Detail=sha,OccurredAt=DateTime.UtcNow});
                    await db.SaveChangesAsync(ct);
                }
            }
            var accepted=await StarterServiceOffer.CurrentAccepted(db,draft.CampaignId,offerId,ct);
            var progress = accepted is null ? null : await StarterServiceOffer.OrderProgressReference(db,accepted,draft.CampaignId,ct);
            if(request.Action=="VERIFY_PAYMENT_IDENTITY")
            {
                if(!auth.StarterPaymentReconciliationRequested)return StatusCode(403);
                var email=StarterPayerEvidence.VerifiedEmail(User);
                if(email is null||accepted is null||StarterServiceOffer.Package(terms) is null
                    ||request.OfferId!=offerId||request.OfferSha256!=sha||progress?.ReconciliationId is not Guid recId)
                    return Conflict(new{error="Verified signed-in accepting customer and reconciled current order required."});
                var acceptance=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==StarterServiceOffer.AcceptanceId(offerId),ct);
                if(acceptance.ActorLabel!=subject)return StatusCode(403);
                var reconciliation=await StarterArtworkDelivery.Reconciliation(db,advertiserId,accepted.WorkspaceId,draft.CampaignId,recId,ct);
                if(reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId))return Conflict();
                var receipt=await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
                if(receipt is null||!StarterArtworkDelivery.MatchesSignedReceipt(reconciliation,offerId,draft.CampaignId,receipt))return Conflict();
                await tx.CommitAsync(ct);await tx.DisposeAsync();
                var payment=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().Read(receipt,ct,email);
                if(!payment.Verified||!payment.PayerMatched)return Conflict(new{error="Current payment or payer email match unavailable. Contact ALPHA support."});
                // Revalidate local ownership and immutable receipt after remote reads.
                await using var verifyTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                var current=await StarterServiceOffer.CurrentAccepted(db,draft.CampaignId,offerId,ct);
                var currentProgress=current is null?null:await StarterServiceOffer.OrderProgressReference(db,current,draft.CampaignId,ct);
                if(current!=accepted||currentProgress?.ReconciliationId!=recId
                    ||await StarterArtworkDelivery.Reconciliation(db,advertiserId,accepted.WorkspaceId,draft.CampaignId,recId,ct) is null)return Conflict();
                var currentAcceptance=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==StarterServiceOffer.AcceptanceId(offerId),ct);
                if(currentAcceptance.ActorLabel!=subject)return StatusCode(403);
                var id=StarterPayerEvidence.Id(offerId,recId);
                var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
                if(prior is not null&&!StarterPayerEvidence.Matches(prior,accepted,recId,receipt,subject))return Conflict();
                if(prior is null){
                    db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=accepted.WorkspaceId,
                        Action=StarterPayerEvidence.Action,ActorType="ADVERTISER",ActorLabel=subject,Outcome="MATCHED_AT_READ_TIME",
                        Detail=StarterPayerEvidence.Detail(offerId,recId,receipt),OccurredAt=DateTime.UtcNow});
                    await db.SaveChangesAsync(ct);
                }
                await verifyTx.CommitAsync(ct);
                return Ok(new{campaignId=draft.CampaignId,offerId,reconciliationId=recId,payerMatchRecorded=true,payerMatchedAt=payment.VerifiedAt,
                    currentStripeStatusVerified=true,cardholderIdentityVerified=false,paymentAuthorized=false,dispatchAuthorized=false,release="HELD"});
            }
            var orderProgress=progress?.Milestone??"AWAITING_ACCEPTANCE";
            var packageEvidence=accepted is null ? null : await StarterPackageEvidence.Recorded(db,terms,accepted,progress?.ReconciliationId,ct);
            var originalPackage=packageEvidence;
            var revision=accepted is null||originalPackage is null?null:await StarterPackageEvidence.RecordedRevision(db,accepted,originalPackage,ct);
            var revisedPackage=revision is null||accepted is null||originalPackage is null||progress?.ReconciliationId is not Guid revisionReconciliation
                ?null:await StarterPackageEvidence.RecordedRevised(db,terms,accepted,revisionReconciliation,originalPackage,ct);
            if(revisedPackage is not null)packageEvidence=revisedPackage;
            if(request.Action=="REQUEST_PACKAGE_REVISION"){
                if(await db.WeddingPlannerAuditEvents.AnyAsync(x=>x.Id==StarterOrderCompletion.ApprovalId(offerId),ct))return Conflict(new{error="Final approval is recorded; contact support for further changes."});
                if(accepted is null||originalPackage is null||revisedPackage is not null||request.OfferId!=offerId||request.OfferSha256!=sha
                    ||request.PackageEvidenceId!=originalPackage.EvidenceId||request.PackageManifestSha256!=originalPackage.ManifestSha256
                    ||progress?.ReconciliationId is not Guid paidId
                    ||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,draft.CampaignId,paidId,ct) is null)
                    return Conflict(new{error="Current original package and matching reconciliation required."});
                var detail=StarterPackageEvidence.RevisionDetail(originalPackage,request.RevisionFeedback);
                if(detail is null||detail.Length>2000)return BadRequest(new{error="Provide 1–400 characters of revision feedback."});
                var handoff=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==originalPackage.EvidenceId,ct);
                if(handoff.ActorLabel==subject)return StatusCode(403);
                var id=StarterPackageEvidence.RevisionId(offerId);
                var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
                if(prior is not null&&(prior.ActorLabel!=subject||prior.Detail!=detail||StarterPackageEvidence.ReadRevision(accepted,originalPackage,prior) is null))
                    return Conflict(new{error="One included revision already requested."});
                var record=prior??new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=accepted.WorkspaceId,
                    Action=StarterPackageEvidence.RevisionAction,ActorType="ADVERTISER",ActorLabel=subject,Outcome="REQUESTED",Detail=detail,OccurredAt=DateTime.UtcNow};
                if(prior is null){db.WeddingPlannerAuditEvents.Add(record);await db.SaveChangesAsync(ct);}
                revision=StarterPackageEvidence.ReadRevision(accepted,originalPackage,record);
            }
            if(request.Action=="DOWNLOAD_PACKAGE_OUTPUT"){
                if(!StarterPackageFileCustody.Enabled||!auth.StarterArtworkDeliveryRequested||!auth.StarterPaymentReconciliationRequested)return StatusCode(403);
                if(accepted is null||packageEvidence is null||request.OfferId!=offerId||request.OfferSha256!=sha
                    ||request.PackageEvidenceId!=packageEvidence.EvidenceId||request.PackageManifestSha256!=packageEvidence.ManifestSha256
                    ||revision is not null&&revisedPackage is null||progress?.ReconciliationId is not Guid deliveryRec
                    ||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,draft.CampaignId,deliveryRec,ct) is null)
                    return Conflict(new{error="Current package and matching reconciliation required."});
                var output=packageEvidence.Outputs.SingleOrDefault(x=>x.Id==request.PackageOutputId);
                if(output is null)return NotFound();
                // AGM-019-T10 release guard: delivery is the release point, so the reconciled payment
                // must still be settled with no refund or dispute at this moment. The live read runs
                // outside the database transaction; ownership and reconciliation are re-checked after it.
                var deliveryReconciliation=await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,draft.CampaignId,deliveryRec,ct);
                var deliveryReceipt=deliveryReconciliation is null||string.IsNullOrWhiteSpace(deliveryReconciliation.RequestId)?null
                    :await StarterArtworkDelivery.FindSignedReceipt(db,deliveryReconciliation.RequestId,ct);
                if(deliveryReceipt is null)return Conflict(new{error=StarterLivePaymentReadback.DeliveryHeldMessage});
                var beforeStripeRead=StarterDeliveryRevalidation.Of(packageEvidence,revision is not null&&revisedPackage is null,output.Id,deliveryReceipt);
                if(!StarterDeliveryRevalidation.Deliverable(beforeStripeRead))return Conflict(new{error="Current package and matching reconciliation required."});
                await tx.CommitAsync(ct);await tx.DisposeAsync();
                var paymentNow=await HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>().ReadCurrent(deliveryReceipt,ct);
                if(!StarterLivePaymentReadback.DeliveryAllowed(paymentNow))return Conflict(new{error=StarterLivePaymentReadback.DeliveryHeldMessage,release="HELD"});
                await using var deliveryTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                // Re-read everything that decides what is delivered; any concurrent supersession refuses.
                var stillAccepted=await StarterServiceOffer.CurrentAccepted(db,draft.CampaignId,offerId,ct);
                var stillProgress=stillAccepted is null?null:await StarterServiceOffer.OrderProgressReference(db,stillAccepted,draft.CampaignId,ct);
                var stillReconciliation=stillAccepted is null||stillProgress?.ReconciliationId!=deliveryRec?null
                    :await StarterArtworkDelivery.Reconciliation(db,stillAccepted.AdvertiserId,stillAccepted.WorkspaceId,draft.CampaignId,deliveryRec,ct);
                if(stillAccepted!=accepted||stillReconciliation is null||string.IsNullOrWhiteSpace(stillReconciliation.RequestId))
                    return Conflict(new{error="Current package and matching reconciliation required."});
                var stillReceipt=await StarterArtworkDelivery.FindSignedReceipt(db,stillReconciliation.RequestId,ct);
                var stillOriginal=await StarterPackageEvidence.Recorded(db,terms,stillAccepted,deliveryRec,ct);
                var stillRevision=stillOriginal is null?null:await StarterPackageEvidence.RecordedRevision(db,stillAccepted,stillOriginal,ct);
                var stillRevised=stillRevision is null||stillOriginal is null?null
                    :await StarterPackageEvidence.RecordedRevised(db,terms,stillAccepted,deliveryRec,stillOriginal,ct);
                var afterStripeRead=StarterDeliveryRevalidation.Of(stillRevised??stillOriginal,stillRevision is not null&&stillRevised is null,output.Id,stillReceipt);
                if(!StarterDeliveryRevalidation.StillCurrent(beforeStripeRead,afterStripeRead))
                    return Conflict(new{error="The package changed while payment was being checked. Refresh and try again."});
                var bytes=await StarterPackageFileCustody.Read(offerId,packageEvidence.EvidenceId,output.Id,output.Sha256,ct);
                if(bytes is null)return NotFound(new{error="Private copy unavailable. Contact ALPHA support."});
                const string downloadAction="STARTER_PACKAGE_OUTPUT_DOWNLOAD_REQUESTED";
                var detail=$"{packageEvidence.EvidenceId:N}:{output.Id}:{output.Sha256}";
                var id=StarterArtworkDelivery.StableId(downloadAction,detail+":"+subject);
                var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
                if(prior is not null&&(prior.AdvertiserId!=advertiserId||prior.WorkspaceId!=accepted.WorkspaceId||prior.ActorType!="ADVERTISER"
                    ||prior.ActorLabel!=subject||prior.Action!=downloadAction||prior.Outcome!="REQUESTED"||prior.Detail!=detail))return Conflict();
                if(prior is null){
                    db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=accepted.WorkspaceId,
                        Action=downloadAction,ActorType="ADVERTISER",ActorLabel=subject,Outcome="REQUESTED",Detail=detail,OccurredAt=DateTime.UtcNow});
                    await db.SaveChangesAsync(ct);
                }
                await deliveryTx.CommitAsync(ct);
                Response.Headers["X-Content-Type-Options"]="nosniff";
                return File(bytes,StarterPackageFileCustody.MediaType(output.Id)!,"alpha-"+output.Id+StarterPackageFileCustody.Extension(output.Id));
            }
            StarterPackageEvidence.Receipt? packageReceipt=null;
            if(accepted is not null && packageEvidence is not null)
                packageReceipt=await StarterPackageEvidence.RecordedReceipt(db,accepted,packageEvidence,ct);
            if(request.Action=="ACK_PACKAGE"){
                if(accepted is null || packageEvidence is null || revision is not null&&revisedPackage is null || request.OfferId!=offerId || request.OfferSha256!=sha
                    || request.PackageEvidenceId!=packageEvidence.EvidenceId || request.PackageManifestSha256!=packageEvidence.ManifestSha256
                    || request.ConfirmedPackageReceipt!=true || progress?.ReconciliationId is not Guid reconciliationId
                    || await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,draft.CampaignId,reconciliationId,ct) is null)
                    return Conflict(new{error="Current accepted order, exact package manifest and explicit receipt confirmation required."});
                var handoff=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==packageEvidence.EvidenceId,ct);
                if(handoff.ActorLabel==subject)return StatusCode(403);
                var id=StarterPackageEvidence.ReceiptId(packageEvidence.EvidenceId);
                var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
                if(prior is not null && (prior.ActorLabel!=subject || StarterPackageEvidence.ReadReceipt(accepted,packageEvidence,prior) is null))return Conflict();
                var receipt=prior??new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=accepted.WorkspaceId,
                    Action=StarterPackageEvidence.AcknowledgeAction,ActorType="ADVERTISER",ActorLabel=subject,Outcome="ACKNOWLEDGED",
                    Detail=StarterPackageEvidence.ReceiptDetail(packageEvidence),OccurredAt=DateTime.UtcNow};
                if(prior is null){db.WeddingPlannerAuditEvents.Add(receipt);await db.SaveChangesAsync(ct);}
                packageReceipt=StarterPackageEvidence.ReadReceipt(accepted,packageEvidence,receipt);
            }
            StarterOrderCompletion.Approval? packageApproval=null;
            if(accepted is not null&&packageEvidence is not null&&packageReceipt is not null&&(revision is null||revisedPackage is not null))
                packageApproval=await StarterOrderCompletion.RecordedApproval(db,accepted,packageEvidence,packageReceipt,ct);
            if(request.Action=="APPROVE_PACKAGE"){
                if(accepted is null||packageEvidence is null||packageReceipt is null||revision is not null&&revisedPackage is null
                    ||request.OfferId!=offerId||request.OfferSha256!=sha||request.PackageEvidenceId!=packageEvidence.EvidenceId
                    ||request.PackageManifestSha256!=packageEvidence.ManifestSha256||request.PackageReceiptId!=packageReceipt.ReceiptId
                    ||request.ConfirmedFinalApproval!=true||progress?.ReconciliationId is not Guid finalRec
                    ||await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,draft.CampaignId,finalRec,ct) is null)
                    return Conflict(new{error="Current acknowledged package and matching reconciliation required."});
                var receiptRow=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==packageReceipt.ReceiptId,ct);
                var handoffRow=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==packageEvidence.EvidenceId,ct);
                if(receiptRow.ActorLabel!=subject||handoffRow.ActorLabel==subject)return StatusCode(403);
                var id=StarterOrderCompletion.ApprovalId(offerId);
                var detail=StarterOrderCompletion.ApprovalDetail(packageEvidence,packageReceipt);
                var prior=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
                if(prior is not null&&(prior.ActorLabel!=subject||StarterOrderCompletion.ReadApproval(accepted,packageEvidence,packageReceipt,prior) is null))return Conflict();
                var approval=prior??new WeddingPlannerAuditEvent{Id=id,AdvertiserId=advertiserId,WorkspaceId=accepted.WorkspaceId,
                    Action=StarterOrderCompletion.ApprovalAction,ActorType="ADVERTISER",ActorLabel=subject,Outcome="APPROVED",Detail=detail,OccurredAt=DateTime.UtcNow};
                if(prior is null){db.WeddingPlannerAuditEvents.Add(approval);await db.SaveChangesAsync(ct);}
                packageApproval=StarterOrderCompletion.ReadApproval(accepted,packageEvidence,packageReceipt,approval);
            }
            // AGM-019-T10 customer tracking: one derived stage from the evidence above; authorizes nothing.
            var currentPackageSettled=revision is null||revisedPackage is not null;
            // A render exception row for this order, or any exception row that cannot be read, holds production review.
            var productionExceptionHeld=false;
            if(accepted is not null){
                var exceptionRows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Action==StarterRenderException.Action
                    &&x.AdvertiserId==accepted.AdvertiserId&&x.WorkspaceId==accepted.WorkspaceId).Take(20).ToArrayAsync(ct);
                productionExceptionHeld=exceptionRows.Any(x=>StarterRenderException.Read(x,accepted.AdvertiserId,accepted.WorkspaceId) is not {} r||r.OfferId==offerId);
            }
            var fulfillment=StarterFulfillmentStage.Derive(new(accepted is not null,orderProgress,originalPackage is not null,revision is not null,
                revisedPackage is not null,packageReceipt is not null&&currentPackageSettled,packageApproval is not null&&currentPackageSettled,productionExceptionHeld));
            var creativeProgress = "NOT_AVAILABLE";
            if (auth.AdvertiserCreativeProviderConsentRequested && auth.AdvertiserCreativeArtworkRequested)
            {
                var prepared = await CampaignRecipeRevision.ForCampaign(db.AcademyProductionBriefs.AsNoTracking()
                    .Where(x => x.WorkspaceId == offer.WorkspaceId), draft.CampaignId, digest).FirstOrDefaultAsync(ct);
                creativeProgress = "AWAITING_RECIPE";
                if (prepared is not null && CampaignRecipeRevision.Matches(prepared.IdempotencyKey, draft.CampaignId, digest))
                {
                    creativeProgress = "RECIPE_RECORDED";
                    var grant = await CampaignImageAuthorization.Current(db, prepared.WorkspaceId, prepared.Id, ct);
                    if (grant is not null && grant.CampaignId == draft.CampaignId && grant.CampaignDigest == digest)
                    {
                        creativeProgress = "CONSENT_RECORDED";
                        var run = await db.ControlledAiRuns.AsNoTracking().Where(x => x.WorkspaceId == prepared.WorkspaceId
                            && x.BriefId == prepared.Id && x.IdempotencyKey == CampaignImageAuthorization.RunKey(prepared.Id)
                            && x.Kind == "IMAGE").Select(x => new { x.Status, x.InputSnapshotJson, x.InputSha256,
                                x.Id, x.OutputSha256, x.Model, x.Provider, HasOutput = x.OutputImage != null }).SingleOrDefaultAsync(ct);
                        if (run is not null && run.Model == ProviderConsentModel
                            && string.Equals(run.Provider, "OpenAI", StringComparison.OrdinalIgnoreCase)
                            && ControlledAiService.Hash(run.InputSnapshotJson) == run.InputSha256
                            && CampaignImageAuthorization.ProviderInput(run.InputSnapshotJson, grant) is not null)
                        {
                            creativeProgress = run.Status == "SUCCEEDED_PENDING_REVIEW" && run.HasOutput
                                ? "IMAGE_RECORDED_PENDING_REVIEW" : "IMAGE_RUN_RECORDED";
                            // Recorded milestones only. Artwork access, payment reconciliation and
                            // final delivery remain subject to their existing independent checks.
                            if (creativeProgress == "IMAGE_RECORDED_PENDING_REVIEW")
                            {
                                var candidate = await db.AcademyProductionCandidates.AsNoTracking()
                                    .Where(x => x.BriefId == prepared.Id).OrderByDescending(x => x.Version)
                                    .Select(x => new { x.Id, x.IdempotencyKey, x.ImageSha256 }).FirstOrDefaultAsync(ct);
                                if (candidate is not null && candidate.IdempotencyKey == "ai-run-" + run.Id
                                    && candidate.ImageSha256 == run.OutputSha256)
                                {
                                    var review = await db.AcademyProductionReviews.AsNoTracking()
                                        .Where(x => x.CandidateId == candidate.Id).OrderByDescending(x => x.Version)
                                        .Select(x => new { x.Id, x.Decision, x.CriticalDefect, x.Customization,
                                            x.QualityParity, x.Originality, x.GeographicAuthenticity, x.ActorLabel }).FirstOrDefaultAsync(ct);
                                    if (review?.Decision == "REVISE")
                                        creativeProgress = "STAFF_REVISION_RECORDED";
                                    else if (review is not null && review.Decision == "PASS" && !review.CriticalDefect
                                        && review.ActorLabel != subject
                                        && new[] { review.Customization, review.QualityParity, review.Originality,
                                            review.GeographicAuthenticity }.All(x => x == "PASS")
                                        && auth.StarterGeographyEvidenceRequested
                                        && await AcademyProductionService.StarterGeographyHeldAsync(db, prepared.WorkspaceId, prepared.Id,
                                            draft.CampaignId, candidate.Id, candidate.ImageSha256, review.Id, ct))
                                        // T03: same rule as preview/approve below. No customer artwork until staff record market evidence
                                        // and then a fresh PASS; stored judgments and customer decisions are left untouched.
                                        creativeProgress = AcademyProductionService.GeographyEvidenceRequired;
                                    else if (review is not null && review.Decision == "PASS" && !review.CriticalDefect
                                        && review.ActorLabel != subject
                                        && new[] { review.Customization, review.QualityParity, review.Originality,
                                            review.GeographicAuthenticity }.All(x => x == "PASS"))
                                    {
                                        creativeProgress = "ADVERTISER_REVIEW_PENDING";
                                        var decision = await db.CandidateApprovalDecisions.AsNoTracking()
                                            .Where(x => x.CandidateId == candidate.Id && x.ScopeKey == "ADVERTISER")
                                            .OrderByDescending(x => x.Version)
                                            .Select(x => new { x.ReviewId, x.Decision, x.ActorSubject }).FirstOrDefaultAsync(ct);
                                        if (decision is not null && decision.ReviewId == review.Id
                                            && decision.ActorSubject != review.ActorLabel)
                                            creativeProgress = decision.Decision == "APPROVE" ? "ADVERTISER_APPROVAL_RECORDED"
                                                : decision.Decision == "WITHHOLD" ? "ADVERTISER_REVISION_RECORDED" : creativeProgress;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            // The accepting customer sees the same order-bound Stripe link the operator issued, so payment does not
            // depend on a separate message. Shown only while instructions are recorded and no signed notification exists.
            string? paymentUrl=null;var paymentNotificationReceived=false;
            if(accepted is not null&&orderProgress=="PAYMENT_INSTRUCTIONS_RECORDED"
                &&auth.StarterCheckoutInstructionsRequested&&auth.StarterPaymentReconciliationRequested)
            {
                var acceptance=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==StarterServiceOffer.AcceptanceId(offerId),ct);
                if(acceptance?.ActorLabel==subject)
                {
                    await using var cmd=db.Database.GetDbConnection().CreateCommand();
                    cmd.Transaction=Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(tx);cmd.CommandTimeout=10;
                    cmd.CommandText="SELECT EXISTS(SELECT 1 FROM public.alpha_starter_stripe_receipts WHERE lower(quote_reference) IN (@d,@n))";
                    foreach(var (name,value) in new[]{("d",offerId.ToString("D")),("n",offerId.ToString("N"))}){
                        var param=cmd.CreateParameter();param.ParameterName=name;param.DbType=DbType.String;param.Value=value;cmd.Parameters.Add(param);
                    }
                    var (url,received)=CustomerPayment(orderProgress,true,
                        StarterLivePaymentReadback.RestrictedReadConfigured(HttpContext.RequestServices.GetRequiredService<IConfiguration>()),
                        await cmd.ExecuteScalarAsync(ct) is true,offerId);
                    paymentUrl=url;paymentNotificationReceived=received;
                }
            }
            await tx.CommitAsync(ct);
            return Ok(new{campaignId=draft.CampaignId,offerId,offerSha256=sha,scope=terms.Scope,terms=terms.TermsText,
                amountCents=14900,currency="usd",status=accepted is null?"OFFERED":"ACCEPTED",
                paymentUrl,paymentNotificationReceived,
                orderProgress,creativeProgress,package=StarterServiceOffer.Package(terms),packageEvidence,packageReceipt,packageRevision=revision,packageRevisionDelivered=revisedPackage is not null,packageApproval,fulfillmentStage=fulfillment.Code,fulfillmentNextStep=fulfillment.NextStep,fulfillmentNextActor=fulfillment.NextActor,privateCopyAccessEnabled=StarterPackageFileCustody.Enabled&&auth.StarterArtworkDeliveryRequested&&auth.StarterPaymentReconciliationRequested,paymentAuthorized=false,release="HELD"});
        }catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.SerializationFailure){return Conflict();}
        catch(DbUpdateException){return Conflict();}
    }

    [HttpPost("creative-handoff-preview")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Preview([FromBody] CreativeHandoffPreviewRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!auth.AdvertiserCreativeHandoffPreviewRequested || request.CampaignId == Guid.Empty)
            return StatusCode(403);
        var allowed = ActiveBusiness();
        var id = await allowed.SingleOrDefaultAsync(ct);
        if (id == Guid.Empty) return StatusCode(403);
        var draft = await Summaries(OwnDrafts(id).Where(c => c.Id == request.CampaignId && allowed.Contains(id)))
            .SingleOrDefaultAsync(ct);
        if (draft is null) return NotFound();
        // The v1 binding joins id, name and brief with LF, so a multiline name could be re-split
        // into the (multiline) brief with identical bytes. Refuse rather than emit an ambiguous checksum.
        if (!SingleLineName(draft.Name)) return Conflict(new { error = "CAMPAIGN_NAME_NOT_SINGLE_LINE" });
        // This checksum detects accidental changes in an offline handoff only.
        // It is NOT a signature, issuer authority, approval, or delivery permit.
        var binding = draft.CampaignId.ToString("D") + "\n" + draft.Name + "\n" + draft.Brief;
        var digest = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(binding)))
            .ToLowerInvariant();
        return Ok(new
        {
            schema = "alpha.advertiser.campaign-creative-handoff.v1",
            source = "Bliss_Bot_Chapel",
            campaignId = draft.CampaignId,
            campaignName = draft.Name,
            creativeBrief = draft.Brief,
            briefSha256 = digest,
            status = "DRAFT",
            authorityStatus = "UNVERIFIED",
            candidateModel = "gpt-image-2.5-flare",
            modelCall = "NOT_REQUESTED",
            billingAuthorization = "NOT_GRANTED",
            customerProviderConsent = "NOT_COLLECTED",
            humanReview = "PENDING",
            factoryAction = "OFFLINE_QA_ONLY",
            globalStop = "NOT_READ_NOT_CHANGED",
            release = "HELD",
            delivery = "NOT_SENT",
            signedAuthorization = false
        });
    }

    /// <summary>Campaign names are one line: CR and LF are the delimiters of the v1 campaign binding.</summary>
    public static bool SingleLineName(string name) => name.AsSpan().IndexOfAny('\r', '\n') < 0;

    public const string ProviderConsentNotice = "alpha-creative-provider-consent-v1";
    public const string ProviderConsentModel = "gpt-image-2.5-flare";
    public const string ProviderConsentAction = "CREATIVE_PROVIDER_CONSENT";
    public const string PaidStarterConsentNotice = "alpha-starter-sunburst-consent-v1";
    public const string PaidStarterConsentModel = "gpt-image-2.6-sunburst";
    public const string PaidStarterConsentQuality = "high";
    public const string PaidStarterConsentExecution = "STANDARD";

    public static string PaidStarterConsentScope(Guid campaignId,string campaignDigest,Guid recipeId,string recipeDigest,Guid offerId) =>
        ControlledAiService.Hash($"{PaidStarterConsentNotice}\nOpenAI\n{PaidStarterConsentModel}\n{PaidStarterConsentQuality}\n{PaidStarterConsentExecution}\n{campaignId:D}\n{campaignDigest}\n{recipeId:D}\n{recipeDigest}\n{offerId:D}");

    public static string ProviderConsentScope(Guid campaignId, string campaignDigest, Guid recipeId, string recipeDigest) =>
        Bliss.Api.Operations.ControlledAiService.Hash($"{ProviderConsentNotice}\nOpenAI\n{ProviderConsentModel}\n{campaignId:D}\n{campaignDigest}\n{recipeId:D}\n{recipeDigest}");

    [HttpPost("creative-artwork")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Artwork([FromBody] CampaignArtworkRequest request,
        [FromServices] CreativeHandoffService handoff, [FromServices] WeddingPlannerService planner, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!auth.AdvertiserCreativeArtworkRequested || !auth.AdvertiserCreativeProviderConsentRequested
            || request.CampaignId == Guid.Empty) return StatusCode(403);
        if (request.Action is not ("STATUS" or "PREVIEW" or "APPROVE" or "WITHHOLD" or "DOWNLOAD" or "ACKNOWLEDGE")
            || ((request.Action is "APPROVE" or "WITHHOLD") &&
                (request.CandidateId is null || request.ReviewId is null || request.ImageSha256 is not { Length: 64 }
                    || request.ExpectedVersion is null or < 0 || request.RequestKey is null || request.RequestKey == Guid.Empty
                    || string.IsNullOrWhiteSpace(request.Rationale) || request.Rationale.Length > 2000))) return BadRequest();
        var subject = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var allowed = ActiveBusiness();
            var advertiserId = await allowed.SingleOrDefaultAsync(ct);
            if (advertiserId == Guid.Empty) return StatusCode(403);
            var currentConsent = await (from m in db.AdvertiserAccountMemberships.AsNoTracking()
                join receipt in db.AdvertiserRegistrationReceipts.AsNoTracking()
                    on new { m.Subject, m.AdvertiserId } equals new { receipt.Subject, receipt.AdvertiserId }
                where m.Subject == subject && m.AdvertiserId == advertiserId && m.Status == "ACTIVE"
                    && receipt.ProcessingConsent && receipt.TermsAccepted
                    && receipt.PrivacyNoticeVersion == AdvertiserRegistrationController.PrivacyNoticeVersion
                    && receipt.TermsVersion == AdvertiserRegistrationController.TermsVersion
                select m.Id).AnyAsync(ct);
            if (!currentConsent) return StatusCode(403);
            var draft = await Summaries(OwnDrafts(advertiserId).Where(x => x.Id == request.CampaignId && allowed.Contains(advertiserId))).SingleOrDefaultAsync(ct);
            if (draft is null) return NotFound();
            if (StaffCreativePreparationController.BoundCampaignDigest(draft.CampaignId, draft.Name, draft.Brief) is not string digest)
                return NotFound();
            var prepared = await CampaignRecipeRevision.ForCampaign(
                from p in db.AcademyProductionBriefs.AsNoTracking()
                join w in db.WeddingPlannerWorkspaces.AsNoTracking() on p.WorkspaceId equals w.Id
                where w.AdvertiserId == advertiserId && w.IsPrimary && w.Status == "ACTIVE"
                select p,draft.CampaignId,digest).FirstOrDefaultAsync(ct);
            if (prepared is null) return NotFound();
            var grant = await CampaignImageAuthorization.Current(db, prepared.WorkspaceId, prepared.Id, ct);
            if (grant is null || grant.CampaignId != draft.CampaignId || grant.CampaignDigest != digest) return NotFound();
            var run = await db.ControlledAiRuns.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == prepared.WorkspaceId
                && x.BriefId == prepared.Id && x.IdempotencyKey == CampaignImageAuthorization.RunKey(prepared.Id)
                && x.Kind == "IMAGE" && x.Status == "SUCCEEDED_PENDING_REVIEW", ct);
            if (run is null || run.OutputImage is null || run.CostStatus != "PROVIDER_REPORTED"
                || !run.ActualUsd.HasValue || run.ActualUsd.Value < 0 || run.ActualUsd.Value > run.ReservedUsd
                || string.IsNullOrWhiteSpace(run.ProviderRequestId)
                || run.Model != ProviderConsentModel || !string.Equals(run.Provider,"OpenAI",StringComparison.OrdinalIgnoreCase)
                || ControlledAiService.Hash(run.InputSnapshotJson) != run.InputSha256
                || CampaignImageAuthorization.ProviderInput(run.InputSnapshotJson, grant) is null) return NotFound();
            var key = "ai-run-" + run.Id;
            var candidate = await db.AcademyProductionCandidates.AsNoTracking().Where(x => x.BriefId == prepared.Id)
                .OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);
            if (candidate is null || candidate.IdempotencyKey != key || candidate.ImageSha256 != run.OutputSha256
                || candidate.ImageBytes.Length > CandidatePng.MaxGeneratedBytes
                || Convert.ToHexString(SHA256.HashData(candidate.ImageBytes)).ToLowerInvariant() != candidate.ImageSha256) return NotFound();
            var review = await db.AcademyProductionReviews.AsNoTracking().Where(x => x.CandidateId == candidate.Id)
                .OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);
            if (review is null || review.Decision != "PASS" || review.CriticalDefect
                || new[] { review.Customization, review.QualityParity, review.Originality, review.GeographicAuthenticity }.Any(x => x != "PASS"))
                return NotFound();
            // Only an explicit staff PASS of this exact candidate makes it visible for private customer review.
            if (review.ActorLabel == subject) return StatusCode(403);
            // T03 (when enabled): that PASS must have been recorded with applicable staff market evidence bound to it, unless this exact
            // artwork was already released (fulfilled records are preserved). Same shared rule as the status projection and staff
            // release; not visible, exactly like a non-PASS. Every check above is unchanged.
            if (auth.StarterGeographyEvidenceRequested
                && await AcademyProductionService.StarterGeographyHeldAsync(db, prepared.WorkspaceId, prepared.Id,
                    draft.CampaignId, candidate.Id, candidate.ImageSha256, review.Id, ct))
                return NotFound();
            CandidatePng.ValidateGenerated(candidate.ImageBytes);
            if (request.Action == "PREVIEW")
            {
                if (request.CandidateId != candidate.Id || request.ReviewId != review.Id || request.ImageSha256 != candidate.ImageSha256)
                    return Conflict(new { error = "Artwork changed. Refresh the review." });
                await tx.CommitAsync(ct);
                return File(candidate.ImageBytes, "image/png");
            }
            var latest = await db.CandidateApprovalDecisions.AsNoTracking().Where(x => x.CandidateId == candidate.Id && x.ScopeKey == "ADVERTISER")
                .OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);
            if (request.Action is "APPROVE" or "WITHHOLD")
            {
                if (request.CandidateId != candidate.Id || request.ReviewId != review.Id || request.ImageSha256 != candidate.ImageSha256)
                    return Conflict(new { error = "Artwork changed. Refresh the review." });
                var workspace = await planner.GetWorkspaceAsync(prepared.WorkspaceId, false, advertiserId,
                    "ADVERTISER", subject, RequestCorrelation.Resolve(HttpContext), ct);
                await handoff.Decide(workspace, candidate.Id, new DecideCandidateApproval("ADVERTISER", request.Action,
                    review.Id, null, request.ExpectedVersion!.Value, request.Rationale!, false, false, false, request.RequestKey!.Value.ToString("D")),
                    subject, subject, true, ct);
                latest = await db.CandidateApprovalDecisions.AsNoTracking().Where(x => x.CandidateId == candidate.Id && x.ScopeKey == "ADVERTISER")
                    .OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);
            }
            Guid? releaseId = null;
            if (auth.StarterArtworkDeliveryRequested && auth.StarterPaymentReconciliationRequested
                && latest?.Decision == "APPROVE" && latest.ReviewId == review.Id)
            {
                var suffix = StarterArtworkDelivery.Suffix(draft.CampaignId,candidate.Id,review.Id,latest.Id,candidate.ImageSha256);
                var release = await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.AdvertiserId == advertiserId
                    && x.WorkspaceId == prepared.WorkspaceId && x.Action == StarterArtworkDelivery.ReleaseAction
                    && x.ActorType == "OPERATOR" && x.Outcome == "RELEASED" && x.Detail != null && x.Detail.EndsWith(suffix))
                    .OrderByDescending(x => x.OccurredAt).FirstOrDefaultAsync(ct);
                if (release?.Detail is not null && Guid.TryParseExact(release.Detail.Split(':')[0],"N",out var paymentId)
                    && release.Id == StarterArtworkDelivery.StableId(StarterArtworkDelivery.ReleaseAction,paymentId.ToString("N"))
                    && release.Detail == paymentId.ToString("N") + suffix
                    && await StarterArtworkDelivery.Reconciliation(db,advertiserId,prepared.WorkspaceId,draft.CampaignId,paymentId,ct) is not null)
                    releaseId = release.Id;
            }
            WeddingPlannerAuditEvent? downloadRequest = null;
            Guid? downloadRequestId = releaseId.HasValue ? StarterArtworkDelivery.DownloadRequestId(releaseId.Value, subject) : null;
            if (downloadRequestId.HasValue)
            {
                downloadRequest = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == downloadRequestId.Value, ct);
                if (downloadRequest is not null && !StarterArtworkDelivery.MatchesDownloadRequest(downloadRequest,
                    advertiserId, prepared.WorkspaceId, releaseId!.Value, subject)) return Conflict();
            }
            WeddingPlannerAuditEvent? acknowledgment = null;
            if (releaseId.HasValue)
            {
                var ackId = StarterArtworkDelivery.AcknowledgmentId(releaseId.Value, subject);
                acknowledgment = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == ackId, ct);
                if (acknowledgment is not null && (downloadRequest is null ||
                    !StarterArtworkDelivery.MatchesAcknowledgment(acknowledgment, advertiserId,
                        prepared.WorkspaceId, releaseId.Value, subject, candidate.ImageSha256))) return Conflict();
                if (request.Action == "ACKNOWLEDGE")
                {
                    if (downloadRequest is null || request.ReleaseId != releaseId || request.CandidateId != candidate.Id
                        || request.ReviewId != review.Id || request.ImageSha256 != candidate.ImageSha256
                        || request.ConfirmedReceipt != true) return Conflict();
                    if (acknowledgment is null)
                    {
                        acknowledgment = new WeddingPlannerAuditEvent {Id=ackId,AdvertiserId=advertiserId,
                            WorkspaceId=prepared.WorkspaceId,Action=StarterArtworkDelivery.AcknowledgeAction,
                            ActorType="ADVERTISER",ActorLabel=subject,Outcome="ACKNOWLEDGED",
                            Detail=$"{releaseId.Value:N}:{candidate.ImageSha256}",OccurredAt=DateTime.UtcNow};
                        db.WeddingPlannerAuditEvents.Add(acknowledgment);
                        await db.SaveChangesAsync(ct);
                    }
                }
            }
            else if (request.Action == "ACKNOWLEDGE") return Conflict();
            if (request.Action == "DOWNLOAD")
            {
                if (releaseId is null || request.CandidateId != candidate.Id || request.ReviewId != review.Id
                    || request.ImageSha256 != candidate.ImageSha256) return Conflict();
                var id = downloadRequestId!.Value;
                if (downloadRequest is null)
                {
                    db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent {Id=id,AdvertiserId=advertiserId,WorkspaceId=prepared.WorkspaceId,
                        Action=StarterArtworkDelivery.DownloadAction,ActorType="ADVERTISER",ActorLabel=subject,
                        Outcome="REQUESTED",Detail=releaseId.Value.ToString("N"),OccurredAt=DateTime.UtcNow});
                    await db.SaveChangesAsync(ct);
                }
                await tx.CommitAsync(ct);
                return File(candidate.ImageBytes,"image/png","alpha-artwork-"+draft.CampaignId.ToString("N")+".png");
            }
            await tx.CommitAsync(ct);
            return Ok(new { campaignId = draft.CampaignId, candidateId = candidate.Id, reviewId = review.Id,
                imageSha256 = candidate.ImageSha256, approvalVersion = latest?.Version ?? 0,
                approval = latest?.ReviewId == review.Id ? latest.Decision : "PENDING",
                decisionReceipt = latest is not null && latest.ReviewId == review.Id && latest.ActorSubject == subject
                    ? new { decisionId = latest.Id, version = latest.Version, decision = latest.Decision,
                        rationale = latest.Rationale, recordedAt = latest.CreatedAt } : null,
                releaseId, release = releaseId.HasValue ? "ARTWORK_DOWNLOAD_AVAILABLE" : "HELD",
                delivery = releaseId.HasValue ? "DOWNLOAD_NOT_CONFIRMED" : "NOT_SENT",
                downloadRequestRecorded = downloadRequest is not null, downloadRequestedAt = downloadRequest?.OccurredAt,
                receiptAcknowledged = acknowledgment is not null, receiptAcknowledgedAt = acknowledgment?.OccurredAt,
                downloadRequestReceiptId = downloadRequest?.Id, receiptAcknowledgmentId = acknowledgment?.Id,
                dispatchAuthorized = false, paymentAuthorized = false });
        }
        catch (WeddingPlannerNotFoundException) { return NotFound(); }
        catch (WeddingPlannerForbiddenException) { return StatusCode(403); }
        catch (WeddingPlannerConflictException) { return Conflict(new { error = "Artwork review changed. Refresh." }); }
        catch (InvalidOperationException) { return Conflict(new { error = "Artwork requirements not met." }); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg &&
            (pg.SqlState == PostgresErrorCodes.UniqueViolation || pg.SqlState == PostgresErrorCodes.SerializationFailure))
        { return Conflict(new { error = "Artwork decision changed concurrently." }); }
        catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.SerializationFailure)
        { return Conflict(new { error = "Artwork decision changed concurrently." }); }
    }

    [HttpPost("creative-provider-consent")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> ProviderConsent([FromBody] CampaignProviderConsentRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!auth.AdvertiserCreativeProviderConsentRequested || request.CampaignId == Guid.Empty)
            return StatusCode(403);
        var paidStarter = request.StarterOfferId.HasValue;
        var notice = paidStarter ? PaidStarterConsentNotice : ProviderConsentNotice;
        if (request.Action is not ("REVIEW" or "GRANT" or "REVOKE")
            || (paidStarter && (!auth.StarterServiceOfferRequested || request.StarterOfferId == Guid.Empty))
            || (request.Action != "REVIEW" && (request.RequestKey is null || request.RequestKey == Guid.Empty
                || request.ScopeSha256 is not { Length: 64 } || request.NoticeVersion != notice)))
            return BadRequest(new { error = "Exact recipe consent action and notice version required." });
        var subject = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var allowed = ActiveBusiness();
            var id = await allowed.SingleOrDefaultAsync(ct);
            if (id == Guid.Empty) return StatusCode(403);
            var currentConsent = await (from m in db.AdvertiserAccountMemberships.AsNoTracking()
                join receipt in db.AdvertiserRegistrationReceipts.AsNoTracking()
                    on new { m.Subject, m.AdvertiserId } equals new { receipt.Subject, receipt.AdvertiserId }
                where m.Subject == subject && m.AdvertiserId == id && m.Status == "ACTIVE"
                    && receipt.ProcessingConsent && receipt.TermsAccepted
                    && receipt.PrivacyNoticeVersion == AdvertiserRegistrationController.PrivacyNoticeVersion
                    && receipt.TermsVersion == AdvertiserRegistrationController.TermsVersion
                select m.Id).AnyAsync(ct);
            if (!currentConsent) return StatusCode(403);
            var draft = await Summaries(OwnDrafts(id).Where(c => c.Id == request.CampaignId && allowed.Contains(id))).SingleOrDefaultAsync(ct);
            if (draft is null) return NotFound();
            if (StaffCreativePreparationController.BoundCampaignDigest(draft.CampaignId, draft.Name, draft.Brief) is not string digest)
                return NotFound();
            var prepared = await CampaignRecipeRevision.ForCampaign(
                from p in db.AcademyProductionBriefs.AsNoTracking()
                join w in db.WeddingPlannerWorkspaces.AsNoTracking() on p.WorkspaceId equals w.Id
                where w.AdvertiserId == id && w.IsPrimary && w.Status == "ACTIVE"
                select p,draft.CampaignId,digest).FirstOrDefaultAsync(ct);
            if (prepared is null) return NotFound(new { error = "No current production recipe has been prepared." });
            var latestBrand = await db.WeddingPlannerBrandDna.AsNoTracking().Where(x => x.WorkspaceId == prepared.WorkspaceId)
                .OrderByDescending(x => x.Version).Select(x => new { x.Id, x.Status }).FirstOrDefaultAsync(ct);
            if (latestBrand is null || latestBrand.Status != "CONFIRMED" || latestBrand.Id != prepared.BrandDnaId)
                return Conflict(new { error = "Current confirmed brand and recipe do not match." });
            using var json = System.Text.Json.JsonDocument.Parse(prepared.ProductionBriefJson);
            var recipe = json.RootElement.GetProperty("generationRecipe").GetString();
            if (string.IsNullOrWhiteSpace(recipe) || Bliss.Api.Operations.ControlledAiService.Hash(recipe) != prepared.RecipeSha256)
                return Conflict(new { error = "Production recipe integrity check failed." });
            if(paidStarter)
            {
                var accepted=await StarterServiceOffer.CurrentAccepted(db,draft.CampaignId,request.StarterOfferId!.Value,ct);
                if(accepted is null || accepted.AdvertiserId!=id || accepted.WorkspaceId!=prepared.WorkspaceId)
                    return Conflict(new { error = "Current accepted Starter offer required." });
                var offer=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==accepted.VersionId,ct);
                var terms=StarterServiceOffer.Parse(offer.Detail);
                if(terms is null || StarterServiceOffer.Package(terms) is null || terms.CampaignDigest!=digest)
                    return Conflict(new { error = "Exact versioned Starter package required." });
                var acceptance=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x=>x.Id==StarterServiceOffer.AcceptanceId(accepted.VersionId),ct);
                if(acceptance.ActorLabel!=subject)return StatusCode(403);
            }
            var scope = paidStarter
                ? PaidStarterConsentScope(draft.CampaignId,digest,prepared.Id,prepared.RecipeSha256,request.StarterOfferId!.Value)
                : ProviderConsentScope(draft.CampaignId, digest, prepared.Id, prepared.RecipeSha256);
            var history = db.WeddingPlannerAuditEvents.AsNoTracking().Where(e => e.AdvertiserId == id
                && e.WorkspaceId == prepared.WorkspaceId && e.Action == ProviderConsentAction && e.Detail == scope
                && e.ActorType == "ADVERTISER");
            var latest = await history.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).FirstOrDefaultAsync(ct);
            if (request.Action != "REVIEW")
            {
                if (request.ScopeSha256 != scope) return Conflict(new { error = "Recipe changed. Review the current recipe before responding." });
                var outcome = request.Action == "GRANT" ? "GRANTED" : "REVOKED";
                var prior = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(e => e.Id == request.RequestKey!.Value, ct);
                if (prior is not null)
                {
                    if (prior.AdvertiserId != id || prior.WorkspaceId != prepared.WorkspaceId || prior.ActorType != "ADVERTISER"
                        || prior.ActorLabel != subject || prior.Action != ProviderConsentAction || prior.Detail != scope || prior.Outcome != outcome)
                        return Conflict(new { error = "Consent request key conflicts." });
                }
                else
                {
                    if (request.ExpectedReceiptId != latest?.Id)
                        return Conflict(new { error = "Consent changed. Review the latest status before responding." });
                    var now = DateTime.UtcNow;
                    if (latest is not null && now <= latest.OccurredAt) now = latest.OccurredAt.AddTicks(10);
                    latest = new WeddingPlannerAuditEvent { Id = request.RequestKey!.Value, AdvertiserId = id, WorkspaceId = prepared.WorkspaceId,
                        Action = ProviderConsentAction, ActorType = "ADVERTISER", ActorLabel = subject, Outcome = outcome,
                        Detail = scope, OccurredAt = now };
                    db.WeddingPlannerAuditEvents.Add(latest);
                    await db.SaveChangesAsync(ct);
                }
            }
            await tx.CommitAsync(ct);
            return Ok(new { campaignId = draft.CampaignId, recipeId = prepared.Id, recipeSha256 = prepared.RecipeSha256,
                scopeSha256 = scope, noticeVersion = notice, provider = "OpenAI", model = paidStarter ? PaidStarterConsentModel : ProviderConsentModel,
                quality = paidStarter ? PaidStarterConsentQuality : null, execution = paidStarter ? PaidStarterConsentExecution : null,
                starterOfferId = request.StarterOfferId, generationRecipe = recipe, consentStatus = latest?.Outcome ?? "NOT_COLLECTED", receiptId = latest?.Id,
                consentRecordedAt = latest?.OccurredAt, billingAuthorization = "NOT_GRANTED",
                providerCall = "NOT_REQUESTED", dispatchAuthorized = false, release = "HELD" });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg &&
            (pg.SqlState == PostgresErrorCodes.UniqueViolation || pg.SqlState == PostgresErrorCodes.SerializationFailure))
        { return Conflict(new { error = "Consent changed concurrently. Review before retrying." }); }
        catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.SerializationFailure)
        { return Conflict(new { error = "Consent changed concurrently. Review before retrying." }); }
    }

    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(16 * 1024)]
    public async Task<IActionResult> Create([FromBody] CampaignDraftRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var name = request.Name?.Trim();
        var brief = request.Brief?.Trim();
        if (request.RequestKey == Guid.Empty || string.IsNullOrWhiteSpace(name) || name.Length > 256
            || string.IsNullOrWhiteSpace(brief) || brief.Length > 4000)
            return BadRequest(new { error = "A request key, campaign name and brief are required." });
        if (!SingleLineName(name))
            return BadRequest(new { error = "The campaign name must be a single line." });
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var id = await ActiveBusiness().SingleOrDefaultAsync(ct);
            if (id == Guid.Empty) return StatusCode(403);
            var existing = await Summaries(OwnDrafts(id).Where(x => x.Id == request.RequestKey))
                .SingleOrDefaultAsync(ct);
            if (existing is not null)
                return existing.Name == name && existing.Brief == brief
                    ? Ok(existing) : Conflict(new { error = "Draft request conflicts with an existing record." });
            if (await db.Campaigns.AnyAsync(x => x.Id == request.RequestKey, ct))
                return Conflict(new { error = "Draft request conflicts with an existing record." });

            var program = new AdvertiserProgram { Id = Guid.NewGuid(), AdvertiserId = id,
                Name = name, ExternalProgramId = DraftProgramMarker, Status = Draft };
            var opportunity = new AdvertiserOpportunity { Id = Guid.NewGuid(), AdvertiserProgramId = program.Id,
                Name = name, Description = brief, Status = Draft, AuthorityStatus = Unverified };
            var campaign = new Campaign { Id = request.RequestKey, AdvertiserOpportunityId = opportunity.Id,
                Name = name, Status = Draft, AuthorityStatus = Unverified, CreatedAt = DateTime.UtcNow };
            db.AdvertiserPrograms.Add(program);
            db.AdvertiserOpportunities.Add(opportunity);
            db.Campaigns.Add(campaign);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return StatusCode(201, new CampaignDraftSummary(campaign.Id, name, brief, Draft, campaign.CreatedAt));
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg &&
            (pg.SqlState == PostgresErrorCodes.UniqueViolation || pg.SqlState == PostgresErrorCodes.SerializationFailure))
        {
            return Conflict(new { error = "Draft changed concurrently. Retry with the same request key." });
        }
        catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            return Conflict(new { error = "Draft changed concurrently. Retry with the same request key." });
        }
    }
}

public sealed record CampaignDraftRequest(Guid RequestKey, string Name, string Brief);
public sealed record CampaignDraftSummary(Guid CampaignId, string Name, string Brief, string Status, DateTime CreatedAt);

public sealed record CreativeHandoffPreviewRequest(Guid CampaignId);

public sealed record CampaignProviderConsentRequest(Guid CampaignId, string Action, string? ScopeSha256,
    string? NoticeVersion, Guid? RequestKey, Guid? ExpectedReceiptId, Guid? StarterOfferId = null);

public sealed record CampaignArtworkRequest(Guid CampaignId, string Action, Guid? CandidateId, Guid? ReviewId,
    string? ImageSha256, int? ExpectedVersion, Guid? RequestKey, string? Rationale,
    Guid? ReleaseId = null, bool? ConfirmedReceipt = null);

public sealed record CustomerStarterOfferRequest(Guid CampaignId,string Action,Guid? OfferId,string? OfferSha256,bool AcceptedExactTerms,
    Guid? PackageEvidenceId=null,string? PackageManifestSha256=null,bool? ConfirmedPackageReceipt=null,string? RevisionFeedback=null,string? PackageOutputId=null,Guid? PackageReceiptId=null,bool? ConfirmedFinalApproval=null);

public sealed record CustomerBudgetStatementRequest(string? Amount, string? Currency, Guid? OpportunityId, Guid? CampaignId, string? IdempotencyKey,
    string? MarketCountry = null);
