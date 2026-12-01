// Private manual ALPHA-346 order tracking; never executes payment, dispatch or delivery.
// Node 20+: node scripts/alpha346-order-ledger.mjs QUOTE_INPUT.json EVENTS.json NEW_REPORT.json
// Replays operator evidence references; not a trusted Stripe or accounting ledger.
import {readFile,writeFile} from "node:fs/promises";
import {pathToFileURL} from "node:url";
import assert from "node:assert/strict";
import {estimateQuote} from "./alpha346-quote-costing.mjs";
import {deliverables} from "./alpha346-manual-proposal-gate.mjs";
export function replayOrder(quote, events, deliverables) {
  const ref=(x,n)=>{if(typeof x!=="string"||! /^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$/.test(x))throw Error("Invalid "+n);return x};
  const cents=(x)=>{if(!Number.isSafeInteger(x)||x<0||x>100000000)throw Error("Invalid cost or payment cents");return x};
  if(!quote||quote.currency!=="USD"||quote.status!=="DRAFT_NOT_SENT"||cents(quote.subtotal)<=0||!Number.isSafeInteger(quote.tax)||quote.tax<0||quote.tax>100000000||!Number.isSafeInteger(quote.total)||quote.total!==quote.subtotal+quote.tax)throw Error("Invalid source estimate");
  ref(quote.quoteId,"quote ID");
  if(!Array.isArray(events)||events.length>1000)throw Error("Invalid event list");
  const packageKind=quote.packageKind??"planning";
  if(!["planning","starter"].includes(packageKind))throw Error("Unknown service package");
  if(packageKind==="starter"&&quote.subtotal!==14900)throw Error("Invalid Starter price");
  const policyKeys=["termsVersion","refundVersion","privacyVersion","supportContact"];
  const policiesReady=()=>!!quote.policies&&Object.keys(quote.policies).length===policyKeys.length&&policyKeys.every(k=>Object.hasOwn(quote.policies,k)&&typeof quote.policies[k]==="string"&&quote.policies[k].trim().length>0&&!/^(pending|draft|unknown|tbd|unverified)/i.test(quote.policies[k].trim()));
  const version=quote.fulfillmentVersion??"legacy";
  if(!["legacy","starter-2026-11-30","starter-2026-12-01"].includes(version)||version!=="legacy"&&(packageKind!=="starter"||quote.revisions!==1))throw Error("Invalid fulfillment version");
  const intakeRequired=version==="starter-2026-12-01";
  const current=version==="starter-2026-11-30"||intakeRequired;
  const outputs=current?["static_or_carousel_creative_1","static_or_carousel_creative_2","short_vertical_or_social_video","advertising_copy_set_1","advertising_copy_set_2","advertising_copy_set_3"]:packageKind==="starter"?["brand_and_campaign_brief","custom_advertising_artwork","promotional_content_design","digital_marketing_materials","customer_review_and_delivery"]:deliverables;
  const state={quoteId:quote.quoteId,packageKind,currency:"USD",status:"AWAITING_ACCEPTANCE",expectedTotalCents:quote.total,serviceSubtotalCents:quote.subtotal,paymentCents:0,actualCostCents:0,costs:[],assignments:Object.fromEntries(outputs.map(d=>[d,{status:"UNASSIGNED"}])),events:0,evidenceStatus:"OPERATOR_REPORTED_NOT_INDEPENDENTLY_VERIFIED",revenueRecognized:false,contributionCents:null};
  if(current)Object.assign(state,{fulfillmentVersion:version,revisionRoundsUsed:0,includedRevisionRounds:1,customerApproval:null,deliveryHistory:[]});
  if(intakeRequired)Object.assign(state,{intakeStatus:"AWAITING_APPROVED_BRIEF",approvedBrief:null,paymentReportedAt:null,deliveryTarget:null,initialDeliveryWithinTarget:null});
  const updateTarget=()=>{if(intakeRequired&&state.approvedBrief&&state.paymentReportedAt){const start=Math.max(Date.parse(state.approvedBrief.at),Date.parse(state.paymentReportedAt));const iso=ms=>new Date(ms).toISOString().replace(".000Z","Z");state.deliveryTarget={startAt:iso(start),target48hAt:iso(start+48*3600000),target72hAt:iso(start+72*3600000),basis:"OPERATOR_REPORTED_PAYMENT_AND_APPROVED_BRIEF"};}};
  const seen=new Set(),evidenceSeen=new Set();let last="";
  for(const e of events){
    if(!e||typeof e!=="object")throw Error("Invalid event");
    if(e.quoteId!==quote.quoteId)throw Error("Event belongs to a different quotation");
    const id=ref(e.id,"event ID");if(seen.has(id))throw Error("Duplicate event");seen.add(id);
    if(typeof e.at!=="string"||!/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$/.test(e.at)||!Number.isFinite(Date.parse(e.at))||new Date(e.at).toISOString().replace(".000Z","Z")!==e.at||e.at<last)throw Error("Invalid event chronology");last=e.at;
    const ev=ref(e.evidenceRef,"private evidence reference");
    if(evidenceSeen.has(ev))throw Error("Duplicate evidence reference");evidenceSeen.add(ev);
    ref(e.operator,"operator ID");
    // An exception is a private operator-reported hold, not a refund or cancellation decision.
    if(state.status==="EXCEPTION_REVIEW_REQUIRED")throw Error("Order exception requires separate authorized resolution; no further fulfillment events permitted");
    switch(e.type){
      case "EXCEPTION_RECORDED":
        if(!["AWAITING_ACCEPTANCE","AWAITING_PAYMENT","PAID_REPORTED","IN_PRODUCTION","DELIVERED_REPORTED","CLOSED_REPORTED"].includes(state.status)||!["CANCELLATION_REQUEST","REFUND_REQUEST","PAYMENT_DISPUTE","DELIVERY_COMPLAINT"].includes(e.reason))throw Error("Invalid order exception");
        state.exception={reason:e.reason,priorStatus:state.status,evidenceRef:ev,reportedAt:e.at,caseReference:ref(e.caseReference,"private support case reference"),resolution:"PENDING_AUTHORIZED_REVIEW",refundAuthorized:false,refundExecuted:false};
        state.status="EXCEPTION_REVIEW_REQUIRED";state.revenueRecognized=false;state.contributionCents=null;break;
      case "ACCEPTANCE_RECORDED":
        if(state.status!=="AWAITING_ACCEPTANCE"||!policiesReady()||e.acceptedTotalCents!==quote.total)throw Error("Accepted scope, policy and exact total required");
        state.status="AWAITING_PAYMENT";break;
      case "PAYMENT_RECORDED":
        if(state.status!=="AWAITING_PAYMENT"||e.livemode!==true||e.currency!=="USD"||e.amountCents!==quote.total||e.providerStatus!=="succeeded")throw Error("Full successful live payment record required");
        if(e.checkoutReference!==quote.quoteId||!/^cs_live_[A-Za-z0-9]{8,200}$/.test(e.checkoutSessionId??"")||!/^pi_[A-Za-z0-9]{8,200}$/.test(e.paymentIntentId??""))throw Error("Matching Stripe live checkout and payment intent references required");
        if(packageKind==="planning"&&(e.paymentLinkId==="plink_1UfWXNH6XjUXn6bha65jeI1t"||e.productId==="prod_VguCvW3SA1yQUM"||e.priceId==="price_1UfWONH6XjUXn6bhPYLJNax5"))throw Error("Starter Package payment cannot settle a planning-only order");
        if(packageKind==="starter"&&(e.paymentLinkId!=="plink_1UfWXNH6XjUXn6bha65jeI1t"||e.priceId!=="price_1UfWONH6XjUXn6bhPYLJNax5"||e.productId!=="prod_VguCvW3SA1yQUM"))throw Error("Verified Starter Package payment-link, price and product references required");
        state.paymentCents=cents(e.amountCents);state.paymentReceipt={provider:"Stripe",checkoutSessionId:e.checkoutSessionId,paymentIntentId:e.paymentIntentId,checkoutReference:e.checkoutReference,...(packageKind==="starter"?{paymentLinkId:e.paymentLinkId,priceId:e.priceId,productId:e.productId}:{}),evidenceRef:ev,verification:"OPERATOR_REPORTED_NOT_INDEPENDENTLY_VERIFIED"};state.status="PAID_REPORTED";if(intakeRequired){state.paymentReportedAt=e.at;updateTarget();}break;
      case "INTAKE_APPROVED":
        if(!intakeRequired||!["AWAITING_PAYMENT","PAID_REPORTED"].includes(state.status)||state.approvedBrief!==null||e.completeBrief!==true||e.usableAssets!==true||e.rightsConfirmed!==true||e.languageConfirmed!==true)throw Error("Complete approved brief, usable assets, rights and language required");
        state.approvedBrief={at:e.at,evidenceRef:ev,briefReference:ref(e.briefReference,"private approved brief reference")};state.intakeStatus="APPROVED_REPORTED";updateTarget();break;
      case "ASSIGN":
        if(intakeRequired&&!state.deliveryTarget)throw Error("Reported payment and approved complete intake required before assignment");
        if(!["PAID_REPORTED","IN_PRODUCTION"].includes(state.status)||!Object.hasOwn(state.assignments,e.deliverable)||state.assignments[e.deliverable].status!=="UNASSIGNED")throw Error("Assignment unavailable");
        state.assignments[e.deliverable]={status:"ASSIGNED",assignee:ref(e.assignee,"assignee")};state.status="IN_PRODUCTION";break;
      case "COMPLETE":
        if(state.status!=="IN_PRODUCTION"||!Object.hasOwn(state.assignments,e.deliverable)||state.assignments[e.deliverable].status!=="ASSIGNED")throw Error("Assignment must precede completion");
        state.assignments[e.deliverable].status="COMPLETE_REPORTED";break;
      case "COST_RECORDED":
        if(!["PAID_REPORTED","IN_PRODUCTION","DELIVERED_REPORTED"].includes(state.status)||!["labor","creative","thirdParty","processor","other"].includes(e.category))throw Error("Invalid cost event");
        state.costs.push({category:e.category,cents:cents(e.amountCents),evidenceRef:ev});state.actualCostCents+=e.amountCents;break;
      case "DELIVERY_RECORDED":
        if(state.status!=="IN_PRODUCTION"||Object.values(state.assignments).some(a=>a.status!=="COMPLETE_REPORTED"))throw Error("All deliverables must be completed first");
        if(intakeRequired&&state.revisionRoundsUsed===0){state.initialDeliveryWithinTarget=Date.parse(e.at)<=Date.parse(state.deliveryTarget.target72hAt);}
        if(current)state.deliveryHistory.push({evidenceRef:ev,at:e.at,revisionRound:state.revisionRoundsUsed});
        state.status="DELIVERED_REPORTED";break;
      case "REVISION_REQUESTED":
        if(!current||state.status!=="DELIVERED_REPORTED"||state.customerApproval!==null||state.revisionRoundsUsed>=1||!Array.isArray(e.deliverables)||e.deliverables.length<1||new Set(e.deliverables).size!==e.deliverables.length||e.deliverables.some(d=>typeof d!=="string"||!Object.hasOwn(state.assignments,d)))throw Error("One included revision requires a delivered current Starter order and valid deliverables");
        state.revisionRoundsUsed++;state.revisionEvidenceRef=ev;
        for(const d of e.deliverables)state.assignments[d]={...state.assignments[d],status:"ASSIGNED"};
        state.status="IN_PRODUCTION";break;
      case "CUSTOMER_APPROVAL_RECORDED":
        if(!current||state.status!=="DELIVERED_REPORTED"||state.customerApproval!==null||e.deliveryEvidenceRef!==state.deliveryHistory.at(-1)?.evidenceRef)throw Error("Approval must reference the latest reported delivery");
        state.customerApproval={evidenceRef:ev,deliveryEvidenceRef:e.deliveryEvidenceRef,at:e.at};break;
      case "COSTS_FINALIZED":
        if(state.status!=="DELIVERED_REPORTED"||e.allCostsRecorded!==true||current&&state.customerApproval===null)throw Error("Delivery, current package customer approval and full cost review required");
        state.status="CLOSED_REPORTED";state.contributionCents=quote.subtotal-state.actualCostCents;break;
      default:throw Error("Unknown event type");
    }
    state.events++;
  }
  return state;
}
function selfTest(){
 const quote={"quoteId":"DEMO","currency":"USD","status":"DRAFT_NOT_SENT","subtotal":14900,"tax":0,"total":14900,"policies":{"termsVersion":"terms-v1","refundVersion":"refund-v1","privacyVersion":"privacy-v1","supportContact":"support-v1"}};
 const seq=[{"type":"ACCEPTANCE_RECORDED","acceptedTotalCents":14900,"id":"demo-0","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-0"},{"type":"PAYMENT_RECORDED","livemode":true,"currency":"USD","amountCents":14900,"providerStatus":"succeeded","id":"demo-1","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-1"},{"type":"ASSIGN","deliverable":"campaign_discovery_brief","assignee":"operator-1","id":"demo-2","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-2"},{"type":"COMPLETE","deliverable":"campaign_discovery_brief","id":"demo-3","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-3"},{"type":"ASSIGN","deliverable":"creator_channel_suitability_plan","assignee":"operator-1","id":"demo-4","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-4"},{"type":"COMPLETE","deliverable":"creator_channel_suitability_plan","id":"demo-5","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-5"},{"type":"ASSIGN","deliverable":"creative_direction_outline","assignee":"operator-1","id":"demo-6","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-6"},{"type":"COMPLETE","deliverable":"creative_direction_outline","id":"demo-7","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-7"},{"type":"ASSIGN","deliverable":"coordination_schedule","assignee":"operator-1","id":"demo-8","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-8"},{"type":"COMPLETE","deliverable":"coordination_schedule","id":"demo-9","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-9"},{"type":"ASSIGN","deliverable":"final_planning_summary","assignee":"operator-1","id":"demo-10","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-10"},{"type":"COMPLETE","deliverable":"final_planning_summary","id":"demo-11","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-11"},{"type":"COST_RECORDED","category":"labor","amountCents":7000,"id":"demo-12","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-12"},{"type":"DELIVERY_RECORDED","id":"demo-13","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-13"},{"type":"COSTS_FINALIZED","allCostsRecorded":true,"id":"demo-14","at":"2026-11-25T00:00:00Z","operator":"fixture","evidenceRef":"fictional-14"}].map(e=>({...e,quoteId:quote.quoteId,...(e.type==="PAYMENT_RECORDED"?{checkoutReference:quote.quoteId,checkoutSessionId:"cs_live_FICTIONAL123",paymentIntentId:"pi_FICTIONAL123"}:{})}));
 for(const policies of [{a:"v1",b:"v1",c:"v1",d:"v1"},{...quote.policies,termsVersion:"   PENDING"},{...quote.policies,refundVersion:true},{...quote.policies,privacyVersion:" "}])assert.throws(()=>replayOrder({...quote,policies},[seq[0]],deliverables));
 for(const change of [{tax:-100,total:14800},{tax:"0",total:"149000"},{quoteId:""},{packageKind:"starter",subtotal:14800,total:14800}])assert.throws(()=>replayOrder({...quote,...change},[],deliverables));
 const s=replayOrder(quote,seq,deliverables);
 assert.equal(s.status,"CLOSED_REPORTED");assert.equal(s.contributionCents,7900);assert.equal(s.revenueRecognized,false);
 for(const events of [[seq[1]],[seq[0],{...seq[1],livemode:false}],[seq[0],{...seq[1],amountCents:14800}],seq.slice(0,3).concat(seq.at(-2)),[seq[0],seq[0]],[{...seq[0],quoteId:"OTHER"}],[seq[0],{...seq[1],checkoutReference:"OTHER"}],[seq[0],{...seq[1],checkoutSessionId:"cs_test_FICTIONAL123"}]])assert.throws(()=>replayOrder(quote,events,deliverables));
 const starter={...quote,packageKind:"starter"};
 const receipt={...seq[1],paymentLinkId:"plink_1UfWXNH6XjUXn6bha65jeI1t",priceId:"price_1UfWONH6XjUXn6bhPYLJNax5",productId:"prod_VguCvW3SA1yQUM"};
 const creative=replayOrder(starter,[seq[0],receipt],deliverables);assert.equal(creative.status,"PAID_REPORTED");assert.equal(creative.paymentReceipt.productId,receipt.productId);assert.ok(Object.hasOwn(creative.assignments,"custom_advertising_artwork"));assert.ok(!Object.hasOwn(creative.assignments,"campaign_discovery_brief"));assert.throws(()=>replayOrder(starter,[seq[0],{...receipt,productId:"wrong"}],deliverables));assert.throws(()=>replayOrder(quote,[seq[0],receipt],deliverables));assert.throws(()=>replayOrder(starter,[seq[0],seq[1]],deliverables));
 const hold={...seq[2],id:"demo-hold",evidenceRef:"fictional-hold",type:"EXCEPTION_RECORDED",reason:"REFUND_REQUEST",caseReference:"fictional-case"};
 const held=replayOrder(quote,[seq[0],seq[1],hold],deliverables);assert.equal(held.status,"EXCEPTION_REVIEW_REQUIRED");assert.equal(held.exception.priorStatus,"PAID_REPORTED");assert.equal(held.exception.refundAuthorized,false);assert.equal(held.exception.refundExecuted,false);assert.equal(held.contributionCents,null);assert.throws(()=>replayOrder(quote,[seq[0],seq[1],hold,seq[2]],deliverables));assert.throws(()=>replayOrder(quote,[seq[0],{...hold,caseReference:""}],deliverables));assert.throws(()=>replayOrder(quote,[seq[0],{...hold,reason:"REFUND_APPROVED"}],deliverables));
 const closedHold=replayOrder(quote,[...seq,{...hold,reason:"PAYMENT_DISPUTE"}],deliverables);assert.equal(closedHold.exception.priorStatus,"CLOSED_REPORTED");assert.equal(closedHold.contributionCents,null);
 const revisedQuote={...starter,fulfillmentVersion:"starter-2026-11-30",revisions:1};
 const initial=[seq[0],receipt];
 const outputs=Object.keys(replayOrder(revisedQuote,initial,deliverables).assignments);assert.equal(outputs.length,6);
 const event=(type,n,extra={})=>({type,quoteId:quote.quoteId,id:"v2-"+n,evidenceRef:"v2-evidence-"+n,at:"2026-11-25T00:00:00Z",operator:"fixture",...extra});
 const production=outputs.flatMap((d,i)=>[event("ASSIGN",i*2,{deliverable:d,assignee:"operator-1"}),event("COMPLETE",i*2+1,{deliverable:d})]);
 const delivery=event("DELIVERY_RECORDED",12),rev=event("REVISION_REQUESTED",13,{deliverables:[outputs[0]]}),complete=event("COMPLETE",14,{deliverable:outputs[0]}),redelivery=event("DELIVERY_RECORDED",15),approve=event("CUSTOMER_APPROVAL_RECORDED",16,{deliveryEvidenceRef:redelivery.evidenceRef}),finalize=event("COSTS_FINALIZED",17,{allCostsRecorded:true});
 const first=[...initial,...production,delivery];const second=[...first,rev,complete,redelivery];
 assert.equal(replayOrder(revisedQuote,first,deliverables).status,"DELIVERED_REPORTED");
 assert.throws(()=>replayOrder(revisedQuote,[...first,finalize],deliverables));
 assert.throws(()=>replayOrder(revisedQuote,[...second,event("REVISION_REQUESTED",18,{deliverables:[outputs[0]]})],deliverables));
 assert.throws(()=>replayOrder(revisedQuote,[...second,{...approve,deliveryEvidenceRef:delivery.evidenceRef}],deliverables));
 assert.throws(()=>replayOrder(revisedQuote,[...first,{...rev,deliverables:["bogus"]}],deliverables));
 const finished=replayOrder(revisedQuote,[...second,approve,finalize],deliverables);
 assert.equal(finished.status,"CLOSED_REPORTED");assert.equal(finished.revisionRoundsUsed,1);assert.equal(finished.deliveryHistory.length,2);assert.equal(finished.revenueRecognized,false);
 const gated={...revisedQuote,fulfillmentVersion:"starter-2026-12-01"};
 const intake=event("INTAKE_APPROVED",19,{at:"2026-11-25T01:00:00Z",completeBrief:true,usableAssets:true,rightsConfirmed:true,languageConfirmed:true,briefReference:"fictional-brief"});
 assert.throws(()=>replayOrder(gated,[...initial,production[0]],deliverables));
 assert.throws(()=>replayOrder(gated,[...initial,{...intake,rightsConfirmed:false}],deliverables));
 const ready=replayOrder(gated,[...initial,intake],deliverables);
 assert.equal(ready.deliveryTarget.startAt,"2026-11-25T01:00:00Z");assert.equal(ready.deliveryTarget.target48hAt,"2026-11-27T01:00:00Z");assert.equal(ready.deliveryTarget.target72hAt,"2026-11-28T01:00:00Z");
 assert.throws(()=>replayOrder(gated,[...initial,intake,{...intake,id:"another",evidenceRef:"another"}],deliverables));
 const before=replayOrder(gated,[seq[0],{...intake,at:seq[0].at},{...receipt,at:"2026-11-25T02:00:00Z"}],deliverables);assert.equal(before.deliveryTarget.startAt,"2026-11-25T02:00:00Z");
 const work=production.map(e=>({...e,at:"2026-11-25T02:00:00Z"}));
 for(const [at,expected] of [["2026-11-28T01:00:00Z",true],["2026-11-28T01:00:01Z",false]])assert.equal(replayOrder(gated,[...initial,intake,...work,{...delivery,at}],deliverables).initialDeliveryWithinTarget,expected);
 console.log("PASS: fictional lifecycle, contribution, exception holds, exact Starter outputs, one revision, latest delivery approval and versioned intake/deadline gate");
}
async function main(){
 const a=process.argv.slice(2);
 if(a.length===1&&a[0]==="--self-test"){selfTest();return;}
 if(a.length!==3)throw Error("Usage: node scripts/alpha346-order-ledger.mjs QUOTE_INPUT.json EVENTS.json NEW_REPORT.json");
 const quote=estimateQuote(JSON.parse(await readFile(a[0],"utf8")));
 const events=JSON.parse(await readFile(a[1],"utf8"));
 const report=replayOrder(quote,events,deliverables);
 await writeFile(a[2],JSON.stringify(report,null,2)+"\n",{flag:"wx",mode:0o600});
 console.log("Private operator-reported order status exported; no external actions performed.");
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href)main().catch(e=>{console.error(e.message);process.exitCode=1;});
