import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// Staff Commercial Desk order ledger view: exact envelope, freshness, live/test/unavailable, unknown never zero.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8"),html=readFileSync("frontend/public/staff-creative-preparation.html","utf8");
for(const id of ["commercial-orders-load","commercial-orders-status","commercial-orders-content"])assert.ok(html.includes('id="'+id+'"'));
const start=js.indexOf("  const ORDER_LEDGER_MAX_AGE_MS="),end=js.indexOf('  const ordersButton=el("commercial-orders-load")',start);
assert.ok(start>=0&&end>start);
const context=vm.createContext({});
vm.runInContext(js.slice(start,end)+";this.view=orderLedgerView;",context);
const now=Date.parse("2026-12-04T23:45:00Z");
const base=()=>({schema:"alpha.bliss-commercial-orders-readback/v1",generated_utc:"2026-12-04T23:41:54Z",environment:"live",ledger_status:"CONNECTED",
  orders:{created:null,accepted:null,paid:0,fulfilled:0,refunded:null},amounts_usd_cents:{contracted:null,paid:0,refunded:null},
  excluded_test_or_fixture_orders:null,authority:{payment:false,outreach:false,fulfillment:false}});
const v=context.view(base(),now);
assert.equal(v.state,"LIVE");
assert.deepEqual(v.rows.find(r=>r[0]==="Offers created")[1],"Unknown");
assert.deepEqual(v.rows.find(r=>r[0]==="Paid orders (historically reconciled)")[1],"0");
assert.match(v.note,/unknown while unpaid offers/);
assert.equal(v.staleAt,Date.parse("2026-12-04T23:46:54Z"));
const bad=(mut,msg)=>{const d=base();mut(d);assert.throws(()=>context.view(d,now),msg);};
bad(d=>{d.environment="staging";},/Unexpected/);
bad(d=>{d.extra=1;},/Unexpected/);
bad(d=>{d.excluded_test_or_fixture_orders=-1;},/Unexpected/);
bad(d=>{d.authority.payment=true;},/Unexpected/);
bad(d=>{d.generated_utc="2026-12-04T23:30:00Z";},/not current/);
bad(d=>{d.generated_utc="2026-12-04T23:50:00Z";},/not current/);
bad(d=>{d.generated_utc="yesterday";},/timestamp/);
bad(d=>{d.ledger_status="UNAVAILABLE";},/Unexpected/);
bad(d=>{d.orders.paid=2;d.orders.accepted=1;d.orders.created=1;d.amounts_usd_cents.paid=29800;d.amounts_usd_cents.contracted=14900;},/inconsistent/);
bad(d=>{d.amounts_usd_cents.paid=100;},/inconsistent/);
const test=base();test.environment="test";assert.equal(context.view(test,now).state,"TEST");assert.match(context.view(test,now).rows[0][1],/not production revenue/);
const gone=base();gone.ledger_status="UNAVAILABLE";gone.orders.paid=null;gone.orders.fulfilled=null;gone.amounts_usd_cents.paid=null;
assert.equal(context.view(gone,now).state,"UNAVAILABLE");assert.match(context.view(gone,now).note,/Nothing is shown as zero/);
assert.ok(js.includes("setTimeout(")&&js.includes("more than five minutes old"));
console.log("COMMERCIAL_ORDER_LEDGER_VIEW_PASS: exact envelope, live/test/unavailable, freshness and stale expiry, unknown never zero");

assert.ok(html.includes('id="commercial-customer-value-load"'));
vm.runInContext("this.customerView=customerValueView;",context);
const customer=()=>({schema:"alpha.bliss-customer-value/v1",generated_utc:"2026-12-04T23:41:54Z",environment:"live",ledger_status:"CONNECTED",
  paying_advertisers:2,repeat_paying_advertisers:1,historical_paid_orders:3,historical_gross_usd_cents:44700,
  mean_historical_gross_per_paying_advertiser_usd_cents:22350,predicted_lifetime_value_usd_cents:null,recurring_revenue_usd_cents:null,net_revenue_usd_cents:null,
  authority:{payment:false,outreach:false,fulfillment:false}});
const cv=context.customerView(customer(),now);
assert.equal(cv.state,"LIVE");assert.equal(cv.rows.find(r=>r[0]==="Historical gross (not net cash)")[1],"USD 447.00");
assert.equal(cv.rows.find(r=>r[0]==="Recurring revenue")[1],"Unknown");
const badCustomer=(mut,msg)=>{const d=customer();mut(d);assert.throws(()=>context.customerView(d,now),msg);};
badCustomer(d=>{d.repeat_paying_advertisers=3;},/inconsistent/);
badCustomer(d=>{d.historical_gross_usd_cents=1;},/inconsistent/);
badCustomer(d=>{d.mean_historical_gross_per_paying_advertiser_usd_cents=1;},/inconsistent/);
badCustomer(d=>{d.recurring_revenue_usd_cents=0;},/Unexpected/);
badCustomer(d=>{d.generated_utc="2026-12-04T23:30:00Z";},/not current/);
badCustomer(d=>{d.ledger_status="UNAVAILABLE";},/Unexpected/);
const unknown=customer();unknown.ledger_status="UNAVAILABLE";for(const k of Object.keys(unknown))if(typeof unknown[k]==="number")unknown[k]=null;
assert.equal(context.customerView(unknown,now).state,"UNAVAILABLE");
const empty=customer();empty.paying_advertisers=0;empty.repeat_paying_advertisers=0;empty.historical_paid_orders=0;empty.historical_gross_usd_cents=0;empty.mean_historical_gross_per_paying_advertiser_usd_cents=null;
assert.equal(context.customerView(empty,now).rows.find(r=>r[0]==="Paying advertisers")[1],"0");
const sample=customer();sample.environment="test";assert.equal(context.customerView(sample,now).state,"TEST");
console.log("CUSTOMER_VALUE_VIEW_PASS");

// AGM-019-T11 customer lifecycle view.
assert.ok(html.includes('id="commercial-customer-lifecycle-load"'));
vm.runInContext("this.lifecycleView=customerLifecycleView;",context);
const recurring={recurring_revenue_usd_cents:null,basis:"NO_SUBSCRIPTION_OR_CONTRACT_LEDGER_IN_BLISS",starter_package_billing:"ONE_TIME",
  repeat_purchases_are_recurring_revenue:false,renewal:"NOT_APPLICABLE_ONE_TIME_PACKAGE"};
const costAndProfit={repeat_customer_cost:"NOT_ESTABLISHED",compute_cost_usd_cents:null,processor_fees_usd_cents:null,profit_usd_cents:null,manufacturing_capacity:"NOT_ESTABLISHED"};
const authority={offer:false,message:false,subscription:false,payment:false,outreach:false};
const candidate={type:"HISTORICAL_STARTER_PRICE_REFERENCE",priceCents:14900,currency:"USD",basis:"HISTORICAL_PRICE_REFERENCE_NOT_AN_OFFER",status:"HELD_FOR_HUMAN_REVIEW",
  derivedOnRead:true,durableOffer:false,offerCreated:false,messageSent:false,recurring:false,manufacturingEstablished:false,paymentAuthorized:false};
const row=(id,o)=>({advertiserId:id,paidOrders:1,completedOrders:1,openOrders:0,repeatOrders:0,historicalGrossCents:14900,currentRefundedCents:0,
  realizedNetOfRefundsCents:14900,repeatEligibility:"NOT_ELIGIBLE",reasons:[],heldCandidates:[],validatedClosures:1,currentContributionCents:6200,
  profitability:"POSITIVE_BEFORE_UNMETERED_COMPUTE",nonPositiveCompletedOrders:0,firstPaymentReceiptUtc:"2026-11-01T10:00:00Z",
  lastPaymentReceiptUtc:"2026-11-01T10:00:00Z",lastClosedUtc:"2026-11-08T10:00:00Z",...o});
const retention={basis:"SIGNED_STRIPE_RECEIPT_RECEIVED_TIMES",repeat_purchases_are_renewals:false,repeat_interval_days:{count:1,min:20,median_lower:20,max:20},
  renewal_readiness:"NOT_APPLICABLE_ONE_TIME_PACKAGE"};
const sustain={basis:"CURRENT_STRIPE_REFUNDS_OPERATOR_COSTS_BEFORE_UNMETERED_COMPUTE",net_profit_established:false,unmetered_compute_included:false,
  completed_orders:3,validated_closures:3,closure_review_required:0,non_positive_completed_orders:0,current_contribution_known_orders:3,current_contribution_usd_cents:16000,
  advertisers_positive:2,advertisers_not_positive:0,advertisers_unknown:0};
const referrals={status:"NO_APPROVED_REFERRAL_PROGRAM",eligible_advertisers:null,proposals:[]};
const lifecycle=()=>structuredClone({schema:"alpha.bliss-customer-lifecycle/v2",generated_utc:"2026-12-04T23:41:54Z",environment:"live",ledger_status:"CONNECTED",
  completeness:"COMPLETE",totals:{paying_advertisers:2,repeat_paying_advertisers:1,first_orders:2,repeat_one_time_orders:1,historical_gross_usd_cents:44700,
    repeat_one_time_gross_usd_cents:14900,current_refunded_usd_cents:4900,realized_net_of_refunds_usd_cents:39800,eligible_for_human_review:1,processor_fees_included:false},
  advertisers:[row("11111111-1111-4111-8111-111111111111",{paidOrders:2,completedOrders:2,repeatOrders:1,historicalGrossCents:29800,realizedNetOfRefundsCents:29800,
      repeatEligibility:"ELIGIBLE_FOR_HUMAN_REVIEW",heldCandidates:[candidate],validatedClosures:2,currentContributionCents:12400,lastPaymentReceiptUtc:"2026-11-21T10:00:00Z"}),
    row("22222222-2222-4222-8222-222222222222",{currentRefundedCents:4900,realizedNetOfRefundsCents:10000,reasons:["PAYMENT_REFUNDED"],currentContributionCents:3600})],
  advertisers_truncated:false,recurring,additional_services:{status:"NO_APPROVED_ADDITIONAL_SERVICE_CATALOG",proposals:[]},
  predicted_lifetime_value_usd_cents:null,retention,sustainable_profitability:sustain,referrals,cost_and_profit:costAndProfit,authority});
const lv=context.lifecycleView(lifecycle(),now);
assert.equal(lv.state,"LIVE");
assert.match(lv.rows.find(r=>r[0]==="Recurring revenue")[1],/Unknown — no subscription/);
assert.equal(lv.rows.find(r=>r[0]==="Repeat-customer cost and profit")[1],"Not established");
assert.match(lv.rows.find(r=>r[0].startsWith("Advertiser 1111"))[1],/not an offer, not authorized for manufacturing or payment/);
assert.match(lv.rows.find(r=>r[0].startsWith("Advertiser 2222"))[1],/not eligible: PAYMENT_REFUNDED/);
assert.match(lv.note,/not offers\. No offer, message, subscription, price or payment is created/);
assert.ok(lv.rows.every(r=>!/NaN|undefined/.test(r[1])));
const badLifecycle=(mut,msg)=>{const d=lifecycle();mut(d);assert.throws(()=>context.lifecycleView(d,now),msg);};
// AGM-015 T11: contribution before unmetered compute, measured one-time repeat gaps, renewal and referral status.
assert.equal(lv.rows.find(r=>r[0].startsWith("Current contribution of completed orders"))[1],"USD 160.00");
assert.match(lv.rows.find(r=>r[0].startsWith("Current contribution"))[0],/not net profit/);
assert.equal(lv.rows.find(r=>r[0]==="Completed orders with validated closure")[1],"3 of 3");
assert.equal(lv.rows.find(r=>r[0]==="Days between repeat one-time orders (not renewals)")[1],"min 20, median 20, max 20 (1 gaps)");
assert.match(lv.rows.find(r=>r[0]==="Renewal readiness")[1],/one-time package/);
assert.match(lv.rows.find(r=>r[0]==="Referral eligibility")[1],/no approved referral program/);
assert.match(lv.rows.find(r=>r[0].startsWith("Advertiser 1111"))[1],/every completed order's contribution positive before unmetered compute; last payment receipt 2026-11-21/);
{const u=lifecycle();u.sustainable_profitability.current_contribution_known_orders=2;u.sustainable_profitability.current_contribution_usd_cents=null;
  u.advertisers[1].currentContributionCents=null;u.advertisers[1].profitability="UNKNOWN";u.sustainable_profitability.advertisers_positive=1;
  u.sustainable_profitability.advertisers_unknown=1;
  const uv=context.lifecycleView(u,now);
  assert.equal(uv.rows.find(r=>r[0].startsWith("Current contribution"))[1],"Unknown");
  assert.match(uv.rows.find(r=>r[0].startsWith("Advertiser 2222"))[1],/prior contribution unknown/);}
{const n=lifecycle();n.advertisers[1].currentContributionCents=-1500;n.advertisers[1].profitability="NOT_POSITIVE_BEFORE_UNMETERED_COMPUTE";
  n.advertisers[1].nonPositiveCompletedOrders=1;n.advertisers[1].reasons=["PAYMENT_REFUNDED","CONTRIBUTION_NOT_POSITIVE"];
  n.sustainable_profitability.current_contribution_usd_cents=10900;n.sustainable_profitability.non_positive_completed_orders=1;
  n.sustainable_profitability.advertisers_positive=1;n.sustainable_profitability.advertisers_not_positive=1;
  assert.match(context.lifecycleView(n,now).rows.find(r=>r[0].startsWith("Advertiser 2222"))[1],/1 completed order\(s\) with non-positive contribution.*CONTRIBUTION_NOT_POSITIVE/);
  // A known non-positive order is not hidden by a positive sum, nor by another order's unknown contribution.
  const mixed=structuredClone(n);mixed.advertisers[1].currentContributionCents=900;mixed.sustainable_profitability.current_contribution_usd_cents=13300;
  assert.doesNotThrow(()=>context.lifecycleView(mixed,now));
  const masked=structuredClone(n);masked.advertisers[1].currentContributionCents=null;masked.sustainable_profitability.current_contribution_usd_cents=null;
  masked.sustainable_profitability.current_contribution_known_orders=3;assert.throws(()=>context.lifecycleView(masked,now),/Unexpected/);
  const hidden=structuredClone(n);hidden.advertisers[1].reasons=["PAYMENT_REFUNDED"];assert.throws(()=>context.lifecycleView(hidden,now),/Unexpected/);
  const lied=structuredClone(n);lied.advertisers[1].profitability="POSITIVE_BEFORE_UNMETERED_COMPUTE";assert.throws(()=>context.lifecycleView(lied,now),/Unexpected/);}
badLifecycle(d=>{d.sustainable_profitability.net_profit_established=true;},/Unexpected/);
badLifecycle(d=>{d.sustainable_profitability.unmetered_compute_included=true;},/Unexpected/);
badLifecycle(d=>{d.sustainable_profitability.current_contribution_usd_cents=null;},/Unexpected/);
badLifecycle(d=>{d.sustainable_profitability.current_contribution_known_orders=2;},/Unexpected/);
badLifecycle(d=>{d.retention.repeat_purchases_are_renewals=true;},/Unexpected/);
badLifecycle(d=>{d.retention.renewal_readiness="READY";},/Unexpected/);
badLifecycle(d=>{d.retention.repeat_interval_days.min=30;},/Unexpected/);
badLifecycle(d=>{d.referrals.eligible_advertisers=1;},/Unexpected/);
badLifecycle(d=>{d.referrals.proposals=[{type:"REFERRAL_CREDIT"}];},/Unexpected/);
badLifecycle(d=>{delete d.referrals;},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].profitability="UNKNOWN";},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].currentContributionCents=0;},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].firstPaymentReceiptUtc="2026-12-01T10:00:00Z";},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].validatedClosures=3;},/Unexpected/);                 // closures beyond completed orders
badLifecycle(d=>{d.advertisers[0].nonPositiveCompletedOrders=null;},/Unexpected/);
badLifecycle(d=>{d.sustainable_profitability.validated_closures=4;},/Unexpected/);
badLifecycle(d=>{d.sustainable_profitability.completed_orders=4;d.sustainable_profitability.current_contribution_usd_cents=null;},/inconsistent/);
badLifecycle(d=>{d.sustainable_profitability.advertisers_positive=1;},/inconsistent/);
badLifecycle(d=>{d.retention.repeat_interval_days.count=2;},/Unexpected/);              // gaps must equal repeat one-time orders
badLifecycle(d=>{d.retention.basis="RECORDED_ONE_TIME_ORDER_TIMES";},/Unexpected/);   // offer-created time is not a payment time
badLifecycle(d=>{d.advertisers[0].firstPaidOrderUtc=null;},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].lastClosedUtc="yesterday";},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].netProfitCents=100;},/Unexpected/);
badLifecycle(d=>{d.recurring.recurring_revenue_usd_cents=0;},/Unexpected/);
badLifecycle(d=>{d.recurring.repeat_purchases_are_recurring_revenue=true;},/Unexpected/);
badLifecycle(d=>{d.cost_and_profit.profit_usd_cents=0;},/Unexpected/);
badLifecycle(d=>{d.authority.offer=true;},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].heldCandidates[0].offerCreated=true;},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].heldCandidates[0].durableOffer=true;},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].heldCandidates[0].priceCents=9900;},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].heldCandidates[0].currency="EUR";},/Unexpected/);
badLifecycle(d=>{d.advertisers[0].heldCandidates.push(structuredClone(candidate));},/Unexpected/);
badLifecycle(d=>{d.advertisers[1].heldCandidates=[structuredClone(candidate)];},/Unexpected/);
badLifecycle(d=>{d.advertisers[1].advertiserId=d.advertisers[0].advertiserId;},/Unexpected/);
badLifecycle(d=>{d.advertisers[1].paidOrders="1";},/Unexpected/);
badLifecycle(d=>{delete d.advertisers[1].openOrders;},/Unexpected/);
badLifecycle(d=>{d.additional_services.proposals=[{type:"ADD_ON",priceCents:5000}];},/Unexpected/);
badLifecycle(d=>{d.totals.historical_gross_usd_cents=1;},/inconsistent/);
badLifecycle(d=>{d.totals.first_orders=3;},/inconsistent/);
badLifecycle(d=>{d.totals.current_refunded_usd_cents=-1;},/inconsistent/);
badLifecycle(d=>{d.totals.realized_net_of_refunds_usd_cents=1;},/inconsistent/);
badLifecycle(d=>{d.totals.eligible_for_human_review=2;},/inconsistent/);
badLifecycle(d=>{d.completeness="INCOMPLETE_REVIEW_REQUIRED";},/Unexpected/); // T11 blocks are checked first
badLifecycle(d=>{d.generated_utc="2026-12-04T23:30:00Z";},/not current/);
const incomplete=lifecycle();incomplete.completeness="INCOMPLETE_REVIEW_REQUIRED";
for(const k of Object.keys(incomplete.totals))if(k!=="processor_fees_included")incomplete.totals[k]=null;
for(const a of incomplete.advertisers){a.repeatEligibility="SUPPRESSED_INCOMPLETE_LEDGER";a.heldCandidates=[];}
incomplete.retention.repeat_interval_days=null;
for(const k of Object.keys(incomplete.sustainable_profitability))if(typeof incomplete.sustainable_profitability[k]==="number")incomplete.sustainable_profitability[k]=null;
const iv=context.lifecycleView(incomplete,now);
assert.equal(iv.rows.find(r=>r[0]==="Paying advertisers")[1],"Unknown");
assert.match(iv.rows.find(r=>r[0].startsWith("Advertiser 1111"))[1],/suppressed: ledger incomplete/);
const leaked=structuredClone(incomplete);leaked.advertisers[0].repeatEligibility="ELIGIBLE_FOR_HUMAN_REVIEW";leaked.advertisers[0].heldCandidates=[structuredClone(candidate)];
assert.throws(()=>context.lifecycleView(leaked,now),/Unexpected/);
{const z=structuredClone(incomplete);z.sustainable_profitability.completed_orders=0;assert.throws(()=>context.lifecycleView(z,now),/Unexpected/);}
// Payment review: an ambiguous advertiser row has every v2 figure null.
{const r=structuredClone(incomplete);r.advertisers[1]=Object.assign(r.advertisers[1],{paidOrders:null,completedOrders:null,openOrders:null,repeatOrders:null,
  historicalGrossCents:null,currentRefundedCents:null,realizedNetOfRefundsCents:null,reasons:["PAYMENT_REVIEW_REQUIRED"],validatedClosures:null,
  currentContributionCents:null,profitability:null,nonPositiveCompletedOrders:null,firstPaymentReceiptUtc:null,lastPaymentReceiptUtc:null,lastClosedUtc:null});
  assert.match(context.lifecycleView(r,now).rows.find(r=>r[0].startsWith("Advertiser 2222"))[1],/Paid Unknown.*suppressed: ledger incomplete/);
  r.advertisers[1].validatedClosures=0;assert.throws(()=>context.lifecycleView(r,now),/Unexpected/);}
assert.equal(iv.rows.find(r=>r[0].startsWith("Current contribution"))[1],"Unknown");
const lifecycleGone={schema:"alpha.bliss-customer-lifecycle/v1",generated_utc:"2026-12-04T23:41:54Z",environment:"live",ledger_status:"UNAVAILABLE",
  completeness:"UNAVAILABLE",advertisers:null,totals:null,recurring,cost_and_profit:costAndProfit,authority};
assert.equal(context.lifecycleView(structuredClone(lifecycleGone),now).state,"UNAVAILABLE");
const emptyLifecycle=lifecycle();emptyLifecycle.advertisers=[];Object.assign(emptyLifecycle.totals,{paying_advertisers:0,repeat_paying_advertisers:0,first_orders:0,
  repeat_one_time_orders:0,historical_gross_usd_cents:0,repeat_one_time_gross_usd_cents:0,current_refunded_usd_cents:0,realized_net_of_refunds_usd_cents:0,eligible_for_human_review:0});
emptyLifecycle.retention.repeat_interval_days={count:0,min:null,median_lower:null,max:null};
for(const k of Object.keys(emptyLifecycle.sustainable_profitability))if(typeof emptyLifecycle.sustainable_profitability[k]==="number")emptyLifecycle.sustainable_profitability[k]=0;
assert.equal(context.lifecycleView(emptyLifecycle,now).rows.find(r=>r[0]==="Days between repeat one-time orders (not renewals)")[1],"No repeat orders");
assert.equal(context.lifecycleView(emptyLifecycle,now).rows.find(r=>r[0]==="Paying advertisers")[1],"0");
console.log("CUSTOMER_LIFECYCLE_VIEW_PASS");

// T11 P0: the exact wire produced by the production MVC serializer (asserted by
// Bliss.Tests/Api/CustomerLifecycleWireTests.cs) must be accepted by the renderer unchanged.
const wire=JSON.parse(readFileSync("scripts/fixtures/customer-lifecycle-wire.json","utf8"));
assert.equal(context.lifecycleView(structuredClone(wire.complete),now).state,"LIVE");
const wi=context.lifecycleView(structuredClone(wire.incomplete),now);
assert.equal(wi.rows.find(r=>r[0]==="Paying advertisers")[1],"Unknown");
assert.match(wi.rows.find(r=>r[0].startsWith("Advertiser 2222"))[1],/Paid Unknown, completed Unknown, open Unknown \(profitability unknown\) — suppressed: ledger incomplete/);
assert.match(context.lifecycleView(structuredClone(wire.complete),now).rows.find(r=>r[0].startsWith("Advertiser 1111"))[1],/\(prior contribution unknown\) — historical Starter price reference/);
assert.equal(context.lifecycleView(structuredClone(wire.empty),now).rows.find(r=>r[0]==="Paying advertisers")[1],"0");
assert.equal(context.lifecycleView(structuredClone(wire.unavailable),now).state,"UNAVAILABLE");
// A row whose null keys were dropped (the production defect) is still refused, not silently accepted.
const dropped=structuredClone(wire.incomplete);delete dropped.advertisers[1].paidOrders;
assert.throws(()=>context.lifecycleView(dropped,now),/Unexpected/);
// AGM-015 T11 contract versioning: a cached v1 response (pre-T11 server) still renders exactly as before, with no
// T11 rows; v1 may not carry any v2 field and v2 may not drop one. Validation is not weakened for either version.
const v1=JSON.parse(readFileSync("scripts/fixtures/customer-lifecycle-wire-v1.json","utf8"));
for(const name of ["complete","incomplete","empty","unavailable"])assert.equal(v1[name].schema,"alpha.bliss-customer-lifecycle/v1");
const v1c=context.lifecycleView(structuredClone(v1.complete),now);
assert.equal(v1c.state,"LIVE");assert.ok(!v1c.rows.some(r=>/contribution|Referral|Renewal readiness|repeat one-time orders \(not renewals\)/.test(r[0])));
assert.match(v1c.rows.find(r=>r[0].startsWith("Advertiser 1111"))[1],/^Paid 2, completed 2, open 0 — historical Starter price reference/);
assert.match(context.lifecycleView(structuredClone(v1.incomplete),now).rows.find(r=>r[0].startsWith("Advertiser 2222"))[1],
  /^Paid Unknown, completed Unknown, open Unknown — suppressed: ledger incomplete/);
assert.equal(context.lifecycleView(structuredClone(v1.unavailable),now).state,"UNAVAILABLE");
{const x=structuredClone(v1.complete);x.retention=structuredClone(wire.complete.retention);assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
{const x=structuredClone(v1.complete);x.advertisers[0].profitability="UNKNOWN";assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
{const x=structuredClone(v1.unavailable);x.referrals=structuredClone(wire.complete.referrals);assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
{const x=structuredClone(wire.complete);delete x.sustainable_profitability;assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
{const x=structuredClone(wire.complete);delete x.advertisers[0].nonPositiveCompletedOrders;assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
{const x=structuredClone(wire.complete);x.schema="alpha.bliss-customer-lifecycle/v3";assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
// Pricing closure: a current (v2) server may only label the candidate a historical price reference, never the legacy
// repeat-package offer label; a cached v1 response may not carry the new label. The labels are never mixed.
{const x=structuredClone(wire.complete);const c=x.advertisers.find(a=>a.heldCandidates.length).heldCandidates[0];
  c.type="REPEAT_STARTER_PACKAGE";c.basis="EXISTING_APPROVED_STARTER_PRICE";assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
{const x=structuredClone(wire.complete);x.advertisers.find(a=>a.heldCandidates.length).heldCandidates[0].basis="EXISTING_APPROVED_STARTER_PRICE";
  assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
{const x=structuredClone(v1.complete);const c=x.advertisers.find(a=>a.heldCandidates.length).heldCandidates[0];
  c.type="HISTORICAL_STARTER_PRICE_REFERENCE";c.basis="HISTORICAL_PRICE_REFERENCE_NOT_AN_OFFER";assert.throws(()=>context.lifecycleView(x,now),/Unexpected/);}
console.log("CUSTOMER_LIFECYCLE_WIRE_FIXTURE_PASS");
console.log("CUSTOMER_LIFECYCLE_V1_V2_COMPAT_PASS");
