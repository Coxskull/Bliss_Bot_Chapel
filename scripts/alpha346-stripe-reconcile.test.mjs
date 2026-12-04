import test from "node:test";
import assert from "node:assert/strict";
import {reconcile,stripeReader,reverifyPaidStarterArtwork} from "./alpha346-stripe-reconcile.mjs";
const sessionId="cs_live_FICTIONAL123",pi="pi_FICTIONAL123",ch="ch_FICTIONAL123";
const link="plink_1UfWXNH6XjUXn6bha65jeI1t",price="price_1UfWONH6XjUXn6bhPYLJNax5",product="prod_VguCvW3SA1yQUM";
const input={packageKind:"starter",quoteId:"ALPHA-FIXTURE",currency:"USD",customer:"Fictional",acceptedCustomerEmail:"fixture@example.invalid",market:"Fixture",scope:"Artwork and promotional assets",schedule:"Fixture",revisions:1,serviceCents:14900,taxCents:0,costs:{laborCents:0,creativeCents:0,thirdPartyCents:0,processorCents:0,otherCents:0},policies:{termsVersion:"fixture-v1",refundVersion:"fixture-v1",privacyVersion:"fixture-v1",supportContact:"fixture-v1"}};
const events=[{type:"ACCEPTANCE_RECORDED",acceptedTotalCents:14900,id:"accept",quoteId:input.quoteId,at:"2026-11-25T00:00:00Z",operator:"fixture",evidenceRef:"fixture-accept"}];
const account={id:"acct_1UOn7hH6XjUXn6bh",object:"account",country:"US",default_currency:"usd"};
const records={
 ["/v1/checkout/sessions/"+sessionId]:{id:sessionId,object:"checkout.session",livemode:true,payment_link:link,client_reference_id:input.quoteId,mode:"payment",status:"complete",payment_status:"paid",currency:"usd",amount_total:14900,amount_subtotal:14900,payment_intent:pi,customer_details:{email:input.acceptedCustomerEmail}},
 ["/v1/checkout/sessions/"+sessionId+"/line_items?limit=2"]:{has_more:false,data:[{quantity:1,amount_total:14900,currency:"usd",price:{id:price,product,unit_amount:14900}}]},
 ["/v1/payment_intents/"+pi]:{id:pi,livemode:true,status:"succeeded",currency:"usd",amount_received:14900,latest_charge:ch},
 ["/v1/charges/"+ch]:{id:ch,livemode:true,payment_intent:pi,currency:"usd",amount:14900,amount_captured:14900,status:"succeeded",paid:true,captured:true,refunded:false,amount_refunded:0,disputed:false}};
test("accepted order verifies merchant and all four live records without granting fulfillment",async()=>{let reads=0;const result=await reconcile(input,events,sessionId,async p=>{reads++;return p==="/v1/account"?account:records[p]});assert.equal(reads,5);assert.equal(result.merchantMatched,true);assert.equal(result.merchantAccountId,account.id);assert.equal(result.status,"MERCHANT_PAYMENT_VERIFIED_AT_READ_TIME");assert.equal(result.fulfillmentAuthorized,false);assert.equal(result.revenueRecognized,false);assert.doesNotMatch(JSON.stringify(result),/fixture@example/);});
test("refuses missing acceptance, customer mismatch, wrong product, sandbox, refund and dispute",async()=>{await assert.rejects(reconcile(input,[],sessionId,async()=>{throw Error("unexpected read")}));await assert.rejects(reconcile({...input,acceptedCustomerEmail:"other@example.invalid"},events,sessionId,async p=>p==="/v1/account"?account:records[p]));for(const [path,patch] of [[Object.keys(records)[0],{livemode:false}],[Object.keys(records)[1],{data:[{...records[Object.keys(records)[1]].data[0],price:{id:"wrong",product,unit_amount:14900}}]}],[Object.keys(records)[3],{amount_refunded:1}],[Object.keys(records)[3],{disputed:true}]])await assert.rejects(reconcile(input,events,sessionId,async p=>p==="/v1/account"?account:p===path?{...records[p],...patch}:records[p]));});
test("wrong merchant refuses before reading customer or payment records",async()=>{let paths=[];await assert.rejects(reconcile(input,events,sessionId,async p=>{paths.push(p);return {...account,id:"acct_other"};}),/Unexpected Stripe merchant account/);assert.deepEqual(paths,["/v1/account"]);});
test("read client only allows exact GET paths and refuses full or test keys",async()=>{assert.throws(()=>stripeReader("sk_live_fixture123456789"));assert.throws(()=>stripeReader("rk_test_fixture123456789"));let calls=0;const read=stripeReader("rk_live_fixture123456789",async (url,opts)=>{calls++;assert.equal(opts.method,"GET");assert.equal(opts.redirect,"error");assert.ok(["https://api.stripe.com/v1/account","https://api.stripe.com/v1/checkout/sessions/"+sessionId].includes(url));return {ok:true,json:async()=>({})}});await assert.rejects(read("/v1/refunds"));await read("/v1/account");await read("/v1/checkout/sessions/"+sessionId);assert.equal(calls,2);});

test("current paid Starter static artwork rechecks live payment and binds exact approved brief without render permission",async()=>{
 const current={...input,fulfillmentVersion:"starter-2026-12-01"};
 const ev=(type,extra,n)=>({type,quoteId:input.quoteId,id:"art-"+n,evidenceRef:"art-evidence-"+n,operator:"fixture",at:"2026-11-25T00:00:0"+n+"Z",...extra});
 const paid=ev("PAYMENT_RECORDED",{livemode:true,currency:"USD",amountCents:14900,providerStatus:"succeeded",checkoutReference:input.quoteId,checkoutSessionId:sessionId,paymentIntentId:pi,paymentLinkId:link,priceId:price,productId:product},1);
 const intake=ev("INTAKE_APPROVED",{completeBrief:true,usableAssets:true,rightsConfirmed:true,languageConfirmed:true,briefReference:"approved-brief"},2);
 const seq=[events[0],paid,intake],output="static_or_carousel_creative_1";
 let reads=0;const reader=async p=>{reads++;return p==="/v1/account"?account:records[p];};
 const r=await reverifyPaidStarterArtwork(current,seq,output,reader);
 assert.equal(reads,5);assert.equal(r.briefReference,"approved-brief");assert.equal(r.payment.paymentIntentId,pi);assert.equal(r.requestedTier.model,"gpt-image-2.6-sunburst");assert.equal(r.requestedTier.quality,"high");assert.equal(r.renderAuthorized,false);assert.equal(r.payment.fulfillmentAuthorized,false);assert.equal(r.providerCalls,0);assert.equal(r.delivery,"NOT_SENT");
 const none=async()=>{throw Error("unexpected read");};
 for(const [q,e,o,expected] of [
  [input,seq,output,/Complete approved brief, usable assets, rights and language required/],
  [current,seq.slice(0,2),output,/Current paid Starter artwork preparation required/],
  [current,seq,"short_vertical_or_social_video",/Current paid Starter artwork preparation required/],
  [current,[...seq,ev("EXCEPTION_RECORDED",{reason:"REFUND_REQUEST",caseReference:"case-fixture"},3)],output,/Current paid Starter artwork preparation required/],
  [current,[...seq,ev("ASSIGN",{deliverable:output,assignee:"fixture"},3),ev("COMPLETE",{deliverable:output},4)],output,/Current paid Starter artwork preparation required/]
 ])await assert.rejects(reverifyPaidStarterArtwork(q,e,o,none),expected);
 await assert.rejects(reverifyPaidStarterArtwork(current,[events[0],{...paid,paymentIntentId:"pi_DIFFERENT123"},intake],output,reader),/does not match current live payment/);
 for(const patch of [{amount_refunded:1},{disputed:true}])await assert.rejects(reverifyPaidStarterArtwork(current,seq,output,async p=>p==="/v1/account"?account:p==="/v1/charges/"+ch?{...records[p],...patch}:records[p]),/refunded, or disputed/);
});

test("included artwork revision rechecks live payment, binds requested output and uses stable round-specific identity",async()=>{
 const current={...input,fulfillmentVersion:"starter-2026-12-01"};
 const ev=(type,extra,n)=>({type,quoteId:input.quoteId,id:"rev-"+n,evidenceRef:"rev-evidence-"+n,operator:"fixture",at:"2026-11-25T00:00:"+String(n).padStart(2,"0")+"Z",...extra});
 const paid=ev("PAYMENT_RECORDED",{livemode:true,currency:"USD",amountCents:14900,providerStatus:"succeeded",checkoutReference:input.quoteId,checkoutSessionId:sessionId,paymentIntentId:pi,paymentLinkId:link,priceId:price,productId:product},1);
 const intake=ev("INTAKE_APPROVED",{completeBrief:true,usableAssets:true,rightsConfirmed:true,languageConfirmed:true,briefReference:"approved-brief"},2);
 const initial=[events[0],paid,intake];
 const output="static_or_carousel_creative_1",other="static_or_carousel_creative_2";
 const outputs=[output,other,"short_vertical_or_social_video","advertising_copy_set_1","advertising_copy_set_2","advertising_copy_set_3"];
 const work=outputs.flatMap((deliverable,i)=>[ev("ASSIGN",{deliverable,assignee:"fixture"},3+i*2),ev("COMPLETE",{deliverable},4+i*2)]);
 const delivered=ev("DELIVERY_RECORDED",{},15),revision=ev("REVISION_REQUESTED",{deliverables:[output]},16);
 const sequence=[...initial,...work,delivered,revision];
 let reads=0;const read=async p=>{reads++;return p==="/v1/account"?account:records[p];};
 const first=await reverifyPaidStarterArtwork(current,initial,output,read);
 const r=await reverifyPaidStarterArtwork(current,sequence,output,read);
 const again=await reverifyPaidStarterArtwork(current,sequence,output,read);
 assert.equal(reads,15);assert.equal(first.revisionRound,0);assert.equal(r.revisionRound,1);assert.equal(r.revisionEvidenceRef,revision.evidenceRef);assert.equal(r.priorDeliveryEvidenceRef,delivered.evidenceRef);assert.match(r.preparationKey,/^[a-f0-9]{64}$/);assert.notEqual(first.preparationKey,r.preparationKey);assert.equal(r.preparationKey,again.preparationKey);
 assert.equal(r.renderAuthorized,false);assert.equal(r.providerCalls,0);assert.equal(r.delivery,"NOT_SENT");
 const none=async()=>{throw Error("unexpected read");};
 await assert.rejects(reverifyPaidStarterArtwork(current,sequence,other,none),/Current paid Starter artwork preparation required/);
 await assert.rejects(reverifyPaidStarterArtwork(current,[...sequence,ev("COMPLETE",{deliverable:output},17)],output,none),/Current paid Starter artwork preparation required/);
 await assert.rejects(reverifyPaidStarterArtwork(current,[...sequence,ev("COMPLETE",{deliverable:output},17),ev("DELIVERY_RECORDED",{},18),ev("REVISION_REQUESTED",{deliverables:[output]},19)],output,none),/One included revision/);
 await assert.rejects(reverifyPaidStarterArtwork(current,sequence,output,async p=>p==="/v1/account"?account:p==="/v1/charges/"+ch?{...records[p],disputed:true}:records[p]),/refunded, or disputed/);
});
