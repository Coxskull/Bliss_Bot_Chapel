using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/internal/commercial-opportunities")]
public sealed class StaffCommercialOpportunityController(BlissDbContext db,BlissAuthenticationOptions auth):ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Read([FromQuery] Guid? opportunityId,[FromQuery] Guid? matchId,[FromQuery] int limit=20,CancellationToken ct=default)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(limit is <1 or >100||opportunityId==Guid.Empty||matchId==Guid.Empty)return BadRequest();
        // Exclude known synthetic fixtures and unverified records from candidate
        // results. Query only existing records; no new research or match formation.
        var query=db.BlissMatches.AsNoTracking().Where(m=>m.Creator.AuthorityStatus=="VERIFIED"
            &&m.AdvertiserOpportunity.AuthorityStatus=="VERIFIED"&&m.AdvertiserOpportunity.Status=="ACTIVE"
            &&m.AdvertiserOpportunity.AdvertiserProgram.Status=="ACTIVE");
        if(opportunityId.HasValue)query=query.Where(m=>m.AdvertiserOpportunityId==opportunityId);
        if(matchId.HasValue)query=query.Where(m=>m.Id==matchId);
        var rows=await query.OrderByDescending(m=>m.OverallScore).ThenByDescending(m=>m.ConfidenceScore).ThenBy(m=>m.Id)
            .Take(limit).Select(m=>new{matchId=m.Id,creatorId=m.CreatorId,opportunityId=m.AdvertiserOpportunityId,
                creatorName=m.Creator.Name,opportunityName=m.AdvertiserOpportunity.Name,advertiserName=m.AdvertiserOpportunity.AdvertiserProgram.Advertiser.Name,
                programId=m.AdvertiserOpportunity.AdvertiserProgramId,advertiserId=m.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId,
                m.Status,m.OverallScore,m.ConfidenceScore,market=m.AdvertiserOpportunity.MarketCountryCode,language=m.AdvertiserOpportunity.Language,
                commissionPercentage=m.AdvertiserOpportunity.CommissionPercentage,affiliateFixedFee=m.AdvertiserOpportunity.FixedFee,
                commissionType=m.AdvertiserOpportunity.CommissionType,
                programAccess=m.AdvertiserOpportunity.AdvertiserProgram.ProgramAccesses.Any(a=>a.Status=="APPROVED"&&a.ApprovedAt!=null)
                    &&!m.AdvertiserOpportunity.AdvertiserProgram.ProgramAccesses.Any(a=>a.Status!="APPROVED"),
                networkAccess=m.AdvertiserOpportunity.AdvertiserProgram.Advertiser.NetworkAccesses.Any(a=>a.Status=="APPROVED"&&a.ApprovedAt!=null)
                    &&!m.AdvertiserOpportunity.AdvertiserProgram.Advertiser.NetworkAccesses.Any(a=>a.Status!="APPROVED"),
                evaluation=db.MatchEvaluationRuns.Where(e=>e.BlissMatchId==m.Id).OrderByDescending(e=>e.StartedAt)
                    .ThenByDescending(e=>e.Id).Select(e=>new{e.Id,e.RuleVersionId,e.Status,e.CompletedAt,e.CreatorId}).FirstOrDefault(),
                review=db.MatchReviewDecisions.Where(e=>e.BlissMatchId==m.Id).OrderByDescending(e=>e.CompletedAt)
                    .ThenByDescending(e=>e.Id).Select(e=>new{e.MatchEvaluationRunId,e.Decision,e.ResultingMatchStatus,e.Status,e.CompletedAt,e.CreatorId}).FirstOrDefault(),
                m.RuleVersionId,ruleActive=m.RuleVersion.IsActive}).ToListAsync(ct);
        var candidates=rows.Select(m=>{
            var currentApproval=m.Status=="APPROVED"&&m.ruleActive&&m.evaluation is not null&&m.evaluation.Status=="COMPLETED"&&m.evaluation.CompletedAt!=null
                &&m.evaluation.RuleVersionId==m.RuleVersionId&&m.evaluation.CreatorId==m.creatorId
                &&m.review?.MatchEvaluationRunId==m.evaluation.Id&&m.review.Status=="COMPLETED"&&m.review.CreatorId==m.creatorId
                &&m.review.CompletedAt>=m.evaluation.CompletedAt&&m.review.Decision=="APPROVE"&&m.review.ResultingMatchStatus=="APPROVED";
            return new{m.matchId,m.creatorId,m.opportunityId,m.programId,m.advertiserId,m.creatorName,m.opportunityName,m.advertiserName,m.Status,m.OverallScore,m.ConfidenceScore,m.market,m.language,
                currentApproval,affiliateTerms=new{m.commissionPercentage,m.affiliateFixedFee,m.commissionType,
                    fixedFeeCurrency=(string?)null,programAccessRecorded=m.programAccess,networkAccessRecorded=m.networkAccess},
                basis=new CommercialMarriageAssessment.Basis(true,true,true,true,m.programAccess,m.networkAccess,currentApproval,
                    m.commissionPercentage,m.affiliateFixedFee,m.commissionType,m.market,m.language)};
        }).ToArray();
        // Only load candidate quote choices for a single explicitly selected current match.
        object[] quoteOptions=[],fleetQuoteOptions=[];Guid? workspaceId=null;
        if(matchId.HasValue&&candidates.Length==1&&candidates[0].currentApproval){
            var m=candidates[0];
            var workspaces=await db.WeddingPlannerWorkspaces.AsNoTracking().Where(w=>w.AdvertiserId==m.advertiserId&&w.IsPrimary&&w.Status=="ACTIVE")
                .Select(w=>w.Id).Take(2).ToArrayAsync(ct);
            if(workspaces.Length==1){
                workspaceId=workspaces[0];
                var choices=await db.Quotes.AsNoTracking().Where(q=>q.AdvertiserOpportunityId==m.opportunityId&&q.Status=="APPROVED")
                    .SelectMany(q=>q.Versions.Where(v=>v.VersionNumber==q.CurrentVersionNumber&&v.TotalAmount>0&&v.CurrencyCode==q.CurrencyCode&&v.LineItems.Count==1),
                        (q,v)=>new{q,v})
                    // Offer only what POST /api/internal/commercial-proposal accepts:
                    // the newest approval decision must approve this exact current version.
                    .Where(x=>db.QuoteApprovalDecisions.Where(a=>a.QuoteId==x.q.Id).OrderByDescending(a=>a.CreatedAt).ThenByDescending(a=>a.Id)
                        .Take(1).Any(a=>a.QuoteVersionId==x.v.Id&&a.Decision=="APPROVED"))
                    .SelectMany(x=>x.v.LineItems,(x,l)=>new{x.q,x.v,l})
                    .Where(x=>x.l.Quantity==1&&x.l.LineAmount==x.v.TotalAmount&&x.l.UnitAmount==x.l.LineAmount&&x.l.CurrencyCode==x.v.CurrencyCode
                        &&x.l.RateRecommendation.CreatorId==m.creatorId&&x.l.RateRecommendation.BlissMatchId==m.matchId
                        &&x.l.RateRecommendation.AdvertiserOpportunityId==m.opportunityId&&x.l.RateRecommendation.CurrencyCode==x.v.CurrencyCode
                        &&x.l.RateRecommendation.GeographicMarket.IsActive&&x.l.RateRecommendation.GeographicMarket.CountryCode==m.market
                        &&x.l.RateRecommendation.AdInventorySlotId!=null&&x.l.RateRecommendation.AdInventorySlot!.IsAvailable
                        &&x.l.RateRecommendation.AdInventorySlot.ContentItem.CreatorId==m.creatorId
                        &&(x.l.RateRecommendation.ContentItemId==null||x.l.RateRecommendation.AdInventorySlot.ContentItemId==x.l.RateRecommendation.ContentItemId))
                    .OrderByDescending(x=>x.v.CreatedAt).ThenBy(x=>x.q.Id).Take(20)
                    .Select(x=>new{quoteId=x.q.Id,quoteVersionId=x.v.Id,amount=x.v.TotalAmount,currency=x.v.CurrencyCode,inventorySlotId=x.l.RateRecommendation.AdInventorySlotId})
                    .ToArrayAsync(ct);
                // Task 7: offer only quotes whose slot is effectively available per the canonical hold ledger (same as the POST).
                var quotePlaceable=await CommercialPlacementOffer.LedgerAvailableSlots(db,choices.Select(x=>x.inventorySlotId!.Value).ToArray(),DateTime.UtcNow,ct);
                quoteOptions=choices.Where(x=>quotePlaceable?.Contains(x.inventorySlotId!.Value)==true).Cast<object>().ToArray();
                // Bounded candidate packages only; the POST revalidates every
                // current match, quote approval, placement and package amount.
                var fleet=await db.Quotes.AsNoTracking().Where(q=>q.AdvertiserOpportunityId==m.opportunityId&&q.Status=="APPROVED")
                    .SelectMany(q=>q.Versions.Where(v=>v.VersionNumber==q.CurrentVersionNumber&&v.TotalAmount>0&&v.CurrencyCode==q.CurrencyCode
                        &&v.LineItems.Count>=2&&v.LineItems.Count<=10),(q,v)=>new{q,v})
                    .Where(x=>x.v.LineItems.Any(l=>l.RateRecommendation.BlissMatchId==m.matchId)
                        // Same latest-decision and inventory ownership rules as
                        // POST /api/internal/commercial-proposal/fleet.
                        &&db.QuoteApprovalDecisions.Where(a=>a.QuoteId==x.q.Id).OrderByDescending(a=>a.CreatedAt).ThenByDescending(a=>a.Id)
                            .Take(1).Any(a=>a.QuoteVersionId==x.v.Id&&a.Decision=="APPROVED")
                        &&x.v.LineItems.All(l=>l.Quantity==1&&l.LineAmount>0&&l.UnitAmount==l.LineAmount&&l.CurrencyCode==x.v.CurrencyCode
                            &&l.RateRecommendation.AdvertiserOpportunityId==m.opportunityId&&l.RateRecommendation.CurrencyCode==x.v.CurrencyCode
                            &&l.RateRecommendation.GeographicMarket.IsActive&&l.RateRecommendation.GeographicMarket.CountryCode==m.market
                            &&l.RateRecommendation.AdInventorySlotId!=null&&l.RateRecommendation.AdInventorySlot!.IsAvailable
                            &&l.RateRecommendation.AdInventorySlot.ContentItem.CreatorId==l.RateRecommendation.CreatorId
                            &&(l.RateRecommendation.ContentItemId==null||l.RateRecommendation.AdInventorySlot.ContentItemId==l.RateRecommendation.ContentItemId)
                            // Every placement: verified current approved match for this opportunity
                            // whose newest evaluation is approved by the newest review.
                            &&l.RateRecommendation.BlissMatch!=null&&l.RateRecommendation.BlissMatch.Status=="APPROVED"
                            &&l.RateRecommendation.BlissMatch.RuleVersion.IsActive&&l.RateRecommendation.BlissMatch.Creator.AuthorityStatus=="VERIFIED"
                            &&l.RateRecommendation.BlissMatch.CreatorId==l.RateRecommendation.CreatorId
                            &&l.RateRecommendation.BlissMatch.AdvertiserOpportunityId==m.opportunityId
                            &&db.MatchEvaluationRuns.Where(e=>e.BlissMatchId==l.RateRecommendation.BlissMatchId)
                                .OrderByDescending(e=>e.StartedAt).ThenByDescending(e=>e.Id).Take(1)
                                .Any(e=>e.Status=="COMPLETED"&&e.CompletedAt!=null&&e.RuleVersionId==l.RateRecommendation.BlissMatch.RuleVersionId
                                    &&e.CreatorId==l.RateRecommendation.CreatorId
                                    &&db.MatchReviewDecisions.Where(r=>r.BlissMatchId==e.BlissMatchId)
                                        .OrderByDescending(r=>r.CompletedAt).ThenByDescending(r=>r.Id).Take(1)
                                        .Any(r=>r.MatchEvaluationRunId==e.Id&&r.Status=="COMPLETED"&&r.CreatorId==e.CreatorId
                                            &&r.CompletedAt>=e.CompletedAt&&r.Decision=="APPROVE"&&r.ResultingMatchStatus=="APPROVED")))
                        // FleetProposalDraft.Canonical: distinct creators, matches and slots; lines reconcile to the total.
                        &&x.v.LineItems.Select(l=>l.RateRecommendation.CreatorId).Distinct().Count()==x.v.LineItems.Count
                        &&x.v.LineItems.Select(l=>l.RateRecommendation.BlissMatchId).Distinct().Count()==x.v.LineItems.Count
                        &&x.v.LineItems.Select(l=>l.RateRecommendation.AdInventorySlotId).Distinct().Count()==x.v.LineItems.Count
                        &&x.v.LineItems.Sum(l=>l.LineAmount)==x.v.TotalAmount)
                    .OrderByDescending(x=>x.v.CreatedAt).ThenBy(x=>x.q.Id).Take(20)
                    .Select(x=>new{quoteId=x.q.Id,quoteVersionId=x.v.Id,amount=x.v.TotalAmount,currency=x.v.CurrencyCode,placementCount=x.v.LineItems.Count,
                        slots=x.v.LineItems.Select(l=>l.RateRecommendation.AdInventorySlotId!.Value).ToArray()})
                    .ToArrayAsync(ct);
                // Task 7: every placement's slot must be effectively available per the canonical hold ledger.
                var fleetPlaceable=await CommercialPlacementOffer.LedgerAvailableSlots(db,fleet.SelectMany(x=>x.slots).Distinct().ToArray(),DateTime.UtcNow,ct);
                fleetQuoteOptions=fleet.Where(x=>fleetPlaceable is not null&&x.slots.All(fleetPlaceable.Contains))
                    .Select(x=>new{x.quoteId,x.quoteVersionId,x.amount,x.currency,x.placementCount}).Cast<object>().ToArray();
            }
        }
        // Options are only loaded for one selected current match, so they can only
        // advance that match's triage; list reads keep the evidence-required view.
        var items=candidates.Select(x=>new{x.matchId,x.creatorId,x.opportunityId,x.programId,x.advertiserId,x.creatorName,x.opportunityName,
            x.advertiserName,x.Status,x.OverallScore,x.ConfidenceScore,x.market,x.language,x.currentApproval,x.affiliateTerms,
            models=CommercialMarriageAssessment.Assess(x.basis with{ApprovedPlacementQuoteAvailable=quoteOptions.Length>0,
                ApprovedPackageQuoteAvailable=fleetQuoteOptions.Length>0})}).ToArray();
        return Ok(new{workspaceId,quoteOptions,fleetQuoteOptions,recordsReturned=items.Length,distinctCreators=items.Select(x=>x.creatorId).Distinct().Count(),
            distinctOpportunities=items.Select(x=>x.opportunityId).Distinct().Count(),items,
            scope="EXISTING_VERIFIED_MATCHES_ONLY",limit,proposalPrepared=false,agreementEstablished=false,
            paymentAuthorized=false,deliveryAuthorized=false,revenueRecognized=false});
    }

    // #09 latent demand: re-run the active deterministic match rule for retained, unmatched verified demand
    // against verified creators with available inventory. Read-only; forms no match and authorizes nothing.
    // Owner-facing Commercial Desk: the same canonical aggregate the Factory reads over OIDC (#773),
    // computed in-process for an issuer-bound staff session. Unknown stays null; paid is historical reconciled.
    [HttpGet("orders")]
    public async Task<IActionResult> Orders([FromServices] IHostEnvironment host,CancellationToken ct,[FromQuery] string? view=null)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(view=="customer-value")return Ok(await CommercialOrdersReadbackController.ReadCustomerValueAsync(db,host,ct));
        if(view=="customer-lifecycle")return await CustomerLifecycle(host,ct);
        if(view is not null)return BadRequest();
        return Ok(await CommercialOrdersReadbackController.ReadAsync(db,host,ct));
    }

    // AGM-019-T11: staff-only customer lifecycle readback. Read-only; creates no offer, message,
    // subscription, price or payment. One live reversal read (T09 semantics) per globally unique,
    // verified payment binding; conflicts get no provider call. Bounded by actual reads.
    public const int MaxLifecyclePaidOrders=25;
    private async Task<IActionResult> CustomerLifecycle(IHostEnvironment host,CancellationToken ct)
    {
        var facts=new List<StarterCustomerLifecycle.OrderFact>();
        var receipts=new Dictionary<int,StarterStripeReceipt>();
        try{
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
            var rows=await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x=>x.Action==StarterServiceOffer.OfferAction&&x.Outcome=="OFFERED"&&x.ActorType=="OPERATOR")
                .OrderBy(x=>x.Id).Select(x=>new{x.Id,x.AdvertiserId,x.WorkspaceId,x.Detail}).Take(501).ToArrayAsync(ct);
            if(rows.Length>500)return Ok(StarterCustomerLifecycle.Project(null,false,DateTimeOffset.UtcNow,host.IsProduction()));
            var evaluator=new CommercialOrdersReadbackController(db,host);
            foreach(var row in rows){
                var terms=StarterServiceOffer.Parse(row.Detail);
                if(terms is null||row.WorkspaceId is not Guid workspace||row.Id!=StarterServiceOffer.OfferId(terms.CampaignId,terms.CampaignDigest)
                    ||terms.AmountCents!=StarterCustomerLifecycle.StarterPriceCents||terms.Currency!="usd"){
                    facts.Add(new(row.AdvertiserId,false,false,false,null,null,MalformedOffer:true));continue;
                }
                var accepted=await StarterServiceOffer.CurrentAccepted(db,terms.CampaignId,row.Id,ct);
                if(accepted is null){facts.Add(new(row.AdvertiserId,false,false,false,null,null));continue;}
                // The accepted order must bind to the same advertiser and workspace as its offer row.
                if(accepted.AdvertiserId!=row.AdvertiserId||accepted.WorkspaceId!=workspace||accepted.VersionId!=row.Id){
                    facts.Add(new(row.AdvertiserId,false,false,false,null,null,MalformedOffer:true));continue;
                }
                var provenance=await StarterOfferProvenance.Recorded(db,new(row.Id,terms.CampaignId,row.AdvertiserId,workspace),ct);
                var state=await evaluator.EvaluatePayment(row.Id,terms,ct);
                StarterStripeReceipt? receipt=null;
                if(state.Paid){
                    var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,terms.CampaignId,ct);
                    var reconciliation=progress.ReconciliationId is not Guid rid?null
                        :await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,terms.CampaignId,rid,ct);
                    receipt=reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId)?null
                        :await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
                    if(receipt is not null&&!StarterArtworkDelivery.MatchesSignedReceipt(reconciliation!,row.Id,terms.CampaignId,receipt))receipt=null;
                }
                if(receipt is not null)receipts[facts.Count]=receipt;
                facts.Add(new(row.AdvertiserId,true,state.Paid,state.Fulfilled,receipt?.PaymentIntentId,null,Provenance:provenance));
            }
            await tx.CommitAsync(ct);
        }catch(Exception ex) when(ex is InvalidOperationException or DbUpdateException or Npgsql.NpgsqlException)
        {return Ok(StarterCustomerLifecycle.Project(null,false,DateTimeOffset.UtcNow,host.IsProduction()));}
        var unique=StarterCustomerLifecycle.UniqueIntents(facts);
        var reads=receipts.Where(x=>unique.Contains(x.Value.PaymentIntentId)).ToArray();
        if(reads.Length>MaxLifecyclePaidOrders)
            return StatusCode(503,new{error="More paid orders than the bounded live read; engineering review required."});
        var reader=HttpContext.RequestServices.GetRequiredService<StarterLivePaymentReadback>();
        foreach(var (index,receipt) in reads)facts[index]=facts[index] with{Stripe=await reader.ReadCurrent(receipt,ct)};
        return Ok(StarterCustomerLifecycle.Project(facts,true,DateTimeOffset.UtcNow,host.IsProduction()));
    }

    // Factory research leads (#481) through the existing #768 channel, with a market-level shortlist of verified
    // Bliss creators holding available inventory. Research-only: no consent, outreach, quote, offer or placement authority.
    [HttpGet("research-leads")]
    public async Task<IActionResult> ResearchLeads([FromQuery] string? market,[FromServices] IConfiguration config,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(market is null||!ResearchLeadMatching.Markets.Contains(market))return BadRequest();
        var read=await new GeminiFactoryInspectionReads(config).ResearchLeadsAsync(market,ct);
        var snapshot=read.Status=="OK"&&read.Data is System.Text.Json.JsonElement data?ResearchLeadMatching.Parse(data,market,DateTimeOffset.UtcNow):null;
        var status=read.Status=="OK"&&snapshot is null?"ERROR":read.Status;
        var reason=read.Status=="OK"&&snapshot is null?"RESEARCH_LEADS_CONTRACT_INVALID":read.Reason;
        if(snapshot is null)return Ok(new{source=read.Source,status,reason,observedAtUtc=read.ObservedAtUtc,evidenceSha256=read.EvidenceSha256,
            evidenceReference=read.EvidenceReference,market,generatedAt=(DateTimeOffset?)null,summary=(object?)null,leads=Array.Empty<object>(),
            creatorSupply="NOT_READ",consent="NONE",outreachAuthorized=false});
        ResearchLeadMatching.Supply? supply=null;
        try{
            // Canonical eligibility (Task 6, same as reconsideration and placement): VERIFIED creator with a slot that is
            // IsAvailable and placeable per the hold ledger; ranked by those slots before the cap. Over the bound: unknown.
            var slotRows=await db.AdInventorySlots.AsNoTracking()
                .Where(s=>s.IsAvailable&&s.ContentItem.Creator.AuthorityStatus=="VERIFIED"&&s.ContentItem.Creator.CountryCode!=null
                    &&s.ContentItem.Creator.CountryCode.ToUpper()==market)
                .OrderBy(s=>s.Id).Select(s=>new{s.Id,s.ContentItem.CreatorId,s.ContentItem.Creator.Name,s.ContentItem.Creator.PrimaryLanguage})
                .Take(CommercialPlacementOffer.MaxLedgerSlots+1).ToListAsync(ct);
            if(slotRows.Count>CommercialPlacementOffer.MaxLedgerSlots)throw new InvalidOperationException("Inventory ledger bound exceeded.");
            var slotStates=await CommercialPlacementOffer.LedgerStates(db,slotRows.Select(x=>x.Id).ToArray(),DateTime.UtcNow,ct);
            var rows=slotRows.Where(x=>InventoryHoldLedger.Available(slotStates[x.Id])).GroupBy(x=>(x.CreatorId,x.Name,x.PrimaryLanguage))
                .Select(g=>new{Id=g.Key.CreatorId,g.Key.Name,g.Key.PrimaryLanguage,Slots=g.Count()})
                .OrderByDescending(c=>c.Slots).ThenBy(c=>c.Id).Take(ResearchLeadMatching.MaxCandidates+1).ToList();
            supply=new(rows.Take(ResearchLeadMatching.MaxCandidates).Select(c=>new ResearchLeadMatching.CreatorSupply(c.Id,c.Name,c.PrimaryLanguage,c.Slots)).ToArray(),
                rows.Count<=ResearchLeadMatching.MaxCandidates);
        }catch(Exception ex) when(ex is InvalidOperationException or DbUpdateException or Npgsql.NpgsqlException){supply=null;}
        // Industry shortlists only from active reviewed evidence; schema absent or read failure stays unknown.
        Dictionary<string,ResearchLeadMatching.Supply?>? industry=null;string industryEvidence;
        try{
            if(!await CreatorIndustryEvidenceStore.SchemaPresent(db,ct))industryEvidence="SCHEMA_NOT_APPLIED";
            else{
                industry=new(StringComparer.Ordinal);
                foreach(var key in snapshot.Leads.Select(l=>l.Industry).Where(CreatorIndustryEvidenceStore.Industries.Contains).Distinct()){
                    var ranked=await CreatorIndustryEvidenceStore.RankedAsync(db,market,key,ResearchLeadMatching.MaxCandidates,ct);
                    industry[key]=new(ranked.Take(ResearchLeadMatching.MaxCandidates).Select(c=>new ResearchLeadMatching.CreatorSupply(c.CreatorId,c.Name,c.PrimaryLanguage,c.AvailableSlots)).ToArray(),
                        ranked.Count<=ResearchLeadMatching.MaxCandidates);
                }
                industryEvidence="READ";
            }
        }catch(Exception ex) when(ex is InvalidOperationException or DbUpdateException or Npgsql.NpgsqlException){industry=null;industryEvidence="UNAVAILABLE";}
        return Ok(new{source=read.Source,status,reason,observedAtUtc=read.ObservedAtUtc,evidenceSha256=read.EvidenceSha256,
            evidenceReference=read.EvidenceReference,market,generatedAt=snapshot.GeneratedAt,
            summary=new{matched=snapshot.Matched,listed=snapshot.Leads.Count,truncated=snapshot.Truncated,byMarket=snapshot.ByMarket,byIndustry=snapshot.ByIndustry,
                canonicalIdentity=snapshot.CanonicalIdentity,distinctBusinesses=snapshot.DistinctBusinesses},
            leads=ResearchLeadMatching.Match(snapshot,supply,industry),creatorSupply=supply is null?"UNAVAILABLE":supply.Complete?"COMPLETE":"TOP_"+ResearchLeadMatching.MaxCandidates,
            industryEvidence,creatorGeographyBasis=CreatorMarketMap.GeographyBasis,creatorGeographyVerified=false,
            creatorLanguageBasis=CreatorMarketMap.LanguageBasis,consent="NONE",outreachAuthorized=false});
    }

    // AGM-019 Task 3: localized creator opportunity map for one market. Factory 059 (v1) / 064 (v2) demand aggregates (heuristic, no
    // identifiers) beside counted verified-creator supply by declared language. Declared geography/language is never verified.
    [HttpGet("creator-market-map")]
    public async Task<IActionResult> CreatorMarketMapRead([FromQuery] string? market,[FromServices] IConfiguration config,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(market is null||!CreatorMarketMap.MarketLanguages.ContainsKey(market))return BadRequest();
        var read=await new GeminiFactoryInspectionReads(config).MarketIntelligenceAsync(market,ct);
        var demand=read.Status=="OK"&&read.Data is System.Text.Json.JsonElement data?CreatorMarketMap.ParseDemand(data,market):null;
        var status=read.Status=="OK"&&demand is null?"ERROR":read.Status;
        var reason=read.Status=="OK"&&demand is null?"MARKET_INTELLIGENCE_CONTRACT_INVALID":read.Reason;
        CreatorMarketMap.SupplySnapshot snap;
        try{snap=await CreatorMarketMap.ReadSupplyAsync(db,market,DateTime.UtcNow,ct);}
        catch(Exception ex) when(ex is InvalidOperationException or DbUpdateException or Npgsql.NpgsqlException){snap=new(null,null,"UNAVAILABLE");}
        var supply=snap.Market;
        return Ok(new{schema=CreatorMarketMap.Schema,market,
            factory=new{source=read.Source,status,reason,observedAtUtc=read.ObservedAtUtc,evidenceSha256=read.EvidenceSha256,evidenceReference=read.EvidenceReference},
            demand=demand is null?null:new{schema=demand.Version=="v2"?CreatorMarketMap.FactorySchemaV2:CreatorMarketMap.FactorySchemaV1,
                basis="HELD_LISTING_FIELDS_ONLY",verification="HEURISTIC_NOT_VERIFIED",
                // v1 provides no language evidence; v2 states it is UNKNOWN. Either way nothing is inferred.
                languageEvidence=demand.Version=="v2"?"UNKNOWN":"NOT_PROVIDED",
                sourceProvenance=demand.Version=="v2"?"STORED_RUN_LINEAGE_NOT_VERIFICATION":"NOT_PROVIDED",
                operationallyApproved=demand.OperationallyApproved,complete=demand.Complete,
                cityMarkets=demand.CityMarkets,marketsComplete=demand.MarketsComplete,listings=demand.Listings,verifiedResearchListings=demand.Verified,
                unreviewedListings=demand.Unreviewed,phoneNative=demand.PhoneNative,phoneForeign=demand.PhoneForeign,phoneUnknown=demand.PhoneUnknown,
                ownWebsites=demand.OwnWebsites,websiteNative=demand.WebsiteNative,multiLocationListings=demand.MultiLocationListings,
                lineage=demand.Lineage is not { } g?null:new{addresses=g.Addresses,addressCity=g.AddressCity,addressCountry=g.AddressCountry,
                    addressUnattributed=g.AddressUnattributed,sourceLinked=g.SourceLinked,sourceMismatched=g.SourceMismatched,
                    sourceUnlinked=g.SourceUnlinked,evidenceDigestInvalid=g.EvidenceDigestInvalid},
                bigFishCandidates=demand.BigFishCandidates,bigFishCrossMarketListed=demand.BigFishCrossMarketListed,bigFishTruncated=demand.BigFishTruncated,
                bigFishMultiplePhoneIdentitiesListed=demand.BigFishMultiplePhoneIdentitiesListed,bigFishUnknownGroupingListed=demand.BigFishUnknownGroupingListed},
            supply=supply is null?null:new{verifiedCreatorsWithAvailableInventory=supply.Creators,availableSlots=supply.AvailableSlots,heldSlots=supply.HeldSlots,
                exhaustedSlots=supply.ExhaustedSlots,ledgerInvalidSlots=supply.LedgerInvalidSlots,
                localLanguageCreators=CreatorMarketMap.LocalLanguageCreators(supply),
                byDeclaredLanguage=supply.ByLanguage.Select(l=>new{language=l.Language,creators=l.Creators,availableSlots=l.AvailableSlots,marketLanguage=l.MarketLanguage}),
                languagesTruncated=supply.LanguagesTruncated},
            creatorSupply=snap.Status,availability="AVAILABLE_AND_PLACEABLE_BY_HOLD_LEDGER",snapshot="REPEATABLE_READ_READ_ONLY",
            unattributedGeographyCreators=snap.UnattributedCreators,
            geographyBasis=CreatorMarketMap.GeographyBasis,geographyVerified=false,
            languageBasis=CreatorMarketMap.LanguageBasis,languageVerified=false,marketLanguageRule="HEURISTIC_PRIMARY_SUBTAG",
            coverage=CreatorMarketMap.Coverage(demand,supply),
            consent="NONE",outreachAuthorized=false,commercialMatch=false});
    }

    // Evidence-backed creator industry classification: reviewed, attributed, append-only, one-time revocation.
    public sealed record CreatorIndustryRequest(Guid CreatorId,Guid? ContentItemId,string? Industry,string? EvidenceReference,string? EvidenceSha256,bool EvidenceReviewed);
    public sealed record CreatorIndustryRevocation(Guid EvidenceId,string? Reason,bool Confirmed);

    [HttpGet("creator-industry")]
    public async Task<IActionResult> CreatorIndustry([FromQuery] Guid creatorId,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        if(creatorId==Guid.Empty)return BadRequest();
        if(!await CreatorIndustryEvidenceStore.SchemaPresent(db,ct))return Conflict(new{error="Creator industry evidence schema is not applied."});
        // Active evidence is read independently of history (at most one per industry, so <= 9 rows);
        // history is the newest 100 rows with an explicit truncation flag.
        var active=await db.Database.SqlQuery<CreatorIndustryEvidenceStore.Record>($"""
            SELECT "Id","CreatorId","ContentItemId","Industry","EvidenceReference","EvidenceSha256","ReviewerSubject","ReviewedAt",
                   "RevokedAt","RevokedBy","RevocationReason"
            FROM "CreatorIndustryEvidence" WHERE "CreatorId" = {creatorId} AND "RevokedAt" IS NULL ORDER BY "Industry"
            """).ToListAsync(ct);
        var history=await db.Database.SqlQuery<CreatorIndustryEvidenceStore.Record>($"""
            SELECT "Id","CreatorId","ContentItemId","Industry","EvidenceReference","EvidenceSha256","ReviewerSubject","ReviewedAt",
                   "RevokedAt","RevokedBy","RevocationReason"
            FROM "CreatorIndustryEvidence" WHERE "CreatorId" = {creatorId} ORDER BY "ReviewedAt" DESC, "Id" LIMIT 101
            """).ToListAsync(ct);
        return Ok(new{creatorId,active,history=history.Take(100),historyTruncated=history.Count>100});
    }

    [HttpPost("creator-industry")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> RecordCreatorIndustry([FromBody] CreatorIndustryRequest request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        var invalid=request.CreatorId==Guid.Empty||request.ContentItemId==Guid.Empty||!request.EvidenceReviewed?"REQUEST_INVALID"
            :CreatorIndustryEvidenceStore.Validate(request.Industry,request.EvidenceReference,request.EvidenceSha256);
        if(invalid is not null)return BadRequest(new{error=invalid});
        var subject=User.FindFirst("sub")!.Value;
        try{
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct);
            if(!await CreatorIndustryEvidenceStore.SchemaPresent(db,ct))return Conflict(new{error="Creator industry evidence schema is not applied."});
            if(!await db.Creators.AnyAsync(c=>c.Id==request.CreatorId&&c.AuthorityStatus=="VERIFIED",ct))return NotFound(new{error="Verified creator required."});
            if(request.ContentItemId is Guid item&&!await db.ContentItems.AnyAsync(x=>x.Id==item&&x.CreatorId==request.CreatorId,ct))
                return NotFound(new{error="Content item must belong to this creator."});
            var id=Guid.NewGuid();var reference=request.EvidenceReference!.Trim();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "CreatorIndustryEvidence" ("Id","CreatorId","ContentItemId","Industry","EvidenceReference","EvidenceSha256","ReviewerSubject","ReviewedAt")
                VALUES ({id},{request.CreatorId},{request.ContentItemId},{request.Industry},{reference},{request.EvidenceSha256},{subject},now())
                """,ct);
            await tx.CommitAsync(ct);
            return Ok(new{evidenceId=id,creatorId=request.CreatorId,industry=request.Industry,reviewerRecorded=true,commercialMatch=false});
        }catch(Npgsql.PostgresException pg) when(pg.SqlState==Npgsql.PostgresErrorCodes.UniqueViolation)
        {return Conflict(new{error="Active evidence for this creator and industry already exists. Revoke it first to replace it."});}
        catch(Npgsql.PostgresException pg) when(pg.SqlState==Npgsql.PostgresErrorCodes.SerializationFailure){return Conflict();}
    }

    [HttpPost("creator-industry/revoke")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> RevokeCreatorIndustry([FromBody] CreatorIndustryRevocation request,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        var reason=request.Reason?.Trim();
        if(request.EvidenceId==Guid.Empty||!request.Confirmed||reason is not {Length:>0 and <=300}||reason.Any(char.IsControl))return BadRequest();
        if(!await CreatorIndustryEvidenceStore.SchemaPresent(db,ct))return Conflict(new{error="Creator industry evidence schema is not applied."});
        var subject=User.FindFirst("sub")!.Value;
        var changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "CreatorIndustryEvidence" SET "RevokedAt"=now(),"RevokedBy"={subject},"RevocationReason"={reason}
            WHERE "Id"={request.EvidenceId} AND "RevokedAt" IS NULL
            """,ct);
        return changed==1?Ok(new{evidenceId=request.EvidenceId,revoked=true}):Conflict(new{error="Active evidence not found."});
    }

    [HttpGet("reconsideration")]
    public async Task<IActionResult> Reconsider(CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        if(!auth.StaffCreativePreparationRequested||!StaffCreativeReadinessController.IsStaff(User,auth))return StatusCode(403);
        // Task 7: the shared bounded load (same supply predicate as staff formation and the automatic pass).
        var load=await CommercialReconsideration.LoadAsync(db,DateTime.UtcNow,ct);
        if(load.Result is null)return Conflict(new{error=load.Error,demandBound=CommercialReconsideration.MaxDemand,supplyBound=CommercialReconsideration.MaxSupply});
        return Ok(load.Result);
    }
}
