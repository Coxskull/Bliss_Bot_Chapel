"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const {once} = require("node:events");
const {chromium} = require("playwright");
const {serve, tenant, other} = require("./commercial-dashboard-fixture.cjs");
const out = path.resolve(process.argv[2] || "/tmp/commercial-dashboard-evidence");
const sizes = {desktop: {width: 1440, height: 1000}, mobile: {width: 390, height: 844}};
const results = [];
let browser, server, base;
async function configure(page, lane, state = "AWAITING_ACCEPTANCE", currency = "PHP") {
  await page.goto(base + "/__fixture?" + new URLSearchParams({lane,state,currency}));
}
async function quotes(page, search = "") {
  await page.goto(base + "/advertiser-dashboard.html" + search + "#custom-quotes");
  await page.waitForFunction(() => !document.getElementById("custom-quotes").hidden
    && !document.getElementById("custom-quote-refresh").disabled
    && document.getElementById("custom-quote-status").textContent.trim()
    && !document.getElementById("custom-quote-status").textContent.startsWith("Reading"));
}
const receipt = async () => (await fetch(base+"/__fixture/receipt")).json();
async function run(name, size, fn) {
  const context = await browser.newContext({viewport: sizes[size]});
  const errors = [], external = [];
  await context.route("**/*", route => {
    if (new URL(route.request().url()).origin === base) return route.continue();
    external.push(new URL(route.request().url()).origin); return route.abort();
  });
  const page = await context.newPage();
  await page.clock.setFixedTime(new Date("2026-12-11T08:00:00Z"));
  page.setDefaultTimeout(10000); page.on("pageerror", error => errors.push(error.message));
  try {
    await fn(page);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false, name + " overflow");
    assert.deepEqual(errors, [], name + " uncaught errors");
    await page.screenshot({path: path.join(out, name + "-" + size + ".png"), fullPage: true});
    results.push({name,size,passed:true,uncaughtErrors:errors,blockedExternalOrigins:external});
    console.log("PASS " + name + " " + size);
  } finally {await context.close();}
}
function apiPosts(page) {
  const posts = [];
  page.on("request", request => {
    const pathname = new URL(request.url()).pathname;
    if (request.method() === "POST" && pathname.startsWith("/api/")) posts.push(pathname);
  });
  return posts;
}
async function preview(page, state, expectRefusal = false) {
  await configure(page, "staff", state);
  await page.goto(base + "/commercial-desk.html");
  await page.waitForFunction(() => document.getElementById("desk-workspace").hidden === false
    && !document.getElementById("desk-preview").disabled);
  await page.locator("#desk-quote-id").fill(tenant);
  await page.locator("#desk-commission").fill("2000");
  await page.locator("#desk-tax-jurisdiction").fill("SYNTHETIC");
  await page.locator("#desk-tax-basis").fill("1000");
  await page.locator("#desk-tax-source").fill("SYNTHETIC-LOCAL-TEST");
  await page.locator("#desk-tax-verified").check();
  await page.getByRole("button", {name:"Preview quotation",exact:true}).click();
  await page.waitForFunction(refusal => !document.getElementById("desk-preview").disabled
    && (refusal ? document.getElementById("desk-preview-status").classList.contains("error")
      : document.getElementById("desk-preview-result").children.length > 0), expectRefusal);
}
(async () => {
  fs.mkdirSync(out, {recursive:true});
  server = serve(0); await once(server, "listening");
  base = "http://127.0.0.1:" + server.address().port;
  browser = await chromium.launch({executablePath:process.env.CHROMIUM_PATH || undefined});
  for (const size of Object.keys(sizes)) {
    await run("advertiser-consent-checkout", size, async page => {
      await configure(page,"advertiser"); const before = await receipt(page); await quotes(page);
      const accept = page.getByRole("button",{name:"Accept exact quotation",exact:true});
      assert.equal(await accept.isDisabled(),true);
      assert.ok((await page.locator(".commercial-card").innerText()).includes("1155.00 PHP"));
      assert.equal((await receipt(page)).syntheticWrites,before.syntheticWrites);
      await page.locator(".commercial-consent input").check(); await accept.click();
      await page.getByRole("button",{name:"Get payment instructions",exact:true}).click();
      await page.getByText("Open secure Stripe checkout",{exact:true}).waitFor();
      const link = page.locator(".commercial-checkout-link");
      assert.match(await link.getAttribute("href"), /^https:\/\/checkout\.stripe\.com\/c\/pay\/cs_test_/);
      assert.equal(await link.getAttribute("target"),"_blank");
      assert.equal(new URL(page.url()).origin,base);
      const r = await receipt(page);
      assert.deepEqual(r.checkouts.at(-1),{offerId:"00000000-0000-4000-8000-000000000891"});
      assert.equal(r.provider,"NONE"); assert.equal(r.database,"NONE");
    });
    await run("staff-exact-issuance-reconcile",size,async page => {
      await preview(page,"STAFF_READY");
      await page.locator("#desk-terms-reviewed").check();
      await page.getByRole("button",{name:"Issue reviewed quotation",exact:true}).click();
      await page.getByText("Offer issuance confirmed.",{exact:false}).waitFor();
      await page.getByRole("button",{name:"Reconcile this offer",exact:true}).click();
      await page.getByText("1 server observation(s) recorded.",{exact:false}).waitFor();
      const r = await receipt(page);
      assert.equal(Object.keys(r.issues.at(-1)).sort().join(","),
        "commissionBasisPoints,idempotencyKey,marginBasisPoints,previewSha256,quoteId,taxBasisPoints,taxJurisdiction,taxSourceReference,taxVerified,termsReviewed,validDays");
      assert.equal(r.issues.at(-1).commissionBasisPoints,2000);
      assert.equal(r.issues.at(-1).marginBasisPoints,0);
      assert.deepEqual(r.reconciliations.at(-1),{offerId:"00000000-0000-4000-8000-000000000891"});
      assert.match(await page.locator("#desk-observations").innerText(), /PENDING/);
      assert.equal(await page.evaluate(() => Object.keys(sessionStorage).some(k=>k.startsWith("alpha-staff-issuance:"))),false);
    });
  }
  await run("unknown-acceptance-readback","mobile",async page => {
    await configure(page,"advertiser","ACCEPT_UNKNOWN"); await quotes(page);
    const before = await receipt(page);
    await page.locator(".commercial-consent input").check();
    await page.getByRole("button",{name:"Accept exact quotation",exact:true}).click();
    await page.getByText("Acceptance outcome unknown.",{exact:false}).waitFor();
    assert.equal(await page.evaluate(() => Object.keys(sessionStorage).filter(k=>k.startsWith("alpha-custom-quote-request:")).length),1);
    await page.reload(); await page.getByRole("button",{name:"Get payment instructions",exact:true}).waitFor();
    assert.equal((await receipt(page)).accepts.length,before.accepts.length+1);
    assert.equal(await page.evaluate(() => Object.keys(sessionStorage).filter(k=>k.startsWith("alpha-custom-quote-request:")).length),0);
  });
  for (const size of Object.keys(sizes)) await run("staff-evidence-backed-services", size, async page => {
    await preview(page, "STAFF_READY");
    await page.getByText("Optional evidence-backed production, coordination, media or third-party costs", {exact: true}).click();
    const extras = [{kind: "PRODUCTION", description: "SYNTHETIC approved production", benchmarkObservationId: tenant, quantity: 2}];
    await page.locator("#desk-extra-costs").fill(JSON.stringify(extras));
    assert.equal(await page.locator("#desk-issue").isDisabled(), true);
    await page.getByRole("button", {name: "Preview quotation", exact: true}).click();
    await page.waitForFunction(() => !document.getElementById("desk-terms-reviewed").disabled);
    assert.match(await page.locator("#desk-preview-result").innerText(), /PLACEMENT_AND_SERVICES/);
    assert.match(await page.locator("#desk-preview-result").innerText(), /benchmark:/);
    await page.locator("#desk-terms-reviewed").check(); await page.locator("#desk-issue").click();
    await page.getByText("Offer issuance confirmed.", {exact: false}).waitFor();
    assert.deepEqual((await receipt()).issues.at(-1).extraCosts, extras);
    assert.equal(Object.hasOwn((await receipt()).issues.at(-1).extraCosts[0], "amountMinor"), false);
  });
  for (const size of Object.keys(sizes)) {
    await run("staff-recorded-orders", size, async page => {
      await configure(page, "staff", "STAFF_READY"); await page.goto(base + "/commercial-desk.html");
      const read = page.getByRole("button", {name: "Read staff orders", exact: true});
      await read.waitFor(); await page.waitForFunction(() => !document.getElementById("desk-orders-refresh").disabled);
      const before = await receipt(); await read.click();
      await page.getByText("1 staff order(s) read.", {exact: false}).waitFor();
      assert.match(await page.locator("#desk-orders").innerText(), /PAID_READY_FOR_PRODUCTION/);
      assert.match(await page.locator("#desk-orders").innerText(), /Yes, gate only/);
      assert.equal(await page.getByRole("button", {name: "Select offer for explicit reconciliation", exact: true}).isDisabled(), true);
      assert.equal((await receipt()).syntheticWrites, before.syntheticWrites);
    });
  }
  await run("staff-held-payment-readback", "mobile", async page => {
    await configure(page, "staff", "STAFF_PAYMENT_REVIEW"); await page.goto(base + "/commercial-desk.html");
    await page.waitForFunction(() => !document.getElementById("desk-orders-refresh").disabled);
    const before = await receipt(); await page.locator("#desk-orders-refresh").click();
    await page.getByText("1 staff order(s) read.", {exact: false}).waitFor();
    assert.match(await page.locator("#desk-orders").innerText(), /PAYMENT_REVIEW/);
    await page.getByRole("button", {name: "Select offer for explicit reconciliation", exact: true}).click();
    assert.equal(await page.locator("#desk-offer-id").inputValue(), "00000000-0000-4000-8000-000000000891");
    assert.equal((await receipt()).syntheticWrites, before.syntheticWrites);
    await page.locator("#desk-access-refresh").click();
    await page.waitForFunction(() => !document.getElementById("desk-orders-refresh").disabled);
    assert.equal(await page.locator("#desk-orders .commercial-card").count(), 0);
  });
  for (const state of ["PAYMENT_REVIEW", "PAID_READY"]) await run("customer-readback-" + state, "mobile", async page => {
    await configure(page, "advertiser", state); const before = await receipt(); await quotes(page);
    assert.match(await page.locator(".commercial-card").innerText(), new RegExp(state === "PAID_READY" ? "PAID_READY_FOR_PRODUCTION" : state));
    assert.equal(await page.getByRole("button", {name: "Get payment instructions", exact: true}).isDisabled(), true);
    assert.equal((await receipt()).syntheticWrites, before.syntheticWrites);
  });
  await run("customer-services-exact-terms", "mobile", async page => {
    await configure(page, "advertiser", "CUSTOMER_SERVICES"); const before = await receipt(); await quotes(page);
    assert.match(await page.locator(".commercial-card").innerText(), /Approved placement and evidence-backed services/);
    assert.match(await page.locator(".commercial-card").innerText(), /PRODUCTION: SYNTHETIC approved production service/);
    assert.doesNotMatch(await page.locator(".commercial-card").innerText(), /Margin|benchmark:/);
    assert.equal((await receipt()).syntheticWrites, before.syntheticWrites);
    await page.locator(".commercial-consent input").check();
    await page.getByRole("button", {name: "Accept exact quotation", exact: true}).click();
    await page.getByRole("button", {name: "Get payment instructions", exact: true}).click();
    await page.getByText("Open secure Stripe checkout", {exact: true}).waitFor();
    assert.match(await page.locator(".commercial-card").innerText(), /PRODUCTION: SYNTHETIC approved production service/);
  });
  await run("unknown-checkout-same-attempt","mobile",async page => {
    await configure(page,"advertiser","CHECKOUT_UNKNOWN"); await quotes(page);
    const before = await receipt(page);
    await page.getByRole("button",{name:"Get payment instructions",exact:true}).click();
    await page.getByText("Payment instruction outcome unknown.",{exact:false}).waitFor();
    assert.deepEqual(await page.evaluate(() => Object.entries(sessionStorage).filter(([k])=>k.startsWith("alpha-custom-quote-checkout:"))
      .map(([,v])=>Object.keys(JSON.parse(v)).sort())),[["offerDigest","offerId","termsSha256"]]);
    await page.reload();
    const retry = page.getByRole("button",{name:"Retry payment instruction request",exact:true}); await retry.waitFor();
    assert.equal((await receipt(page)).checkouts.length,before.checkouts.length+1);
    await retry.click(); await page.getByText("Existing checkout reused, attempt 1.",{exact:false}).waitFor();
    const r = await receipt(page);
    assert.deepEqual(r.checkouts.at(-1),r.checkouts.at(-2));
    assert.equal(r.checkouts.length,before.checkouts.length+2);
  });
  for (const [currency,total] of [["JPY","11550 JPY"],["KWD","11.550 KWD"]]) await run("currency-"+currency,"mobile",async page => {
    await configure(page,"advertiser","AWAITING_ACCEPTANCE",currency); await quotes(page);
    assert.equal(await page.locator(".commercial-total").innerText(),total);
  });
  for (const state of ["EXPIRED","SUPERSEDED"]) await run("ineligible-"+state,"mobile",async page => {
    await configure(page,"advertiser",state); await quotes(page);
    assert.equal(await page.locator(".commercial-consent input").isDisabled(),true);
    assert.equal(await page.getByRole("button",{name:"Accept exact quotation",exact:true}).isDisabled(),true);
  });
  for (const state of ["MISSING_TERMS","BAD_DIGEST","DISABLED","UNAVAILABLE"]) await run("closed-"+state,"mobile",async page => {
    await configure(page,"advertiser",state); await quotes(page);
    assert.equal(await page.locator(".commercial-card").count(),0);
    assert.ok(await page.locator("#custom-quote-status").innerText());
  });
  await run("tenant-switch-no-leak","mobile",async page => {
    await configure(page,"advertiser"); await quotes(page); assert.equal(await page.locator(".commercial-card").count(),1);
    await page.evaluate(() => fetch("/__fixture?lane=advertiser-b"));
    await page.getByRole("button",{name:"Refresh account status",exact:true}).click();
    await page.waitForFunction(id=>document.getElementById("business-id").textContent===id,other);
    await page.getByText("You have no customized quotations available.",{exact:false}).waitFor();
    assert.equal(await page.locator(".commercial-card").count(),0);
  });
  for (const lane of ["anonymous","creator"]) await run("unauthorized-"+lane,"mobile",async page => {
    await configure(page,lane); const before = await receipt(page);
    await page.goto(base+"/advertiser-dashboard.html");
    await page.waitForFunction(()=>!document.getElementById("status").textContent.startsWith("Checking"));
    assert.equal(await page.locator("#custom-quotes").isVisible(),false);
    await page.goto(base+"/commercial-desk.html");
    await page.waitForFunction(()=>!document.getElementById("desk-access-status").textContent.startsWith("Checking"));
    assert.equal(await page.locator("#desk-workspace").isVisible(),false);
    assert.equal((await receipt(page)).quotationReads,before.quotationReads);
  });
  await run("return-not-payment-proof","mobile",async page => {
    await configure(page,"advertiser"); const before = await receipt(page);
    await quotes(page,"?custom_quote_checkout=returned&paid=true");
    assert.match(await page.locator("#custom-quote-return-notice").innerText(),/does not confirm payment or cancellation/);
    assert.equal((await receipt(page)).syntheticWrites,before.syntheticWrites);
    await quotes(page,"?custom_quote_checkout=returned&custom_quote_checkout=cancelled");
    assert.equal(await page.locator("#custom-quote-return-notice").isVisible(),false);
  });
  await run("xss-as-text","mobile",async page => {
    await configure(page,"advertiser","XSS"); await quotes(page);
    assert.ok((await page.locator(".commercial-card").innerText()).includes("<img src=x"));
    assert.equal(await page.locator(".commercial-card img").count(),0);
    assert.equal(await page.evaluate(()=>window.fixtureXss===true),false);
  });
  await run("staff-missing-terms-no-issue","mobile",async page => {
    const before = await receipt(page); await preview(page,"STAFF_MISSING_TERMS");
    assert.equal(await page.locator("#desk-issue").isDisabled(),true);
    assert.equal((await receipt(page)).issues.length,before.issues.length);
  });
  await run("staff-unknown-frozen-retry","mobile",async page => {
    await preview(page,"ISSUE_UNKNOWN"); await page.locator("#desk-terms-reviewed").check();
    const before = await receipt(page);
    await page.getByRole("button",{name:"Issue reviewed quotation",exact:true}).click();
    await page.getByText("Issuance is not confirmed.",{exact:false}).waitFor();
    await page.reload(); await page.locator("#desk-recovery").waitFor();
    assert.equal((await receipt(page)).issues.length,before.issues.length+1);
    assert.equal(await page.locator("#desk-quote-id").isDisabled(),true);
    assert.equal(await page.locator("#desk-commission").isDisabled(),true);
    assert.equal(await page.locator("#desk-commission").inputValue(),"2000");
    await page.locator("#desk-retry-confirmed").check();
    await page.getByRole("button",{name:"Retry saved issuance",exact:true}).click();
    await page.getByText("Offer issuance confirmed.",{exact:false}).waitFor();
    const r = await receipt(page); assert.deepEqual(r.issues.at(-1),r.issues.at(-2));
  });
  const productionStages = ["IN_PRODUCTION", "PRODUCTION_ON_HOLD", "DELIVERED", "COMPLETED"];
  for (const size of Object.keys(sizes)) {
    for (const stage of productionStages) {
      await run("staff-readonly-" + stage, size, async page => {
        const posts = apiPosts(page), before = await receipt();
        await configure(page, "staff", "STAFF_" + stage); await page.goto(base + "/commercial-desk.html");
        await page.waitForFunction(() => !document.getElementById("desk-orders-refresh").disabled);
        await page.locator("#desk-orders-refresh").click();
        await page.getByText("1 staff order(s) read.", {exact:false}).waitFor();
        const history = await page.locator("#desk-orders").innerText();
        assert.match(history, new RegExp(stage));
        assert.match(history, /Recorded production history \(read-only\)/);
        assert.match(history, /00000000-0000-4000-8000-000000000892/);
        assert.match(history, /Recorded event: BRIEF_RECORDED/);
        assert.match(history, /Recorded event: IN_PRODUCTION/);
        if (stage === "PRODUCTION_ON_HOLD") assert.match(history, /Recorded event: ON_HOLD/);
        if (["DELIVERED","COMPLETED"].includes(stage)) assert.ok(history.includes("Recorded event: DELIVERED · Artifact SHA-256: " + "d".repeat(64)));
        if (stage === "COMPLETED") assert.match(history, /Recorded event: CUSTOMER_ACCEPTED/);
        assert.equal(await page.getByRole("button", {name:"Select offer for explicit reconciliation", exact:true}).isDisabled(), true);
        await page.locator("#desk-offer-id").fill("00000000-0000-4000-8000-000000000891");
        assert.equal(await page.locator("#desk-reconcile").isDisabled(), true);
        assert.equal(await page.locator("#desk-orders button").count(), 1);
        assert.deepEqual(posts, []);
        assert.equal((await receipt()).syntheticWrites, before.syntheticWrites);
      });
      await run("customer-readonly-" + stage, size, async page => {
        const posts = apiPosts(page), before = await receipt();
        await configure(page, "advertiser", "CUSTOMER_" + stage); await quotes(page);
        const card = page.locator(".commercial-card");
        const contents = await card.innerText();
        assert.match(contents, new RegExp(stage));
        if (stage === "DELIVERED") {
          assert.ok(contents.includes("Delivered artifact SHA-256: " + "d".repeat(64)));
          assert.match(contents, /no delivery acceptance was sent/);
        }
        assert.equal(await page.getByRole("button", {name:"Get payment instructions", exact:true}).isDisabled(), true);
        assert.equal(await page.getByRole("button", {name:"Accept exact quotation", exact:true}).count(), 0);
        assert.equal(await card.locator("button").count(), 1);
        assert.equal(await page.locator(".commercial-checkout-link").isVisible(), false);
        assert.deepEqual(posts, []);
        assert.equal((await receipt()).syntheticWrites, before.syntheticWrites);
      });
    }
    for (const state of ["STAFF_BAD_COMMISSION_SPLIT", "STAFF_WRONG_COMMISSION_RATE", "STAFF_MISSING_COMMISSION_SPLIT"]) {
      await run("refuse-" + state, size, async page => {
        const posts = apiPosts(page), before = await receipt();
        await preview(page, state, true);
        assert.match(await page.locator("#desk-preview-status").innerText(), /commission evidence is incomplete or inconsistent/i);
        assert.equal(await page.locator("#desk-issue").isDisabled(), true);
        assert.equal(await page.locator("#desk-terms-reviewed").isDisabled(), true);
        assert.equal(await page.locator("#desk-preview-result").locator("*").count(), 0);
        const after = await receipt();
        assert.equal(after.previews, before.previews + 1);
        assert.equal(after.issues.length, before.issues.length);
        assert.equal(after.syntheticWrites, before.syntheticWrites);
        assert.deepEqual(posts, ["/api/internal/custom-quote-desk/preview"]);
      });
    }
    await run("commission-edit-invalidates-reviewed-terms", size, async page => {
      const posts = apiPosts(page), before = await receipt();
      await preview(page, "STAFF_READY");
      await page.locator("#desk-terms-reviewed").check();
      assert.equal(await page.locator("#desk-issue").isEnabled(), true);
      await page.locator("#desk-commission").fill("2001");
      assert.equal(await page.locator("#desk-issue").isDisabled(), true);
      assert.equal(await page.locator("#desk-terms-reviewed").isChecked(), false);
      assert.match(await page.locator("#desk-preview-status").innerText(), /Inputs changed/);
      await page.locator("#desk-commission").fill("");
      await page.getByRole("button", {name:"Preview quotation", exact:true}).click();
      assert.equal(await page.locator("#desk-commission").evaluate(el => el.validity.valueMissing), true);
      const after = await receipt();
      assert.equal(after.previews, before.previews + 1);
      assert.equal(after.syntheticWrites, before.syntheticWrites);
      assert.deepEqual(posts, ["/api/internal/custom-quote-desk/preview"]);
    });
  }
  for (const stage of [...productionStages,"PAYMENT_PENDING","PAYMENT_VERIFICATION","PAYMENT_REVIEW","PAID_READY_FOR_PRODUCTION","REVIEW_REQUIRED"]) await run("reject-contradictory-" + stage, "mobile", async page => {
    const posts = apiPosts(page), before = await receipt();
    await configure(page, "advertiser", "CONTRADICTORY_" + stage); await quotes(page);
    assert.equal(await page.locator(".commercial-card").count(), 0);
    assert.match(await page.locator("#custom-quote-status").innerText(), /Unable to verify the quotation response/i);
    assert.deepEqual(posts, []);
    assert.equal((await receipt()).syntheticWrites, before.syntheticWrites);
  });
  for (const state of ["CUSTOMER_BAD_DELIVERY_DIGEST","CUSTOMER_WRONG_DELIVERY_FLAG"]) await run("reject-" + state, "mobile", async page => {
    const posts = apiPosts(page), before = await receipt();
    await configure(page, "advertiser", state); await quotes(page);
    assert.equal(await page.locator(".commercial-card").count(), 0);
    assert.match(await page.locator("#custom-quote-status").innerText(), /Unable to verify the quotation response/i);
    assert.deepEqual(posts, []);
    assert.equal((await receipt()).syntheticWrites, before.syntheticWrites);
  });
  for (const state of ["STAFF_INVALID_PRODUCTION","STAFF_INVALID_RECORD_FLAG","STAFF_REVIEW_WITH_PRODUCTION"])
    await run("production-evidence-" + state, "mobile", async page => {
      const posts = apiPosts(page), before = await receipt();
      await configure(page, "staff", state); await page.goto(base + "/commercial-desk.html");
      await page.waitForFunction(() => !document.getElementById("desk-orders-refresh").disabled);
      await page.locator("#desk-orders-refresh").click();
      if (state === "STAFF_REVIEW_WITH_PRODUCTION") {
        await page.getByText("1 staff order(s) read.", {exact:false}).waitFor();
        const evidence = await page.locator("#desk-orders").innerText();
        assert.match(evidence, /PAYMENT_REVIEW/);
        assert.match(evidence, /Recorded event: DELIVERED/);
        assert.match(evidence, /Production recording capability\s+Unavailable/);
        assert.equal(await page.getByRole("button",{name:"Select offer for explicit reconciliation",exact:true}).isEnabled(),true);
      } else {
        await page.getByText("Staff order evidence is incomplete.", {exact:false}).waitFor();
        assert.equal(await page.locator("#desk-orders .commercial-card").count(),0);
      }
      assert.deepEqual(posts, []);
      assert.equal((await receipt()).syntheticWrites,before.syntheticWrites);
    });
  for (const size of Object.keys(sizes)) await run("creator-floor-gross-up",size,async page=>{
    const posts=apiPosts(page),before=await receipt();
    await preview(page,"STAFF_CREATOR_FLOOR_GROSS_UP");
    const p=await page.locator("#desk-preview-result").innerText();
    assert.match(p,/Sourced cost subtotal\s+1250.00 PHP/);
    assert.match(p,/ALPHA allocation\s+250.00 PHP/);
    assert.match(p,/Creator allocation\s+1000.00 PHP/);
    assert.match(await page.locator("#desk-exact-terms").innerText(),/Total\s+1375.00 PHP/);
    assert.equal(await page.locator("#desk-issue").isDisabled(),true);
    await page.locator("#desk-terms-reviewed").check();
    assert.equal(await page.locator("#desk-issue").isEnabled(),true);
    assert.deepEqual(posts,["/api/internal/custom-quote-desk/preview"]);
    const after=await receipt();
    assert.equal(after.syntheticWrites,before.syntheticWrites);
    assert.equal(after.issues.length,before.issues.length);
  });
  await run("ask-alpha-twelve-stages-local","mobile",async page => {
    await configure(page,"anonymous"); const before = await receipt(page);
    await page.goto(base+"/index.html");
    await page.locator(".ask-alpha-launcher").click();
    await page.locator("#ask-alpha-input").fill("Explain the full commercial journey from discovery to delivery");
    await page.locator("#ask-alpha-send").click();
    await page.waitForFunction(()=>document.getElementById("ask-alpha-thread").textContent.includes("Customer dashboard:")
      && document.getElementById("ask-alpha-thread").textContent.includes("Costing:"));
    assert.match(await page.locator("#ask-alpha-thread").innerText(),/No live quotation, checkout, payment, manufacture or delivery capability is confirmed/);
    assert.equal((await receipt(page)).syntheticWrites,before.syntheticWrites);
  });
  fs.writeFileSync(path.join(out,"report.json"),JSON.stringify({synthetic:true,provider:"NONE",database:"NONE",results,
    receipt:await(await fetch(base+"/__fixture/receipt")).json()},null,2));
  console.log("SYNTHETIC_COMMERCIAL_BROWSER_PASS cases="+results.length);
})().catch(error=>{console.error(error);process.exitCode=1;}).finally(async()=>{
  if(browser) await browser.close();
  if(server) await new Promise(resolve=>server.close(resolve));
});
