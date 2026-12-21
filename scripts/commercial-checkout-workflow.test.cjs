"use strict";
const {test, mock: testMock} = require("node:test");
// The fixtures are fictional and fixed to December 11, 2026; do not make production expiry logic depend on test execution date.
testMock.timers.enable({apis:["Date"],now:new Date("2026-12-11T08:00:00Z")});
const assert = require("node:assert/strict");
const c = require("../frontend/public/commercial-quotes.js");
const {offer, tenant, other} = require("./commercial-dashboard-fixture.cjs");
const ready = () => offer("PHP", "ACCEPTED");
const url = "https://checkout.stripe.com/c/pay/cs_test_SYNTHETIC_NEVER_OPEN#provider-fragment";
const staff = {authenticationEnabled: true, isAuthenticated: true, roles: ["bliss.operator"],
  email: "synthetic-staff@example.invalid", csrfToken: "synthetic-csrf"};
function order(change = {}) {
  return {...ready(), advertiserId: tenant, offerState: "ACCEPTED",
    fulfillment: {stage: "PAYMENT_REVIEW", nextStep: "Review payment; do not pay again.", nextActor: "ALPHA", productionAuthorized: false},
    capabilities: {reconcile: true, startProduction: false, resolvePaymentReview: true},
    payment: {available: true, attempts: [{attempt: 1, bound: true, events: ["HELD_FOR_RECONCILIATION"]}], observations: ["MATCHED"]}, ...change};
}
function mock(overrides = {}, item = ready()) {
  const calls = [];
  const defaults = {
    "/api/auth/session": {authenticationEnabled: true, isAuthenticated: true, roles: [], csrfToken: "synthetic-csrf"},
    "/api/advertisers/me": {advertiserId: tenant, authorityStatus: "VERIFIED"},
    "/api/advertisers/my-custom-quotes": {items: [item], paymentInitiated: false},
    "/api/advertisers/my-custom-quotes/checkout": {checkoutUrl: url, attempt: 1, reused: false},
    "/api/advertisers/my-custom-quotes/accept": {offer: ready(), replay: false, paymentInitiated: false}
  };
  return {calls, fetchImpl: async (path, options) => {
    calls.push({path, options});
    let value = Object.hasOwn(overrides, path) ? overrides[path] : defaults[path];
    if (typeof value === "function") value = await value();
    if (value instanceof Error) throw value;
    const status = value?.status || 200, body = value?.body || value;
    return {ok: status === 200, status, json: async () => body};
  }};
}
function storage() {
  const values = new Map();
  return {values, getItem: k => values.get(k) ?? null, setItem: (k,v) => values.set(k,v), removeItem: k => values.delete(k)};
}
test("protected own list authorizes exact acceptance and checkout without a browser enable switch", async () => {
  const m = mock({}, offer()), a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant});
  assert.equal(a.transactionsEnabled, false);
  const items = await a.list();
  assert.equal(a.transactionsEnabled, true);
  assert.equal(m.calls.filter(x => x.options.method === "POST").length, 0);
  const accepted = await a.accept(c.acceptanceBody(items[0], other));
  await a.checkout(accepted.offer);
  const post = m.calls.at(-1);
  assert.equal(post.path, "/api/advertisers/my-custom-quotes/checkout");
  assert.deepEqual(JSON.parse(post.options.body), {offerId: ready().offerId});
  assert.equal(post.options.headers["X-CSRF-TOKEN"], "synthetic-csrf");
  assert.deepEqual(m.calls.slice(-3).map(x => x.path), ["/api/auth/session", "/api/advertisers/me", post.path]);
  assert.equal(post.options.redirect, "error");
  assert.equal(post.options.credentials, "same-origin");
});
test("failed list revokes earlier customer authority and never sends checkout", async () => {
  let reads = 0;
  const m = mock({"/api/advertisers/my-custom-quotes": () => ++reads === 1
    ? {items: [ready()], paymentInitiated: false} : {status: 403, body: {}}});
  const a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant});
  await a.list(); await assert.rejects(a.list()); assert.equal(a.transactionsEnabled, false);
  await assert.rejects(a.checkout(ready())); assert.ok(m.calls.every(x => x.options.method !== "POST"));
});
test("forged accepted state and unlisted offer cannot acquire payment instructions", async () => {
  const m = mock({}, offer()), a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant});
  await a.list();
  await assert.rejects(a.checkout(ready()), /own accepted/);
  await assert.rejects(a.checkout({...ready(), offerId: other}), /own accepted/);
  assert.ok(m.calls.every(x => x.options.method !== "POST"));
});
test("checkout rechecks own business and current CSRF before POST", async () => {
  let checks = 0;
  const m = mock({"/api/advertisers/me": () => ({advertiserId: ++checks === 1 ? tenant : other, authorityStatus: "VERIFIED"})});
  const a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant});
  await a.list(); await assert.rejects(a.checkout(ready()));
  assert.ok(m.calls.every(x => x.options.method !== "POST"));
  let sessions = 0;
  const n = mock({"/api/auth/session": () => ({authenticationEnabled: true, isAuthenticated: true,
    csrfToken: ++sessions === 1 ? "synthetic-csrf" : null})});
  const b = c.createAdapter({fetchImpl: n.fetchImpl, advertiserId: tenant});
  await b.list(); await assert.rejects(b.checkout(ready()));
  assert.ok(n.calls.every(x => x.options.method !== "POST"));
});
test("only secure Stripe checkout URLs are exposed, including legitimate fragments", () => {
  assert.equal(c.checkoutUrl(url), url);
  for (const value of ["http://checkout.stripe.com/c/pay/cs_test_fake", "https://checkout.stripe.com.evil.test/c/pay/a",
    "https://evil.test/c/pay/a", "https://user:password@checkout.stripe.com/c/pay/a",
    "https://checkout.stripe.com/c/pay/", "javascript:alert(1)", "https://checkout.stripe.com:444/c/pay/a"])
    assert.equal(c.checkoutUrl(value), null);
});
test("malformed checkout responses never count as received instructions", async () => {
  for (const body of [{checkoutUrl: "https://evil.test/c/pay/a", attempt: 1, reused: false},
    {checkoutUrl: url, attempt: 0, reused: false}, {checkoutUrl: url, attempt: 6, reused: false},
    {checkoutUrl: url, attempt: 1}, {checkoutUrl: url, attempt: 1, reused: false, paid: true}]) {
    const m = mock({"/api/advertisers/my-custom-quotes/checkout": body});
    const a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant});
    await a.list(); await assert.rejects(a.checkout(ready()), /unverified/);
  }
});
test("unknown checkout persists only original identity and digests, then explicitly reuses after reload", async () => {
  const saved = storage(), requests = []; let calls = 0;
  const adapter = {transactionsEnabled: true, checkout: async o => {
    requests.push(o.offerId); assert.equal(saved.values.size, 1);
    if (++calls === 1) throw Error("lost response"); return {checkoutUrl: url, attempt: 1, reused: true};
  }};
  const s = c.createCheckoutSession(ready(), {adapter, storage: saved, advertiserId: tenant});
  await assert.rejects(s.submit(), /unknown/); assert.equal(s.pending, true);
  assert.deepEqual(Object.keys(JSON.parse([...saved.values.values()][0])).sort(), ["offerDigest","offerId","termsSha256"]);
  const next = c.createCheckoutSession(ready(), {adapter, storage: saved, advertiserId: tenant});
  assert.equal(calls, 1); assert.equal((await next.submit()).reused, true);
  assert.deepEqual(requests, [ready().offerId, ready().offerId]); assert.equal(saved.values.size, 0);
  await assert.rejects(next.submit()); assert.equal(calls, 2);
});
test("checkout overlap, changed terms, expired acceptance and denied storage dispatch nothing extra", async () => {
  const saved = storage(); let finish, calls = 0;
  const adapter = {transactionsEnabled: true, checkout: () => {calls++; return new Promise(resolve => {finish = resolve;});}};
  const s = c.createCheckoutSession(ready(), {adapter, storage: saved, advertiserId: tenant});
  const first = s.submit(); await assert.rejects(s.submit()); assert.equal(calls, 1);
  const changed = c.createCheckoutSession({...ready(), offerDigest: "b".repeat(64)}, {adapter, storage: saved, advertiserId: tenant});
  await assert.rejects(changed.submit(), /changed/); assert.equal(calls, 1);
  finish({checkoutUrl: url, attempt: 1, reused: false}); await first;
  const denied = {getItem: () => null, setItem: () => {throw Error("blocked");}};
  await assert.rejects(c.createCheckoutSession(ready(), {adapter, storage: denied, advertiserId: tenant}).submit(), /No request was sent/);
  await assert.rejects(c.createCheckoutSession({...ready(), expiresAt: "2026-12-11T06:01:00Z"},
    {adapter, storage: saved, advertiserId: tenant}).submit(), /expired/);
  assert.equal(calls, 1);
});
test("authoritative accepted read resolves matching saved acceptance without another POST", async () => {
  const saved = storage(), adapter = {accept: async () => {throw Error("lost");}};
  const first = c.createAcceptanceSession(offer(), {adapter, storage: saved, advertiserId: tenant, newKey: () => other});
  await assert.rejects(first.submit(true)); assert.equal(saved.values.size, 1);
  const resolved = c.createAcceptanceSession(ready(), {adapter, storage: saved, advertiserId: tenant});
  assert.equal(resolved.complete, true); assert.equal(resolved.pending, false); assert.equal(saved.values.size, 0);
  await assert.rejects(resolved.submit(true));
});
test("server hold codes use bounded safe guidance, never arbitrary response text", async () => {
  const m = mock({"/api/advertisers/my-custom-quotes/checkout":
    {status: 409, body: {error: "PAYMENT_LINKED_OR_SETTLED", details: "<img src=x> private text"}}});
  const a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant});
  await a.list();
  await assert.rejects(a.checkout(ready()), e => /do not request another checkout/.test(e.message) && !/private text|<img/.test(e.message));
});
test("staff issuance and reconciliation use exact reviewed bodies and fresh CSRF", async () => {
  const body = {quoteId: tenant, idempotencyKey: other, previewSha256: "b".repeat(64), marginBasisPoints: 500,
    taxBasisPoints: 1000, taxJurisdiction: "SYNTHETIC", taxSourceReference: "x".repeat(200),
    taxVerified: true, termsReviewed: true, validDays: 2};
  const issued = {...offer(), replay: false, scope: "SINGLE_PLACEMENT_ONLY", shownToCustomer: false, paymentInitiated: false};
  const m = mock({"/api/auth/session": staff, "/api/internal/custom-quote-desk/issue": issued,
    "/api/internal/custom-quote-desk/reconcile": {recorded: ["PENDING", "CURRENCY_MISMATCH"]}});
  const a = c.createAdapter({fetchImpl: m.fetchImpl, staffEmail: staff.email});
  await a.issue(body); await a.reconcile({offerId: issued.offerId});
  const posts = m.calls.filter(x => x.options.method === "POST");
  assert.deepEqual(JSON.parse(posts[0].options.body), body);
  assert.deepEqual(JSON.parse(posts[1].options.body), {offerId: issued.offerId});
  assert.ok(posts.every(x => x.options.headers["X-CSRF-TOKEN"] === staff.csrfToken));
  await assert.rejects(a.issue({...body, amountMinor: 1})); await assert.rejects(a.reconcile({offerId: issued.offerId, paid: true}));
  assert.equal(m.calls.filter(x => x.options.method === "POST").length, 2);
});
test("staff session switch, advertiser lane and malformed observations fail closed", async () => {
  const m = mock({"/api/auth/session": {...staff, email: "different@example.invalid"}});
  await assert.rejects(c.createAdapter({fetchImpl: m.fetchImpl, staffEmail: staff.email}).reconcile({offerId: ready().offerId}));
  assert.ok(m.calls.every(x => x.options.method !== "POST"));
  const n = mock({"/api/auth/session": {...staff, advertiserId: tenant}});
  await assert.rejects(c.createAdapter({fetchImpl: n.fetchImpl}).reconcile({offerId: ready().offerId}));
  const malformed = mock({"/api/auth/session": staff, "/api/internal/custom-quote-desk/reconcile": {recorded: [{paid: true}]}});
  await assert.rejects(c.createAdapter({fetchImpl: malformed.fetchImpl}).reconcile({offerId: ready().offerId}), /unverified/);
});
test("payment-initiated own list keeps recorded stages and refuses unauthorized checkout", async () => {
  const item = {...ready(), fulfillment: {stage: "PAYMENT_REVIEW", nextStep: "Do not pay again.", nextActor: "ALPHA"},
    capabilities: {acceptOffer: false, startCheckout: false, resumeCheckout: false}};
  const m = mock({"/api/advertisers/my-custom-quotes": {items: [item], paymentInitiated: true}});
  const a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant});
  assert.deepEqual(await a.list(), [item]);
  await assert.rejects(a.checkout(item), /not authorized checkout/);
  assert.ok(m.calls.every(x => x.options.method !== "POST"));
  assert.ok(c.offerProblem({...item, fulfillment: {stage: "PAID"}}));
});
test("customer service scope accepts only the documented cost kinds and a real placement line", () => {
  const base = ready(), terms = {...base.terms, scope: "PLACEMENT_AND_SERVICES",
    lines: [...base.terms.lines, {kind: "PRODUCTION", description: "Approved production"}]};
  assert.equal(c.offerProblem({...base, terms}), null);
  for (const bad of [{...terms, scope: "SINGLE_PLACEMENT_ONLY"}, {...terms, lines: [{kind: "PRODUCTION", description: "No placement"}]},
    {...terms, lines: [...base.terms.lines, {kind: "UNSUPPORTED", description: "Bad kind"}]}]) assert.ok(c.offerProblem({...base, terms: bad}));
});
test("unpriced extra-cost refusal previews retain server evidence blockers", async () => {
  const body = {quoteId: tenant, extraCosts: [{kind: "PRODUCTION", description: "Production", benchmarkObservationId: other, quantity: 1}]};
  const value = {quoteId: tenant, status: "INFORMATION_REQUIRED", scope: "SINGLE_PLACEMENT_ONLY", customerBudget: "NOT_EVALUATED",
    previewSha256: "a".repeat(64), offerVersion: 1, informationRequired: ["EXTRA_COST_EVIDENCE_REQUIRED:0"], issuanceBlockers: [],
    offered: false, shownToCustomer: false, paymentInitiated: false};
  const m = mock({"/api/auth/session": staff, "/api/internal/custom-quote-desk/preview": {status: 200, body: value}});
  assert.deepEqual(await c.createAdapter({fetchImpl: m.fetchImpl, staffEmail: staff.email}).preview(body), value);
});
test("staff orders recheck identity and read bounded recorded evidence without writes", async () => {
  const m = mock({"/api/auth/session": staff, "/api/internal/custom-quote-desk/orders": {schema: "PRESENT", items: [order()]}});
  const a = c.createAdapter({fetchImpl: m.fetchImpl, staffEmail: staff.email});
  const d = await a.orders(); assert.equal(d.items[0].fulfillment.productionAuthorized, false);
  assert.deepEqual(m.calls.map(x => x.path), ["/api/auth/session", "/api/internal/custom-quote-desk/orders"]);
  assert.ok(m.calls.every(x => x.options.method === "GET" && x.options.cache === "no-store" && x.options.redirect === "error"));
  const switched = mock({"/api/auth/session": {...staff, email: "other@example.invalid"}});
  await assert.rejects(c.createAdapter({fetchImpl: switched.fetchImpl, staffEmail: staff.email}).orders());
  assert.equal(switched.calls.length, 1);
});
test("malformed, duplicate and falsely production-authorized staff orders fail closed", async () => {
  for (const item of [order({fulfillment: {stage: "UNKNOWN"}}), order({capabilities: {reconcile: true, startProduction: true, resolvePaymentReview: true}}),
    order({payment: {available: true, attempts: [{attempt: 6, bound: true, events: []}], observations: []}}),
    order({payment: {available: true, attempts: [], observations: ["<img>"]}}), order({advertiserId: null})]) {
    const m = mock({"/api/auth/session": staff, "/api/internal/custom-quote-desk/orders": {schema: "PRESENT", items: [item]}});
    await assert.rejects(c.createAdapter({fetchImpl: m.fetchImpl}).orders(), /incomplete/);
  }
  const m = mock({"/api/auth/session": staff, "/api/internal/custom-quote-desk/orders": {schema: "PRESENT", items: [order(), order()]}});
  await assert.rejects(c.createAdapter({fetchImpl: m.fetchImpl}).orders(), /incomplete/);
});

test("contradictory checkout flags fail closed for every payment hold or production gate", async () => {
  for (const stage of ["PAYMENT_PENDING","PAYMENT_VERIFICATION","PAYMENT_REVIEW","PAID_READY_FOR_PRODUCTION","REVIEW_REQUIRED"]) {
    for (const flag of ["acceptOffer","startCheckout","resumeCheckout"]) {
      const item = {...ready(), fulfillment:{stage,nextStep:"Read evidence only.",nextActor:"ALPHA"},
        capabilities:{acceptOffer:false,startCheckout:false,resumeCheckout:false,[flag]:true}};
      const m = mock({}, item), a = c.createAdapter({fetchImpl:m.fetchImpl,advertiserId:tenant});
      assert.match(c.offerProblem(item), /Fulfillment evidence/, stage+" "+flag);
      await assert.rejects(a.list());
      assert.equal(a.transactionsEnabled,false);
      assert.ok(m.calls.every(x=>x.options.method!=="POST"));
    }
  }
});
test("valid payment hold stays read-only even on direct acceptance or forged checkout attempts", async () => {
  const item={...ready(),fulfillment:{stage:"PAYMENT_REVIEW",nextStep:"Read evidence only.",nextActor:"ALPHA"},
    capabilities:{acceptOffer:false,startCheckout:false,resumeCheckout:false}};
  const m=mock({},item), a=c.createAdapter({fetchImpl:m.fetchImpl,advertiserId:tenant});
  await a.list();
  await assert.rejects(a.accept(c.acceptanceBody(item,other)), /recorded fulfillment stage/);
  await assert.rejects(a.checkout(ready()), /own accepted quotation/);
  assert.ok(m.calls.every(x=>x.options.method!=="POST"));
});
test("stage 7 delivery evidence requires the exact artifact and stage-specific capability", async () => {
  const item={...ready(),fulfillment:{stage:"DELIVERED",nextStep:"Review delivery.",nextActor:"CUSTOMER",deliveredArtifactSha256:"d".repeat(64)},
    capabilities:{acceptOffer:false,startCheckout:false,resumeCheckout:false,acceptDelivery:true}};
  assert.equal(c.offerProblem(item),null);
  for(const digest of [undefined,null,"d".repeat(63),"D".repeat(64),"g".repeat(64)]) {
    assert.match(c.offerProblem({...item,fulfillment:{...item.fulfillment,deliveredArtifactSha256:digest}}),/Fulfillment evidence/);
  }
  assert.match(c.offerProblem({...item,capabilities:{acceptOffer:false,startCheckout:false,resumeCheckout:false}}),/Fulfillment evidence/);
  assert.match(c.offerProblem({...item,fulfillment:{...item.fulfillment,stage:"IN_PRODUCTION",deliveredArtifactSha256:null}}),/Fulfillment evidence/);
  assert.match(c.offerProblem({...item,fulfillment:{...item.fulfillment,nextActor:"NOBODY"}}),/Fulfillment evidence/);
});
test("staff history respects ordered progression, exact artifact, payment hold and record capability", async () => {
  const digest="d".repeat(64), events=["BRIEF_RECORDED","IN_PRODUCTION","ON_HOLD","RESUMED","QA_PASSED","DELIVERED"]
    .map(event=>({event,artifactSha256:["QA_PASSED","DELIVERED"].includes(event)?digest:null}));
  const item=order({fulfillment:{stage:"DELIVERED",nextStep:"Review delivery.",nextActor:"CUSTOMER",productionAuthorized:false},
    capabilities:{reconcile:false,startProduction:false,resolvePaymentReview:false,recordProduction:true},
    production:{orderId:other,events}});
  const inspect=async value=>{
    const m=mock({"/api/auth/session":staff,"/api/internal/custom-quote-desk/orders":{schema:"PRESENT",items:[value]}});
    const a=c.createAdapter({fetchImpl:m.fetchImpl});
    try{return await a.orders();}finally{assert.ok(m.calls.every(x=>x.options.method!=="POST"));}
  };
  assert.deepEqual((await inspect(item)).items[0].production.events,events);
  const held=order({production:item.production,capabilities:{...order().capabilities,recordProduction:false}});
  assert.deepEqual((await inspect(held)).items[0].production.events,events);
  assert.equal((await inspect(order())).items[0].production,undefined);
  for(const value of [
    {...item,production:null},
    {...item,capabilities:{...item.capabilities,recordProduction:undefined}},
    {...item,capabilities:{...item.capabilities,startProduction:true}},
    {...held,capabilities:{...held.capabilities,recordProduction:true}},
    {...item,production:{...item.production,orderId:"bad"}},
    {...item,production:{...item.production,events:events.slice(1)}},
    {...item,production:{...item.production,events:events.filter(e=>e.event!=="RESUMED")}},
    {...item,production:{...item.production,events:[...events.slice(0,-1),{event:"DELIVERED",artifactSha256:"e".repeat(64)}]}},
    {...item,production:{...item.production,events:[...events,{event:"CUSTOMER_ACCEPTED",artifactSha256:null}]}},
    {...item,production:{...item.production,events:[...events,{event:"ON_HOLD",artifactSha256:null}]}}
  ]) await assert.rejects(inspect(value),/Staff order evidence is incomplete/);
});
