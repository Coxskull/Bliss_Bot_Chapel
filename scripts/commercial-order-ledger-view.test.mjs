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
