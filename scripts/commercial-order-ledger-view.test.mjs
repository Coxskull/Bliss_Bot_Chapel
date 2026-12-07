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
const candidate={type:"REPEAT_STARTER_PACKAGE",priceCents:14900,currency:"USD",basis:"EXISTING_APPROVED_STARTER_PRICE",status:"HELD_FOR_HUMAN_REVIEW",
  derivedOnRead:true,durableOffer:false,offerCreated:false,messageSent:false,recurring:false,manufacturingEstablished:false,paymentAuthorized:false};
const row=(id,o)=>({advertiserId:id,paidOrders:1,completedOrders:1,openOrders:0,repeatOrders:0,historicalGrossCents:14900,currentRefundedCents:0,
  realizedNetOfRefundsCents:14900,repeatEligibility:"NOT_ELIGIBLE",reasons:[],heldCandidates:[],...o});
const lifecycle=()=>structuredClone({schema:"alpha.bliss-customer-lifecycle/v1",generated_utc:"2026-12-04T23:41:54Z",environment:"live",ledger_status:"CONNECTED",
  completeness:"COMPLETE",totals:{paying_advertisers:2,repeat_paying_advertisers:1,first_orders:2,repeat_one_time_orders:1,historical_gross_usd_cents:44700,
    repeat_one_time_gross_usd_cents:14900,current_refunded_usd_cents:4900,realized_net_of_refunds_usd_cents:39800,eligible_for_human_review:1,processor_fees_included:false},
  advertisers:[row("11111111-1111-4111-8111-111111111111",{paidOrders:2,completedOrders:2,repeatOrders:1,historicalGrossCents:29800,realizedNetOfRefundsCents:29800,
      repeatEligibility:"ELIGIBLE_FOR_HUMAN_REVIEW",heldCandidates:[candidate]}),
    row("22222222-2222-4222-8222-222222222222",{currentRefundedCents:4900,realizedNetOfRefundsCents:10000,reasons:["PAYMENT_REFUNDED"]})],
  advertisers_truncated:false,recurring,additional_services:{status:"NO_APPROVED_ADDITIONAL_SERVICE_CATALOG",proposals:[]},
  predicted_lifetime_value_usd_cents:null,cost_and_profit:costAndProfit,authority});
const lv=context.lifecycleView(lifecycle(),now);
assert.equal(lv.state,"LIVE");
assert.match(lv.rows.find(r=>r[0]==="Recurring revenue")[1],/Unknown — no subscription/);
assert.equal(lv.rows.find(r=>r[0]==="Repeat-customer cost and profit")[1],"Not established");
assert.match(lv.rows.find(r=>r[0].startsWith("Advertiser 1111"))[1],/not an offer, not authorized for manufacturing or payment/);
assert.match(lv.rows.find(r=>r[0].startsWith("Advertiser 2222"))[1],/not eligible: PAYMENT_REFUNDED/);
assert.match(lv.note,/not offers\. No offer, message, subscription, price or payment is created/);
assert.ok(lv.rows.every(r=>!/NaN|undefined/.test(r[1])));
const badLifecycle=(mut,msg)=>{const d=lifecycle();mut(d);assert.throws(()=>context.lifecycleView(d,now),msg);};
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
badLifecycle(d=>{d.completeness="INCOMPLETE_REVIEW_REQUIRED";},/inconsistent/);
badLifecycle(d=>{d.generated_utc="2026-12-04T23:30:00Z";},/not current/);
const incomplete=lifecycle();incomplete.completeness="INCOMPLETE_REVIEW_REQUIRED";
for(const k of Object.keys(incomplete.totals))if(k!=="processor_fees_included")incomplete.totals[k]=null;
for(const a of incomplete.advertisers){a.repeatEligibility="SUPPRESSED_INCOMPLETE_LEDGER";a.heldCandidates=[];}
const iv=context.lifecycleView(incomplete,now);
assert.equal(iv.rows.find(r=>r[0]==="Paying advertisers")[1],"Unknown");
assert.match(iv.rows.find(r=>r[0].startsWith("Advertiser 1111"))[1],/suppressed: ledger incomplete/);
const leaked=structuredClone(incomplete);leaked.advertisers[0].repeatEligibility="ELIGIBLE_FOR_HUMAN_REVIEW";leaked.advertisers[0].heldCandidates=[structuredClone(candidate)];
assert.throws(()=>context.lifecycleView(leaked,now),/Unexpected/);
const lifecycleGone={schema:"alpha.bliss-customer-lifecycle/v1",generated_utc:"2026-12-04T23:41:54Z",environment:"live",ledger_status:"UNAVAILABLE",
  completeness:"UNAVAILABLE",advertisers:null,totals:null,recurring,cost_and_profit:costAndProfit,authority};
assert.equal(context.lifecycleView(structuredClone(lifecycleGone),now).state,"UNAVAILABLE");
const emptyLifecycle=lifecycle();emptyLifecycle.advertisers=[];Object.assign(emptyLifecycle.totals,{paying_advertisers:0,repeat_paying_advertisers:0,first_orders:0,
  repeat_one_time_orders:0,historical_gross_usd_cents:0,repeat_one_time_gross_usd_cents:0,current_refunded_usd_cents:0,realized_net_of_refunds_usd_cents:0,eligible_for_human_review:0});
assert.equal(context.lifecycleView(emptyLifecycle,now).rows.find(r=>r[0]==="Paying advertisers")[1],"0");
console.log("CUSTOMER_LIFECYCLE_VIEW_PASS");

// T11 P0: the exact wire produced by the production MVC serializer (asserted by
// Bliss.Tests/Api/CustomerLifecycleWireTests.cs) must be accepted by the renderer unchanged.
const wire=JSON.parse(readFileSync("scripts/fixtures/customer-lifecycle-wire.json","utf8"));
assert.equal(context.lifecycleView(structuredClone(wire.complete),now).state,"LIVE");
const wi=context.lifecycleView(structuredClone(wire.incomplete),now);
assert.equal(wi.rows.find(r=>r[0]==="Paying advertisers")[1],"Unknown");
assert.match(wi.rows.find(r=>r[0].startsWith("Advertiser 2222"))[1],/Paid Unknown, completed Unknown, open Unknown — suppressed: ledger incomplete/);
assert.equal(context.lifecycleView(structuredClone(wire.empty),now).rows.find(r=>r[0]==="Paying advertisers")[1],"0");
assert.equal(context.lifecycleView(structuredClone(wire.unavailable),now).state,"UNAVAILABLE");
// A row whose null keys were dropped (the production defect) is still refused, not silently accepted.
const dropped=structuredClone(wire.incomplete);delete dropped.advertisers[1].paidOrders;
assert.throws(()=>context.lifecycleView(dropped,now),/Unexpected/);
console.log("CUSTOMER_LIFECYCLE_WIRE_FIXTURE_PASS");
