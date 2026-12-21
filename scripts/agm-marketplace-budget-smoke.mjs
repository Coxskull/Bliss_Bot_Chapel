import {evaluateLocalReachInventory} from "../supabase/functions/alpha-public-intake/local-reach-matching.mjs";
import assert from "node:assert/strict";
import {runSyntheticBudgetWorkflow,evaluateVerifiedInventory,calculateSustainableQuote,parseBudgetToMinor,MARKET_CURRENCIES} from "../supabase/functions/alpha-public-intake/marketplace-budget.mjs";
import {normalizeStructuredAdvertiser,BUDGET_NOTICE,INTAKE_MARKET_CURRENCIES} from "../supabase/functions/alpha-public-intake/marketplace-intake.mjs";

const now="2026-11-08T12:00:00.000Z";
const structured=normalizeStructuredAdvertiser({
  budget_amount:"900.00",budget_currency:"PHP",market_code:"MANILA",
  campaign_objective:"awareness",preferred_media_formats:["podcast","radio"],
  audience_requirements:"",preferred_languages:["English","Filipino"],contact_consent:true
});
assert.equal(BUDGET_NOTICE,"AGM-FULL-SPECTRUM-BUDGET-2026-11-08-V1");
assert.equal(structured.market,"Manila, Philippines");
assert.equal(structured.budget_amount_minor,90000);
assert.equal(structured.audience_requirements,null);
assert.throws(()=>normalizeStructuredAdvertiser({
  budget_amount:"900",budget_currency:"USD",market_code:"MANILA",
  campaign_objective:"awareness",preferred_media_formats:["podcast"],
  preferred_languages:["English"],contact_consent:true
}),/INVALID_OR_UNCONSENTED_ADVERTISER_INTAKE/);
assert.throws(()=>normalizeStructuredAdvertiser({
  budget_amount:"1000.25",budget_currency:"IDR",market_code:"JAKARTA",
  campaign_objective:"awareness",preferred_media_formats:["podcast"],
  preferred_languages:["English"],contact_consent:true
}),/CURRENCY_PRECISION/);
assert.throws(()=>normalizeStructuredAdvertiser({
  budget_amount:"900",budget_currency:"PHP",market_code:"MANILA",
  campaign_objective:"awareness",preferred_media_formats:["podcast"],
  preferred_languages:["English"],contact_consent:false
}),/INVALID_OR_UNCONSENTED_ADVERTISER_INTAKE/);
assert.deepEqual(Object.keys(MARKET_CURRENCIES).sort(),["BUCHAREST","JAKARTA","KUALA_LUMPUR","LISBON","MADRID","MANILA","MEDELLIN","PANAMA_CITY","SANTO_DOMINGO","VILNIUS"]);
assert.equal(parseBudgetToMinor("900.00","PHP"),90000);
for(const [market,currency,label] of [["BUCHAREST","RON","Bucharest, Romania"],["MADRID","EUR","Madrid, Spain"],["LISBON","EUR","Lisbon, Portugal"],["VILNIUS","EUR","Vilnius, Lithuania"]]){
 const input={budget_amount:"149.25",budget_currency:currency,market_code:market,campaign_objective:"sales",preferred_media_formats:["digital_creator"],preferred_languages:["English"],contact_consent:true};
 const normalized=normalizeStructuredAdvertiser(input);
 assert.equal(normalized.market,label);assert.equal(normalized.budget_amount_minor,14925);
 assert.equal(INTAKE_MARKET_CURRENCIES[market],currency);
 assert.equal(MARKET_CURRENCIES[market],currency);
 assert.throws(()=>normalizeStructuredAdvertiser({...input,budget_currency:currency==="EUR"?"RON":"EUR"}),/INVALID_OR_UNCONSENTED/);
 assert.throws(()=>normalizeStructuredAdvertiser({...input,contact_consent:false}),/INVALID_OR_UNCONSENTED/);
 assert.throws(()=>normalizeStructuredAdvertiser({...input,budget_amount:"149.251"}),/CURRENCY_PRECISION/);
}
assert.equal(parseBudgetToMinor("100000","IDR"),100000);
assert.throws(()=>parseBudgetToMinor("1000.25","IDR"),/CURRENCY_PRECISION/);
assert.throws(()=>parseBudgetToMinor("1,000","PHP"),/INVALID_BUDGET/);
const evidence={status:"VERIFIED",sourceRef:"SYNTHETIC_FIXTURE_SOURCE",
  sha256:"a".repeat(64),observedAt:"2026-11-07T12:00:00.000Z",expiresAt:"2026-12-08T12:00:00.000Z"};
const brief={kind:"advertiser",intakeId:"SYNTHETIC-INTAKE-001",
  contactName:"Synthetic Market Buyer",contactEmail:"buyer@example.invalid",
  budgetMinor:90000,currency:"PHP",marketCode:"MANILA",objective:"awareness",
  preferredMediaFormats:["podcast","digital_creator"],audienceRequirements:"Synthetic Manila audience",minimumTargetMarketShareBasisPoints:5000,
  languages:["English","Filipino"],contactConsent:true};
const policy={policyId:"SYNTHETIC-MARGIN-POLICY-01",
  minimumContributionMinor:10000,minimumContributionBasisPoints:1500};
const planningQuote=calculateSustainableQuote({
  kind:"PLANNING_ONLY",marketCode:"MANILA",currency:"PHP",budgetCurrency:"PHP",
  budgetMinor:90000,customerRequirements:"Synthetic advertiser requests a local awareness plan.",
  requirementsVerified:true,customerRequirementsEvidence:evidence,
  scope:"One campaign brief, channel plan, and measurement outline.",
  scopeConfirmed:true,scopeEvidence:evidence,
  deliveryCapacity:{status:"CONFIRMED",ownerRef:"SYNTHETIC-OPERATOR",
    windowStart:"2026-11-10T00:00:00.000Z",windowEnd:"2026-11-20T00:00:00.000Z"},
  capacityEvidence:evidence,
  terms:{status:"CONFIRMED",reference:"SYNTHETIC-TERMS-V1"},termsEvidence:evidence,
  laborCostEvidence:evidence,deliveryCostEvidence:evidence,
  processingCostEvidence:evidence,alphaFeeEvidence:evidence,taxEvidence:evidence,
  costs:{creatorCompensationMinor:0,alphaFeeMinor:30000,laborMinor:10000,
    deliveryMinor:2000,paymentProcessingMinor:1000,taxMinor:1000}
},policy,new Date(now));
assert.equal(planningQuote.eligible,true);
assert.equal(planningQuote.status,"DRAFT");
assert.equal(planningQuote.costs.totalAdvertiserCostMinor,44000);
assert.equal(planningQuote.costs.contributionMinor,16000);
assert.equal(planningQuote.costs.creatorCompensationMinor,0);
assert.equal(planningQuote.serviceType,"PLANNING_ONLY");
const noCapacityQuote=calculateSustainableQuote({
  kind:"PLANNING_ONLY",marketCode:"MANILA",currency:"PHP",budgetCurrency:"PHP",
  budgetMinor:90000,customerRequirements:"Synthetic advertiser requirements.",
  requirementsVerified:true,customerRequirementsEvidence:evidence,
  scope:"One campaign brief.",scopeConfirmed:true,scopeEvidence:evidence,
  terms:{status:"CONFIRMED",reference:"SYNTHETIC-TERMS-V1"},termsEvidence:evidence,
  laborCostEvidence:evidence,deliveryCostEvidence:evidence,
  processingCostEvidence:evidence,alphaFeeEvidence:evidence,taxEvidence:evidence,
  costs:{alphaFeeMinor:30000,laborMinor:10000,deliveryMinor:2000,
    paymentProcessingMinor:1000,taxMinor:1000}
},policy,new Date(now));
assert.equal(noCapacityQuote.reason,"DELIVERY_CAPACITY_UNVERIFIED");
assert.equal(calculateSustainableQuote({
  kind:"PLANNING_ONLY",marketCode:"MANILA",currency:"PHP",budgetCurrency:"PHP",
  budgetMinor:90000,costs:{alphaFeeMinor:30000,laborMinor:10000,deliveryMinor:2000,
    paymentProcessingMinor:1000,taxMinor:1000}
},policy,new Date(now)).reason,"CUSTOMER_REQUIREMENTS_UNVERIFIED");


const offer=(o)=>({status:"AVAILABLE",verifiedInventory:true,marketCode:"MANILA",currency:"PHP",
  mediaFormat:"podcast",languages:["English"],verifiedAudience:12000,
  audienceEvidence:evidence,availabilityEvidence:evidence,geographyEvidence:evidence,
  targetMarketShareBasisPoints:8000,priceEvidence:evidence,
  taxEvidence:evidence,creatorAgreement:{status:"ACCEPTED",agreementRef:"SYNTHETIC-CREATOR-AGREEMENT"},
  ...o});
const offers=[
  offer({offerId:"SYNTHETIC-PREMIUM-60S",creatorId:"SYNTHETIC-CREATOR-A",
    scope:"60-second host read",costs:{creatorCompensationMinor:65000,alphaFeeMinor:30000,
      paymentProcessingMinor:4000,fulfillmentMinor:4000,taxMinor:0}}),
  offer({offerId:"SYNTHETIC-ENTRY-15S",creatorId:"SYNTHETIC-CREATOR-B",
    scope:"15-second intro",costs:{creatorCompensationMinor:15000,alphaFeeMinor:15000,
      paymentProcessingMinor:1000,fulfillmentMinor:2000,taxMinor:0}}),
  offer({offerId:"SYNTHETIC-UNVERIFIED",creatorId:"SYNTHETIC-CREATOR-C",
    audienceEvidence:{...evidence,status:"SELF_REPORTED"},
    costs:{creatorCompensationMinor:1,alphaFeeMinor:1,paymentProcessingMinor:0,fulfillmentMinor:0,taxMinor:0}})
];
assert.doesNotThrow(()=>evaluateVerifiedInventory({...brief,audienceRequirements:null},offers,policy,{now}));
let crmPayload,opportunityPayload;
const result=await runSyntheticBudgetWorkflow({brief,policy,offers,now,
  crm:{upsertContact:async x=>(crmPayload=x,{id:"SYNTHETIC-CRM-CONTACT-01"})},
  marketplace:{createPendingOpportunity:async x=>(opportunityPayload=x,
    {id:"SYNTHETIC-MARKETPLACE-OPPORTUNITY-01",status:x.status})}});
assert.equal(result.fixture,"SYNTHETIC_ONLY");
assert.equal(crmPayload.consent,true);
assert.equal(crmPayload.budgetMinor,90000);
assert.equal(opportunityPayload.crmContactId,"SYNTHETIC-CRM-CONTACT-01");
assert.equal(result.opportunityStatus,"SYNTHETIC_PENDING_REVIEW");
assert.equal(result.evaluation.result,"LOWER_COST_ALTERNATIVE");
assert.equal(result.evaluation.preferred.offerId,"SYNTHETIC-ENTRY-15S");
assert.equal(result.evaluation.overBudget[0].offerId,"SYNTHETIC-PREMIUM-60S");
assert.equal(result.evaluation.overBudget[0].quote.costs.creatorCompensationMinor,65000);
assert.equal(result.evaluation.preferred.quote.costs.creatorCompensationMinor,15000);
assert.equal(result.evaluation.preferred.quote.costs.alphaFeeMinor,15000);
assert.ok(result.evaluation.preferred.quote.costs.contributionMinor>=policy.minimumContributionMinor);
assert.equal(result.evaluation.rejectedCount,1);
const weakGeo=evaluateVerifiedInventory(brief,[offer({offerId:"SYNTHETIC-WEAK-GEO",targetMarketShareBasisPoints:2000})],policy,{now});
assert.equal(weakGeo.result,"NO_SUSTAINABLE_MATCH");
assert.throws(()=>evaluateVerifiedInventory({...brief,contactConsent:false},offers,policy,{now}),/INVALID_OR_UNCONSENTED/);
const noPolicy=await evaluateVerifiedInventory(brief,[offer({offerId:"SYNTHETIC-NO-POLICY"})],null,{now});
assert.equal(noPolicy.result,"NO_SUSTAINABLE_MATCH");
console.log("Synthetic acceptance: consented intake -> CRM contact -> pending marketplace opportunity -> verified inventory -> sustainable quote -> lower-cost alternative; no provider calls.");

/* AGM-015 synthetic local reach equivalence and budget-first alternatives.
   These are measured fixture inputs, not live audience figures or quotations. */
const localBrief={...brief,minimumTargetMarketShareBasisPoints:0,localReachRequirement:{
  serviceAreaCode:"SYNTHETIC-MANILA-DISTRICT",measurementWindow:"SYNTHETIC-30D",
  minimumEligibleImpressions:1000,serviceAreaEvidence:evidence
}};
const reach=(eligibleImpressions)=>({serviceAreaCode:"SYNTHETIC-MANILA-DISTRICT",
  measurementWindow:"SYNTHETIC-30D",unit:"ELIGIBLE_IMPRESSIONS",eligibleImpressions,evidence});
const national=offer({offerId:"SYNTHETIC-NATIONAL",scope:"National inventory",verifiedAudience:100000,
  targetMarketShareBasisPoints:100,localReach:reach(1000),
  costs:{creatorCompensationMinor:45000,alphaFeeMinor:25000,paymentProcessingMinor:1000,fulfillmentMinor:1000,taxMinor:0}});
const localCreator=offer({offerId:"SYNTHETIC-LOCAL",scope:"Local inventory",verifiedAudience:2000,
  targetMarketShareBasisPoints:5000,localReach:reach(1000),
  costs:{creatorCompensationMinor:15000,alphaFeeMinor:15000,paymentProcessingMinor:1000,fulfillmentMinor:1000,taxMinor:0}});
const localMatch=evaluateLocalReachInventory(localBrief,[national,localCreator],policy,{now});
assert.equal(localMatch.preferred.offerId,"SYNTHETIC-LOCAL");
assert.equal(localMatch.preferred.localReach.eligibleImpressions,1000);
assert.equal(localMatch.alternatives[0].offerId,"SYNTHETIC-NATIONAL");
const betterReach={...national,localReach:reach(3000)};
assert.equal(evaluateLocalReachInventory(localBrief,[betterReach,localCreator],policy,{now}).preferred.offerId,"SYNTHETIC-NATIONAL");
assert.equal(evaluateLocalReachInventory({...localBrief,budgetMinor:40000},[betterReach,localCreator],policy,{now}).preferred.offerId,"SYNTHETIC-LOCAL");
for(const bad of [undefined,{...reach(1000),unit:"FOLLOWERS"},{...reach(1000),serviceAreaCode:"WRONG"},{...reach(1000),measurementWindow:"WRONG"},reach(999),{...reach(1000),evidence:{...evidence,status:"SELF_REPORTED"}}]){
  assert.equal(evaluateLocalReachInventory(localBrief,[{...national,localReach:bad}],policy,{now}).result,"NO_SUSTAINABLE_MATCH");
}
assert.throws(()=>evaluateLocalReachInventory({...localBrief,localReachRequirement:{...localBrief.localReachRequirement,minimumEligibleImpressions:0}},[localCreator],policy,{now}),/INVALID_LOCAL_REACH_REQUIREMENT/);

/* AGM-GLOBAL-DYNAMIC-PRICING-014 European market parity in budget & local reach evaluators. */
for(const [market,currency] of [["BUCHAREST","RON"],["MADRID","EUR"],["LISBON","EUR"],["VILNIUS","EUR"]]){
  const euBrief={...localBrief,marketCode:market,currency,budgetMinor:50000,
    localReachRequirement:{...localBrief.localReachRequirement,serviceAreaCode:`SYNTHETIC-${market}-METRO`}};
  const euOffer=offer({offerId:`SYNTHETIC-${market}-60S`,marketCode:market,currency,
    scope:"60-second host read",
    localReach:{...reach(2000),serviceAreaCode:`SYNTHETIC-${market}-METRO`},
    costs:{creatorCompensationMinor:20000,alphaFeeMinor:15000,paymentProcessingMinor:1000,fulfillmentMinor:1000,taxMinor:0}});
  const euMatch=evaluateLocalReachInventory(euBrief,[euOffer],policy,{now});
  assert.equal(euMatch.result,"MATCH_FOUND");
  assert.equal(euMatch.preferred.offerId,`SYNTHETIC-${market}-60S`);
  assert.equal(euMatch.preferred.quote.currency,currency);
  assert.throws(()=>evaluateLocalReachInventory({...euBrief,currency:currency==="EUR"?"RON":"EUR"},[euOffer],policy,{now}),/INVALID_OR_UNCONSENTED_BUDGET_BRIEF/);
  assert.throws(()=>evaluateVerifiedInventory({...euBrief,currency:"USD"},[euOffer],policy,{now}),/INVALID_OR_UNCONSENTED_BUDGET_BRIEF/);
}
console.log("AGM-015 local reach and European market parity fixtures verified.");

/* Every accepted offer uses the same market and currency as its validated brief,
   including on the over-budget path. A malformed offer cannot hide a good one. */
for (const marketCode of ["MADRID","LISBON","BUCHAREST","VILNIUS","MEDELLIN","SANTO_DOMINGO","MANILA","KUALA_LUMPUR"]) {
  const currency=MARKET_CURRENCIES[marketCode];
  const request={...brief,marketCode,currency};
  const lower=Object.freeze({...offers[1],marketCode:marketCode.toLowerCase(),currency:currency.toLowerCase()});
  const exact=lower.costs.creatorCompensationMinor+lower.costs.alphaFeeMinor+
    lower.costs.paymentProcessingMinor+lower.costs.fulfillmentMinor+lower.costs.taxMinor;
  const fit=evaluateVerifiedInventory({...request,budgetMinor:exact},[lower],policy,{now});
  const short=evaluateVerifiedInventory({...request,budgetMinor:exact-1},[lower],policy,{now});
  assert.equal(short.preferred,null);
  for (const item of [fit.preferred, short.overBudget[0]]) {
    assert.equal(item.marketCode,marketCode);
    assert.equal(item.quote.currency,currency);
    assert.equal(item.quote.costs.totalAdvertiserCostMinor,exact);
  }
  const direct=calculateSustainableQuote(lower,policy,new Date(now));
  assert.equal(direct.eligible,true);
  assert.equal(direct.currency,currency);
  for (const invalid of [{currency:currency==="EUR"?"PHP":"EUR"},{currency:"ZZZ"},
    {currency:undefined},{currency:123},{marketCode:"INVALID"},{marketCode:{}},{marketCode:undefined}]) {
    const result=calculateSustainableQuote({...lower,...invalid},policy,new Date(now));
    assert.equal(result.eligible,false);
    assert.equal(result.reason,"UNSUPPORTED_MARKET_OR_CURRENCY");
  }
  const mixed=evaluateVerifiedInventory(request,[{...lower,currency:123},
    {...lower,marketCode:{}},lower],policy,{now});
  assert.equal(mixed.rejectedCount,2);
  assert.equal(mixed.preferred.offerId,lower.offerId);
}
console.log("Eight pilot markets verified at and one minor unit below the quote, including malformed inventory.");

// Geographic share is an optional integer basis-point requirement, not a
// coercible value. Reject a malformed brief before any matching or CRM action;
// an invalid offer must not hide a valid candidate.
let geographicBriefRefusals=0, geographicOfferRefusals=0, geographicBoundaryMatches=0;
for (const marketCode of ["MADRID","LISBON","BUCHAREST","VILNIUS","MEDELLIN","SANTO_DOMINGO","MANILA","KUALA_LUMPUR"]) {
  const currency=MARKET_CURRENCIES[marketCode];
  const request={...localBrief,marketCode,currency};
  const candidate={...localCreator,marketCode,currency};
  const invalidMinimums=[-1,10001,0.5,NaN,Infinity,"5000","not-a-number",null,false,[],{}];
  for (const minimumTargetMarketShareBasisPoints of invalidMinimums) {
    const invalidBrief={...request,minimumTargetMarketShareBasisPoints};
    assert.throws(()=>evaluateVerifiedInventory(invalidBrief,[candidate],policy,{now}),/INVALID_OR_UNCONSENTED_BUDGET_BRIEF/);
    assert.throws(()=>evaluateLocalReachInventory(invalidBrief,[candidate],policy,{now}),/INVALID_OR_UNCONSENTED_BUDGET_BRIEF/);
    geographicBriefRefusals+=2;
  }
  let crmCalls=0;
  await assert.rejects(runSyntheticBudgetWorkflow({
    brief:{...request,minimumTargetMarketShareBasisPoints:"not-a-number"},offers:[candidate],policy,now,
    crm:{upsertContact:async()=>{crmCalls++;return {id:"UNEXPECTED"};}},
    marketplace:{createPendingOpportunity:async()=>{throw new Error("UNEXPECTED_OPPORTUNITY");}}
  }),/INVALID_OR_UNCONSENTED_BUDGET_BRIEF/);
  assert.equal(crmCalls,0,"Invalid geography must be refused before the CRM adapter");
  geographicBriefRefusals++;
  const invalidShares=[-1,10001,0.5,NaN,Infinity,"5000",null,undefined];
  for (const targetMarketShareBasisPoints of invalidShares) {
    const bad={...candidate,offerId:"SYNTHETIC-INVALID-SHARE",targetMarketShareBasisPoints};
    for (const evaluate of [evaluateVerifiedInventory,evaluateLocalReachInventory]) {
      const result=evaluate(request,[bad,candidate],policy,{now});
      assert.equal(result.rejectedCount,1);
      assert.equal(result.preferred.offerId,candidate.offerId);
      geographicOfferRefusals++;
    }
  }
  const {minimumTargetMarketShareBasisPoints:unused,...optional}=request;
  for (const evaluate of [evaluateVerifiedInventory,evaluateLocalReachInventory]) {
    for (const min of [undefined,0,5000,10000]) {
      const validBrief=min===undefined?optional:{...request,minimumTargetMarketShareBasisPoints:min};
      const exact={...candidate,targetMarketShareBasisPoints:min??0};
      assert.equal(evaluate(validBrief,[exact],policy,{now}).preferred.offerId,candidate.offerId);
      geographicBoundaryMatches++;
      if (min>0) {
        assert.equal(evaluate(validBrief,[{...exact,targetMarketShareBasisPoints:min-1}],policy,{now}).result,"NO_SUSTAINABLE_MATCH");
        geographicOfferRefusals++;
      }
    }
  }
}
assert.equal(geographicBriefRefusals,184);
assert.equal(geographicOfferRefusals,160);
assert.equal(geographicBoundaryMatches,64);
console.log(`Geographic share guard: ${geographicBriefRefusals} invalid-brief refusals, ${geographicOfferRefusals} invalid/below-minimum offer refusals and ${geographicBoundaryMatches} accepted boundaries across eight pilot markets; zero CRM calls on malformed briefs.`);
