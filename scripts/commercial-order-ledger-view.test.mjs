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
