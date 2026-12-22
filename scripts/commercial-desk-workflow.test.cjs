"use strict";
const {test} = require("node:test");
const assert = require("node:assert/strict");
const {webcrypto} = require("node:crypto");
const fs = require("node:fs");
const path = require("node:path");
const desk = require("../frontend/public/commercial-desk-model.js");
const compiledTerms = require("./fixtures/commercial-desk-b482-terms.json");
const quoteId = "12345678-1234-1234-1234-123456789abc", key = "abcdefab-1234-1234-1234-abcdefabcdef";
const input = {quoteId, marginBasisPoints: 500, taxJurisdiction: "ES", taxBasisPoints: 2100,
  taxSourceReference: "review:tax-1", taxVerified: true, validDays: 2};
const terms = {schema: "alpha.custom-quote-terms/v1", scope: "SINGLE_PLACEMENT_ONLY", orderReference: "TEST-QUOTE",
  offerVersion: 1, currency: "EUR", servicesMinor: 10500, taxMinor: 2205, totalMinor: 12705,
  taxJurisdiction: "ES", taxBasisPoints: 2100, validDays: 2, agreementOnly: true, paymentInstructionsIncluded: false,
  lines: [{kind: "CREATOR_PLACEMENT", description: "Test placement"}]};
async function preview(change = {}) {
  const termsJson = JSON.stringify(terms);
  return {quoteId, status: "READY", issuable: true, previewSha256: "a".repeat(64), termsJson,
    termsSha256: await desk.sha256(termsJson, webcrypto), informationRequired: [], issuanceBlockers: [],
    offerVersion: 1, currency: "EUR", subtotalMinor: 10000, marginMinor: 500, taxMinor: 2205, totalMinor: 12705, ...change};
}
function storage() {
  const entries = new Map();
  return {getItem: k => entries.get(k) || null, setItem: (k, v) => entries.set(k, v), removeItem: k => entries.delete(k)};
}
function session({adapter = {issue: async () => ({offerId: key})}, store = storage()} = {}) {
  return desk.createIssuanceSession({adapter, storage: store, storageKey: "test-staff", newKey: () => key});
}
const submit = async (s, p = null) => s.submit({input, preview: p || await preview(), reviewed: true, cryptoImpl: webcrypto});
test("valid exact original server terms match their digest and preview", async () => {
  assert.deepEqual(await desk.reviewTerms(await preview(), input, webcrypto), terms);
});
for (const {input: compiledInput, preview: compiledPreview} of compiledTerms.cases) {
  test("compiled backend original bytes verify across JSON transport: " + compiledPreview.scope, async () => {
    const received = JSON.parse(JSON.stringify(compiledPreview));
    assert.equal(await desk.sha256(received.termsJson, webcrypto), received.termsSha256);
    assert.deepEqual(await desk.reviewTerms(received, compiledInput, webcrypto), received.terms);
    assert.match(received.terms.lines[0].description, /café <review> & "terms"/);
    const serializedObject = JSON.stringify(received.terms);
    assert.notEqual(serializedObject, received.termsJson);
    assert.notEqual(await desk.sha256(serializedObject, webcrypto), received.termsSha256);
    await assert.rejects(desk.reviewTerms({...received, termsJson: serializedObject}, compiledInput, webcrypto), /matching terms SHA-256/);
    await assert.rejects(desk.reviewTerms({...received, termsJson: undefined}, compiledInput, webcrypto), /matching terms SHA-256/);
    await assert.rejects(desk.reviewTerms({...received, issuable: false}, compiledInput, webcrypto), /not authorized/);
  });
}
test("extended services bind exact kinds and descriptions with immutable evidence-only issuance input", async () => {
  const extraCosts = [{kind: "PRODUCTION", description: "Approved production", benchmarkObservationId: quoteId, quantity: 2}];
  const termsJson = JSON.stringify({...terms, scope: "PLACEMENT_AND_SERVICES", lines: [...terms.lines, {kind: "PRODUCTION", description: "Approved production"}]});
  const p = await preview({termsJson, termsSha256: await desk.sha256(termsJson, webcrypto)});
  const bodyInput = {...input, extraCosts};
  await desk.reviewTerms(p, bodyInput, webcrypto);
  await assert.rejects(desk.reviewTerms(p, {...input, extraCosts: [{...extraCosts[0], description: "Different"}]}, webcrypto));
  let sent;
  const s = session({adapter: {issue: async b => {sent = b; return {offerId: key};}}});
  await s.submit({input: bodyInput, preview: p, reviewed: true, cryptoImpl: webcrypto});
  extraCosts[0].quantity = 3;
  assert.equal(sent.extraCosts[0].quantity, 2);
  assert.ok(Object.isFrozen(sent.extraCosts) && Object.isFrozen(sent.extraCosts[0]));
  assert.equal(desk.requestProblem(sent), null);
});
test("service references enforce backend kinds, quantities and bounds with no client amount", () => {
  const x = {kind: "PRODUCTION", description: "Approved production", benchmarkObservationId: quoteId, quantity: 1};
  assert.equal(desk.inputProblem({...input, extraCosts: [x]}), null);
  for (const extraCosts of [null, Array(11).fill(x), [{...x, kind: "UNKNOWN"}], [{...x, quantity: 1001}], [{...x, quantity: 0}],
    [{...x, amountMinor: 100}], [{...x, benchmarkObservationId: "bad"}]]) assert.ok(desk.inputProblem({...input, extraCosts}));
});
test("missing original server document, tampered digest and terms fail closed", async () => {
  for (const change of [{termsJson: undefined}, {termsSha256: "b".repeat(64)}, {termsJson: "{}"}])
    await assert.rejects(desk.reviewTerms(await preview(change), input, webcrypto));
});
test("server issuance blockers and nonissuable previews cannot issue", async () => {
  for (const change of [{issuable: false}, {issuanceBlockers: ["DISABLED"]}, {informationRequired: ["EVIDENCE"]}, {status: "INFORMATION_REQUIRED"}])
    await assert.rejects(desk.reviewTerms(await preview(change), input, webcrypto));
});
test("hashed document with inconsistent amounts, scope or input cannot issue", async () => {
  for (const change of [{totalMinor: 12000}, {taxJurisdiction: "PT"}, {validDays: 3}, {scope: "ALL_SERVICES"}, {paymentInstructionsIncluded: true}]) {
    const termsJson = JSON.stringify({...terms, ...change});
    await assert.rejects(desk.reviewTerms(await preview({termsJson, termsSha256: await desk.sha256(termsJson, webcrypto)}), input, webcrypto));
  }
});
test("input validation enforces server bounds and evidence without client financial amounts", () => {
  for (const change of [{quoteId: "bad"}, {marginBasisPoints: 10001}, {taxBasisPoints: -1}, {validDays: 31},
    {taxVerified: false}, {taxSourceReference: "bad\nsource"}, {taxJurisdiction: ""}])
    assert.ok(desk.inputProblem({...input, ...change}));
  assert.equal(desk.inputProblem(input), null);
});
test("recovery key uses the server session email, not display name or CSRF", async () => {
  const s = {authenticationEnabled: true, isAuthenticated: true, roles: ["bliss.operator"], email: "staff@example.test",
    displayName: "Same name", csrfToken: "never-store"};
  const a = await desk.staffStorageKey(s, webcrypto);
  assert.match(a, /^alpha-staff-issuance:v1:[a-f0-9]{64}$/);
  assert.equal(a, await desk.staffStorageKey({...s, csrfToken: "rotated", displayName: "Changed"}, webcrypto));
  assert.notEqual(a, await desk.staffStorageKey({...s, email: "other@example.test"}, webcrypto));
  for (const change of [{email: null}, {roles: ["bliss.operator", "bliss.admin"]}, {advertiserId: quoteId}, {isAuthenticated: false}])
    await assert.rejects(desk.staffStorageKey({...s, ...change}, webcrypto));
});
test("request persisted before dispatch contains only exact request fields and key", async () => {
  const store = storage();
  const s = session({store, adapter: {issue: async body => {
    assert.deepEqual(JSON.parse(store.getItem("test-staff")), body);
    assert.ok(Object.isFrozen(body)); assert.equal(desk.requestProblem(body), null);
    for (const forbidden of ["amountMinor", "currency", "termsJson", "subject", "issuedAt", "csrfToken", "providerUrl"])
      assert.equal(Object.hasOwn(body, forbidden), false);
    return {offerId: key};
  }}});
  await submit(s); assert.equal(s.complete, true); assert.equal(s.pending, false);
  assert.ok(store.getItem("test-staff"));
  s.acknowledgeDisplayed();
  assert.equal(store.getItem("test-staff"), null);
});
test("confirmed response not yet displayed survives pagehide or reload as the same recoverable request", async () => {
  const store = storage(); const s = session({store});
  assert.throws(() => s.acknowledgeDisplayed(), /not confirmed/);
  await submit(s);
  const reloaded = session({store});
  assert.equal(reloaded.pending, true); assert.deepEqual(reloaded.body, s.body);
});
test("unknown issuance retains exact key and request over reload, without automatic sending", async () => {
  const store = storage(); let calls = 0, original;
  const adapter = {issue: async body => { calls++; original = body; throw Error("response lost"); }};
  const s = session({store, adapter});
  await assert.rejects(submit(s), /not confirmed/); assert.equal(s.pending, true);
  const reloaded = session({store, adapter});
  assert.equal(calls, 1); assert.deepEqual(reloaded.body, original);
  await assert.rejects(reloaded.submit({retryConfirmed: false}), /explicit retry/); assert.equal(calls, 1);
  await assert.rejects(reloaded.submit({retryConfirmed: true, input: {...input, quoteId: key}}), /not confirmed/);
  assert.equal(calls, 2); assert.deepEqual(reloaded.body, s.body);
});
test("explicit same-request retry confirms an existing offer with no new key", async () => {
  const store = storage(); let calls = 0;
  const s = session({store, adapter: {issue: async () => { if (++calls === 1) throw Error("lost"); return {offerId: key, replay: true}; }}});
  await assert.rejects(submit(s));
  const saved = s.body; const r = await s.submit({retryConfirmed: true});
  assert.equal(r.replay, true); assert.equal(s.body, saved); assert.equal(s.complete, true);
});
test("overlapping explicit sends cannot dispatch a second issue", async () => {
  let release, calls = 0;
  const s = session({adapter: {issue: () => { calls++; return new Promise(resolve => { release = resolve; }); }}});
  const p = await preview(); const first = submit(s, p);
  while (!s.busy) await new Promise(resolve => setImmediate(resolve));
  await assert.rejects(s.submit({retryConfirmed: true}), /already running/);
  assert.equal(calls, 1); release({offerId: key}); await first;
});
test("concurrent term-verification preflights cannot create duplicate requests", async () => {
  let calls = 0;
  const s = session({adapter: {issue: async () => { calls++; return {offerId: key}; }}});
  const p = await preview(); const r = await Promise.allSettled([submit(s, p), submit(s, p)]);
  assert.equal(calls, 1); assert.equal(r.filter(x => x.status === "fulfilled").length, 1);
});
test("unavailable adapter and denied consent dispatch nothing", async () => {
  await assert.rejects(submit(session({adapter: {}})), /unavailable/);
  let calls = 0; const s = session({adapter: {issue: async () => { calls++; }}});
  await assert.rejects(s.submit({input, preview: await preview(), cryptoImpl: webcrypto}), /confirm/);
  assert.equal(calls, 0); assert.equal(s.pending, false);
});
test("storage failures and corrupted saved requests prevent new issuance", async () => {
  let calls = 0;
  const store = {getItem: () => null, setItem: () => { throw Error("blocked"); }};
  await assert.rejects(submit(session({store, adapter: {issue: async () => { calls++; }}})), /No issuance was sent/);
  assert.equal(calls, 0);
  for (const saved of ["{bad", JSON.stringify({...input, idempotencyKey: key, termsReviewed: true,
    previewSha256: "a".repeat(64), amountMinor: 1})])
    assert.throws(() => session({store: {getItem: () => saved}}), /cannot be verified/);
});
test("definitive refusal retains request rather than rotating or clearing its key", async () => {
  const store = storage(); const s = session({store, adapter: {issue: async () => { const e = Error("gate disabled"); e.status = 409; throw e; }}});
  await assert.rejects(submit(s), /retained/); assert.equal(s.pending, true);
  assert.equal(JSON.parse(store.getItem("test-staff")).idempotencyKey, key);
});
test("confirmed issuance cannot be sent again in the same session", async () => {
  let calls = 0; const s = session({adapter: {issue: async () => { calls++; return {offerId: key}; }}});
  await submit(s); await assert.rejects(s.submit({retryConfirmed: true}), /confirmed/); assert.equal(calls, 1);
});
test("workspace uses shared adapter, explicit actions and real existing fulfillment anchors", () => {
  const publicDir = path.join(__dirname, "../frontend/public");
  const js = fs.readFileSync(path.join(publicDir, "commercial-desk.js"), "utf8");
  const html = fs.readFileSync(path.join(publicDir, "commercial-desk.html"), "utf8");
  assert.match(js, /adapter\.reconcile\(\{offerId: id\}\)/);
  assert.doesNotMatch(js, /setInterval|localStorage|custom-quote-desk\/issue|custom-quote-desk\/reconcile|URLSearchParams/);
  const staff = fs.readFileSync(path.join(publicDir, "staff-creative-preparation.html"), "utf8");
  for (const id of ["campaign-filter", "starter-offer"]) {
    assert.ok(html.includes("/staff-creative-preparation.html#" + id)); assert.ok(staff.includes('id="' + id + '"'));
  }
  for (const id of ["desk-terms-status", "desk-issue-status", "desk-reconcile-status"]) assert.match(html, new RegExp('id="' + id + '"[^>]*role="status"'));
  assert.match(html, /provider return URL never proves payment/);
});

// The existing operator-console CI job runs this file explicitly. Keep the standalone
// commission regression harness in that job without creating a second workflow.
test("commission-aware staff desk and post-fulfillment readback regressions", async () => {
  const run = require("./commercial-commission-fulfillment.test.cjs");
  const commercial = require("../frontend/public/commercial-quotes.js");
  const publicDir = path.join(__dirname, "../frontend/public");
  const source = fs.readFileSync(path.join(publicDir, "commercial-desk.js"), "utf8");
  const passed = await run(commercial, desk, {
    cryptoImpl: webcrypto,
    html: fs.readFileSync(path.join(publicDir, "commercial-desk.html"), "utf8"),
    yieldTick: () => new Promise(resolve => setTimeout(resolve, 5)),
    executeDesk: (window, document, fetch) => new Function("window", "document", "fetch", source)(window, document, fetch)
  });
  assert.equal(passed, 254);
});

test("owner commission policy rejects out-of-band and internally balanced wrong splits", () => {
  const c = require("../frontend/public/commercial-quotes.js");
  const make = (amount, alpha, rate) => ({
    status:"READY", marginMinor:0, subtotalMinor:amount,
    costs:[{kind:"CREATOR_PLACEMENT",amountMinor:amount}],
    commission:{requestedBasisPoints:rate,alphaMinor:alpha,creatorMinor:amount-alpha,
      placements:[{placementMinor:amount,alphaMinor:alpha,creatorMinor:amount-alpha}]}
  });
  for (const rate of [0,1000,1999,2501,10000]) {
    assert.ok(c.commissionInputProblem({commissionBasisPoints:rate,marginBasisPoints:0}), "out of bounds "+rate);
  }
  // Independent integer oracle: enumerate actual feasible allocations, then choose the requested floor
  // or the closest admissible allocation, for every small placement and representative rate.
  let compared=0;
  for (const rate of [2000,2001,2100,2250,2499,2500]) {
    const body={commissionBasisPoints:rate,marginBasisPoints:0};
    assert.equal(c.commissionInputProblem(body),null);
    for (let amount=0;amount<=40;amount++) {
      const allowed=[];
      for(let alpha=0;alpha<=amount;alpha++) if(amount>0 && 10000*alpha>=2000*amount && 10000*alpha<=2500*amount) allowed.push(alpha);
      const expected=allowed.length ? Math.max(allowed[0],Math.min(allowed.at(-1),Math.floor(rate*amount/10000))) : -1;
      for(let alpha=0;alpha<=amount;alpha++) {
        assert.equal(c.commissionPreviewProblem(make(amount,alpha,rate),body)===null,alpha===expected,
          "rate="+rate+" amount="+amount+" alpha="+alpha);
        compared++;
      }
    }
  }
  assert.equal(compared,5166);
  const large=Number.MAX_SAFE_INTEGER;
  const expected=Number((2250n*BigInt(large))/10000n);
  const body={commissionBasisPoints:2250,marginBasisPoints:0};
  assert.equal(c.commissionPreviewProblem(make(large,expected,2250),body),null);
  assert.ok(c.commissionPreviewProblem(make(large,expected+1,2250),body));
  const multi={status:"READY",marginMinor:0,subtotalMinor:21000,
    costs:[{kind:"CREATOR_PLACEMENT",amountMinor:10000},{kind:"CREATOR_PLACEMENT",amountMinor:10000},{kind:"PRODUCTION",amountMinor:1000}],
    commission:{requestedBasisPoints:2250,alphaMinor:4500,creatorMinor:15500,placements:[
      {placementMinor:10000,alphaMinor:2250,creatorMinor:7750},{placementMinor:10000,alphaMinor:2250,creatorMinor:7750}]}};
  assert.equal(c.commissionPreviewProblem(multi,body),null);
  // Offsetting wrong per-placement splits preserve aggregate totals but must still fail.
  multi.commission.placements[0].alphaMinor++; multi.commission.placements[0].creatorMinor--;
  multi.commission.placements[1].alphaMinor--; multi.commission.placements[1].creatorMinor++;
  assert.ok(c.commissionPreviewProblem(multi,body));
});
