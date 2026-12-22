"use strict";
const {test, mock: testMock} = require("node:test");
// The fixtures are fictional and fixed to December 11, 2026; do not make production expiry logic depend on test execution date.
testMock.timers.enable({apis:["Date"],now:new Date("2026-12-11T08:00:00Z")});
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const c = require("../frontend/public/commercial-quotes.js");
const tenant = "00000000-0000-4000-8000-000000000011", other = "00000000-0000-4000-8000-000000000012";
const key = "00000000-0000-4000-8000-000000000001";
function offer(currency = "PHP", state = "AWAITING_ACCEPTANCE") {
  const amountMinor = currency === "PHP" ? 115500 : 11550;
  const taxMinor = currency === "PHP" ? 10500 : 1050;
  return {offerId: "00000000-0000-4000-8000-000000000891", quoteId: tenant, offerDigest: "a".repeat(64), termsSha256: "c".repeat(64),
    offerVersion: 1, currentVersion: 1, currency, amountMinor, amountFormatted: "UNTRUSTED DISPLAY",
    orderReference: "AQ-TEST-V1", issuedAt: "2026-12-11T06:00:00Z", expiresAt: "2026-12-13T06:00:00Z", state,
    acceptedAt: state === "ACCEPTED" ? "2026-12-11T07:00:00Z" : null,
    terms: {schema: "alpha.custom-quote-terms/v1", scope: "SINGLE_PLACEMENT_ONLY", orderReference: "AQ-TEST-V1",
      offerVersion: 1, currency, lines: [{kind: "CREATOR_PLACEMENT", description: "Explicitly synthetic placement, not a service promise."}],
      servicesMinor: amountMinor - taxMinor, taxJurisdiction: "SYNTHETIC", taxBasisPoints: 1000, taxMinor, totalMinor: amountMinor,
      validDays: 2, agreementOnly: true, paymentInstructionsIncluded: false}};
}
function mock(overrides = {}) {
  const calls = [];
  const fetchImpl = async (path, options) => {
    calls.push({path, options});
    const value = Object.hasOwn(overrides, path) ? overrides[path] : ({
      "/api/auth/session": {authenticationEnabled: true, isAuthenticated: true, csrfToken: "synthetic-csrf", roles: [], advertiserId: tenant},
      "/api/advertisers/me": {advertiserId: tenant, authorityStatus: "VERIFIED"},
      "/api/advertisers/my-custom-quotes": {items: [offer()], paymentInitiated: false, paymentInstructions: "NOT_AVAILABLE"},
      "/api/advertisers/my-custom-quotes/accept": {offer: offer("PHP", "ACCEPTED"), replay: false, paymentInitiated: false}
    })[path];
    if (value instanceof Error) throw value;
    const status = typeof value === "number" ? value : 200;
    return {ok: status === 200, status, json: async () => value};
  };
  return {calls, fetchImpl};
}
function storage() {
  const values = new Map();
  return {getItem: k => values.get(k) ?? null, setItem: (k, v) => values.set(k, v), removeItem: k => values.delete(k), values};
}
test("checkout return links are never payment or cancellation authority", () => {
  for (const value of ["returned", "cancelled"]) {
    const notice = c.checkoutReturnNotice("?custom_quote_checkout=" + value + "&paid=true");
    assert.match(notice, /does not confirm payment or cancellation/);
    assert.match(notice, /signed-in service/);
    assert.match(notice, /No checkout request was sent/);
  }
  for (const search of ["", "?paid=true", "?custom_quote_checkout=paid", "?custom_quote_checkout=RETURNED",
    "?custom_quote_checkout=returned&custom_quote_checkout=cancelled", "?custom_quote_checkout=%3Cimg%3E"])
    assert.equal(c.checkoutReturnNotice(search), null);
  const source = fs.readFileSync("frontend/public/advertiser-custom-quotes.js", "utf8");
  assert.match(source, /returnNotice\.textContent = returned/);
  assert.match(source, /returnNotice\.hidden = true/);
  assert.match(source, /commercial\.checkoutReturnNotice\(location\.search\)/);
});
test("reviewed issued terms contract validates actual server fields without fixture flags", () => {
  assert.equal(c.offerProblem(offer()), null);
  for (const patch of [{termsSha256: ""}, {offerDigest: "bad"}, {expiresAt: "bad"}, {amountMinor: 0}, {state: "PAID"}, {offerId: tenant.replaceAll("-", "")}])
    assert.ok(c.offerProblem({...offer(), ...patch}));
  for (const patch of [{scope: "GENERIC"}, {schema: "unknown"}, {lines: []}, {lines: [null]}, {taxMinor: -1}, {currency: "JPY"},
    {orderReference: "other"}, {offerVersion: 2}, {totalMinor: 1}, {servicesMinor: null}, {agreementOnly: false}, {paymentInstructionsIncluded: true}])
    assert.ok(c.offerProblem({...offer(), terms: {...offer().terms, ...patch}}), JSON.stringify(patch));
});
test("currency formatting preserves exact 0/2/3 minor-unit decimals without conversion", () => {
  assert.equal(c.money(115500, "PHP"), "1155.00 PHP");
  assert.equal(c.money(11550, "JPY"), "11550 JPY");
  assert.equal(c.money(11550, "KWD"), "11.550 KWD");
  assert.equal(c.money(1, "KWD"), "0.001 KWD");
  assert.equal(c.money(Number.MAX_SAFE_INTEGER + 1, "PHP"), null);
  assert.equal(c.money(1, "ZZZ"), null);
});
test("current version, state, strict expiry and exact consent govern acceptance", () => {
  assert.equal(c.acceptanceProblem(offer(), Date.parse("2026-12-11T07:00:00Z")), null);
  for (const state of ["SUPERSEDED", "EXPIRED", "ACCEPTED"]) assert.ok(c.acceptanceProblem(offer("PHP", state)));
  assert.ok(c.acceptanceProblem({...offer(), currentVersion: 2}));
  assert.ok(c.acceptanceProblem(offer(), Date.parse(offer().expiresAt)));
  assert.ok(c.acceptanceProblem(offer(), NaN));
});
test("authenticated own-account reads are same-origin, no-store and never redirect credentials", async () => {
  const m = mock(), a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant});
  assert.equal((await a.list()).length, 1);
  assert.deepEqual(m.calls.map(x => x.path), ["/api/auth/session", "/api/advertisers/me", "/api/advertisers/my-custom-quotes"]);
  for (const {options} of m.calls) {
    assert.equal(options.credentials, "same-origin"); assert.equal(options.cache, "no-store");
    assert.equal(options.redirect, "error"); assert.equal(options.method, "GET"); assert.ok(options.signal);
  }
});
test("anonymous, creator and switched-account reads fail before reading quotation contents", async () => {
  for (const overrides of [
    {"/api/auth/session": {authenticationEnabled: true, isAuthenticated: false}},
    {"/api/auth/session": {authenticationEnabled: false, isAuthenticated: true}},
    {"/api/advertisers/me": 403}, {"/api/advertisers/me": {advertiserId: other, authorityStatus: "VERIFIED"}},
    {"/api/advertisers/me": {advertiserId: tenant, authorityStatus: "PENDING"}}
  ]) {
    const m = mock(overrides);
    await assert.rejects(c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant}).list());
    assert.ok(!m.calls.some(x => x.path === "/api/advertisers/my-custom-quotes"));
  }
});
test("disabled writes send no request and create no retry record", async () => {
  const m = mock(), a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant}), s = storage();
  await assert.rejects(a.accept(c.acceptanceBody(offer(), key)), /not enabled/);
  await assert.rejects(c.createAcceptanceSession(offer(), {adapter: a, storage: s, advertiserId: tenant}).submit(true), /not enabled/);
  assert.equal(m.calls.length, 0); assert.equal(s.values.size, 0); assert.equal(c.TRANSACTIONS_ENABLED, false);
});
test("enabled offline adapter sends only reviewed digest body with fresh CSRF", async () => {
  const m = mock(), a = c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant, transactionsEnabled: true});
  const body = c.acceptanceBody(offer(), key);
  await a.accept(body);
  const call = m.calls.at(-1);
  assert.equal(call.path, "/api/advertisers/my-custom-quotes/accept");
  assert.deepEqual(JSON.parse(call.options.body), {offerId: offer().offerId, offerDigest: offer().offerDigest,
    termsSha256: offer().termsSha256, idempotencyKey: key, acceptedExactTerms: true});
  assert.equal(call.options.headers["X-CSRF-TOKEN"], "synthetic-csrf");
  assert.equal(Object.isFrozen(body), true);
  await assert.rejects(a.accept({...body, amountMinor: 1}), /Invalid acceptance/);
});
test("account switch and missing CSRF block POST even with offline write gate enabled", async () => {
  for (const overrides of [{"/api/advertisers/me": {advertiserId: other, authorityStatus: "VERIFIED"}},
    {"/api/auth/session": {authenticationEnabled: true, isAuthenticated: true, roles: [], csrfToken: null}}]) {
    const m = mock(overrides);
    await assert.rejects(c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant, transactionsEnabled: true}).accept(c.acceptanceBody(offer(), key)));
    assert.ok(m.calls.every(x => x.options.method !== "POST"));
  }
});
test("malformed, duplicate and incomplete list envelopes fail closed", async () => {
  for (const value of [{items: [offer()], paymentInitiated: "true"}, {items: [offer(), offer()], paymentInitiated: false},
    {items: [{}], paymentInitiated: false}, {items: null, paymentInitiated: false}]) {
    const m = mock({"/api/advertisers/my-custom-quotes": value});
    await assert.rejects(c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant}).list());
  }
  const m = mock({"/api/advertisers/my-custom-quotes": {items: [], paymentInitiated: false}});
  assert.deepEqual(await c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant}).list(), []);
});
test("lost response persists exact body across reload and replays after expiry without rotating key", async () => {
  const requests = [], saved = storage(); let calls = 0;
  const adapter = {accept: async body => { requests.push(body); if (++calls === 1) throw Error("lost"); return {offer: offer("PHP", "ACCEPTED"), replay: true}; }};
  const first = c.createAcceptanceSession(offer(), {adapter, storage: saved, advertiserId: tenant, newKey: () => key});
  await assert.rejects(first.submit(true), /unknown/);
  assert.equal(first.pending, true); assert.equal(saved.values.size, 1);
  const old = offer(); old.expiresAt = "2026-12-11T06:01:00Z";
  const retry = c.createAcceptanceSession(old, {adapter, storage: saved, advertiserId: tenant, newKey: () => {throw Error("rotated");}});
  assert.equal((await retry.submit(true)).replay, true);
  assert.deepEqual(requests[0], requests[1]); assert.equal(retry.complete, true); assert.equal(saved.values.size, 0);
  await assert.rejects(retry.submit(true)); assert.equal(requests.length, 2);
});
test("pending terms changes, overlapping submissions and unavailable storage never create a second acceptance", async () => {
  const saved = storage(); let finish, count = 0;
  const adapter = {accept: () => {count++; return new Promise(resolve => {finish = resolve;});}};
  const session = c.createAcceptanceSession(offer(), {adapter, storage: saved, advertiserId: tenant, newKey: () => key});
  const first = session.submit(true);
  await assert.rejects(session.submit(true)); assert.equal(count, 1);
  finish({offer: offer("PHP", "ACCEPTED")}); await first;
  const fail = c.createAcceptanceSession(offer(), {adapter: {accept: async () => {throw Error("lost");}}, storage: saved, advertiserId: tenant, newKey: () => key});
  await assert.rejects(fail.submit(true));
  const changed = c.createAcceptanceSession({...offer(), termsSha256: "b".repeat(64)}, {adapter, storage: saved, advertiserId: tenant});
  await assert.rejects(changed.submit(true), /changed/); assert.equal(count, 1);
  await assert.rejects(c.createAcceptanceSession(offer(), {adapter, advertiserId: other}).submit(true), /storage/);
});
test("unconfirmed response or altered digest never becomes accepted", async () => {
  for (const value of [{offer: {...offer("PHP", "ACCEPTED"), termsSha256: "b".repeat(64)}, replay: true, paymentInitiated: false},
    {offer: offer("PHP", "ACCEPTED"), replay: false, paymentInitiated: true}, {replay: false, paymentInitiated: false}]) {
    const m = mock({"/api/advertisers/my-custom-quotes/accept": value});
    await assert.rejects(c.createAdapter({fetchImpl: m.fetchImpl, advertiserId: tenant, transactionsEnabled: true}).accept(c.acceptanceBody(offer(), key)));
  }
});
test("staff preview requires exact staff lane and CSRF and refuses unexpected effects", async () => {
  const body = {quoteId: tenant, marginBasisPoints: 500, taxBasisPoints: 1000, taxJurisdiction: "SYNTHETIC",
    taxSourceReference: "SYNTHETIC", taxVerified: true, validDays: 2};
  const preview = {quoteId: tenant, previewSha256: "a".repeat(64), status: "READY", offerVersion: 1, currency: "PHP",
    subtotalMinor: 100000, marginMinor: 5000, taxMinor: 10500, totalMinor: 115500, scope: "SINGLE_PLACEMENT_ONLY",
    customerBudget: "NOT_EVALUATED", offered: false, shownToCustomer: false,
    paymentInitiated: false, informationRequired: [], issuanceBlockers: ["CUSTOM_QUOTE_ISSUANCE_DISABLED"]};
  for (const roles of [[], ["bliss.creator"], ["bliss.reviewer"], ["bliss.operator", "bliss.admin"]]) {
    const m = mock({"/api/auth/session": {authenticationEnabled: true, isAuthenticated: true, csrfToken: "test", roles}});
    await assert.rejects(c.createAdapter({fetchImpl: m.fetchImpl}).preview(body));
    assert.ok(!m.calls.some(x => x.path.endsWith("/preview")));
  }
  const m = mock({"/api/auth/session": {authenticationEnabled: true, isAuthenticated: true, roles: ["bliss.operator"], csrfToken: "test"},
    "/api/internal/custom-quote-desk/preview": preview});
  assert.deepEqual(await c.createAdapter({fetchImpl: m.fetchImpl}).preview(body), preview);
  assert.equal(m.calls.at(-1).options.headers["X-CSRF-TOKEN"], "test");
  for (const patch of [{totalMinor: 115501}, {totalMinor: null}, {scope: "FULL_PRODUCTION"}, {paymentInitiated: true}]) {
    const altered = mock({"/api/auth/session": {authenticationEnabled: true, isAuthenticated: true, roles: ["bliss.operator"], csrfToken: "test"},
      "/api/internal/custom-quote-desk/preview": {...preview, ...patch}});
    await assert.rejects(c.createAdapter({fetchImpl: altered.fetchImpl}).preview(body));
  }
});
test("production entrypoints have no synthetic fallback, browser activation or unsafe rendering", () => {
  const js = fs.readFileSync("frontend/public/commercial-quotes.js", "utf8");
  for (const file of ["commercial-quotes.js", "advertiser-custom-quotes.js", "commercial-desk.js"]) {
    const source = fs.readFileSync("frontend/public/" + file, "utf8");
    assert.doesNotMatch(source, /innerHTML|localStorage|syntheticOffer|fixtures\.mjs|\/__fixture|Authorization:/);
    assert.doesNotMatch(source, /transactionsEnabled:\s*true/);
  }
  assert.match(js, /const TRANSACTIONS_ENABLED = false/);
  assert.match(js, /credentials: "same-origin"/); assert.match(js, /redirect: "error"/);
  assert.match(js, /request\("\/api\/advertisers\/my-custom-quotes\/checkout"/);
  assert.match(js, /body: \{offerId: offer\.offerId\}/);
  assert.match(fs.readFileSync("frontend/public/commercial-desk.html", "utf8"), /id="desk-issue" type="button" disabled/);
  const html = fs.readFileSync("frontend/public/advertiser-dashboard.html", "utf8");
  assert.match(html, /id="custom-quotes"[^>]*hidden/); assert.match(html, /\/advertiser-custom-quotes\.js/);
  assert.doesNotMatch(fs.readFileSync("frontend/public/creator-dashboard.html", "utf8"), /advertiser-custom-quotes\.js/);
  assert.doesNotMatch(fs.readFileSync("scripts/build-vercel-portal.mjs", "utf8"), /copyFile\([^;\n]*(?:commercial-desk|commercial-quotes|advertiser-custom-quotes)/);
});
test("Ask Alpha quotation guidance is local, no private lookups or payment claims", () => {
  const source = fs.readFileSync("frontend/public/wedding-planner.js", "utf8");
  const actions = source.slice(source.indexOf("const askAlphaActions ="), source.indexOf("// Starter proposal links"));
  const a = source.indexOf("function isAskAlphaOrderStatusQuestion("), b = source.indexOf("// Creator assistance", a);
  const ctx = vm.createContext({});
  vm.runInContext(actions.replace("const askAlphaActions", "var askAlphaActions") + source.slice(a, b), ctx);
  assert.equal(ctx.isAskAlphaOrderStatusQuestion("Where is my quotation?"), true);
  const r = ctx.askAlphaOrderStatusAnswer("Where is my quotation?");
  assert.ok(r.actions.some(x => x.href === "/advertiser-dashboard.html#custom-quotes"));
  assert.match(r.answer, /cannot read, accept or confirm/); assert.match(r.answer, /separately enabled/);
});
module.exports = {offer, tenant, other};

test("loopback fixture preserves exact creator floor and role-specific readbacks without mutations", async () => {
  const {serve} = require("./commercial-dashboard-fixture.cjs");
  const desk=require("../frontend/public/commercial-desk-model.js"), {webcrypto}=require("node:crypto");
  const server=serve(0);
  try {
    if(!server.listening) await require("node:events").once(server,"listening");
    const base="http://127.0.0.1:"+server.address().port;
    const receipt=async()=> (await fetch(base+"/__fixture/receipt")).json();
    const adapter=async(lane,state)=>{
      const configured=await fetch(base+"/__fixture?"+new URLSearchParams({lane,state}));
      const cookie=configured.headers.getSetCookie().map(x=>x.split(";")[0]).join("; ");
      const calls=[];
      const a=c.createAdapter({advertiserId:tenant,fetchImpl:(route,opt)=>{
        calls.push({route,method:opt.method});
        return fetch(base+route,{...opt,headers:{...opt.headers,cookie}});
      }});
      return {a,calls};
    };
    const before=await receipt();
    const {a:staff,calls}=await adapter("staff","STAFF_CREATOR_FLOOR_GROSS_UP");
    const input={quoteId:tenant,marginBasisPoints:0,commissionBasisPoints:2000,taxJurisdiction:"SYNTHETIC",taxBasisPoints:1000,
      taxSourceReference:"SYNTHETIC-LOCAL-TEST",taxVerified:true,validDays:2};
    const preview=await staff.preview(input);
    assert.deepEqual(preview.commission,{requestedBasisPoints:2000,alphaMinor:25000,creatorMinor:100000,
      placements:[{placementMinor:125000,alphaMinor:25000,creatorMinor:100000}]});
    assert.equal(preview.commission.placements[0].placementMinor-1-Math.ceil((125000-1)*2000/10000),99999);
    assert.equal((await desk.reviewTerms(preview,input,webcrypto)).totalMinor,137500);
    assert.deepEqual(calls.filter(x=>x.method==="POST").map(x=>x.route),["/api/internal/custom-quote-desk/preview"]);
    const wrong=await adapter("staff","STAFF_WRONG_COMMISSION_RATE");
    await assert.rejects(wrong.a.preview(input),/commission evidence is incomplete or inconsistent/i);
    assert.deepEqual(wrong.calls.filter(x=>x.method==="POST").map(x=>x.route),["/api/internal/custom-quote-desk/preview"]);
    for(const stage of ["DELIVERED","COMPLETED","IN_PRODUCTION","PRODUCTION_ON_HOLD"]){
      const {a:customer,calls:customerCalls}=await adapter("advertiser","CUSTOMER_"+stage);
      const [o]=await customer.list();
      assert.equal(o.fulfillment.stage,stage);
      assert.equal(o.capabilities.acceptDelivery,stage==="DELIVERED");
      assert.equal(o.fulfillment.deliveredArtifactSha256,stage==="DELIVERED"?"d".repeat(64):null);
      assert.ok(customerCalls.every(x=>x.method!=="POST"));
      const {a:operator,calls:operatorCalls}=await adapter("staff","STAFF_"+stage);
      const [e]=(await operator.orders()).items;
      assert.equal(e.fulfillment.stage,stage);
      assert.equal(e.capabilities.recordProduction,stage!=="COMPLETED");
      assert.ok(e.production.events.length>=2);
      assert.ok(operatorCalls.every(x=>x.method!=="POST"));
    }
    const after=await receipt();
    assert.equal(after.syntheticWrites,before.syntheticWrites);
    assert.equal(after.issues.length,before.issues.length);
    assert.equal(after.previews,before.previews+2);
    assert.equal(after.provider,"NONE");
    assert.equal(after.database,"NONE");
  } finally {server.close();server.closeAllConnections();}
});
