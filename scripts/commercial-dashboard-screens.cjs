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
async function preview(page, state) {
  await configure(page, "staff", state);
  await page.goto(base + "/commercial-desk.html");
  await page.waitForFunction(() => document.getElementById("desk-workspace").hidden === false
    && !document.getElementById("desk-preview").disabled);
  await page.locator("#desk-quote-id").fill(tenant);
  await page.locator("#desk-tax-jurisdiction").fill("SYNTHETIC");
  await page.locator("#desk-tax-basis").fill("1000");
  await page.locator("#desk-tax-source").fill("SYNTHETIC-LOCAL-TEST");
  await page.locator("#desk-tax-verified").check();
  await page.getByRole("button", {name:"Preview quotation",exact:true}).click();
  await page.waitForFunction(() => !document.getElementById("desk-preview").disabled
    && document.getElementById("desk-preview-result").children.length > 0);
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
        "idempotencyKey,marginBasisPoints,previewSha256,quoteId,taxBasisPoints,taxJurisdiction,taxSourceReference,taxVerified,termsReviewed,validDays");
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
    await page.locator("#desk-retry-confirmed").check();
    await page.getByRole("button",{name:"Retry saved issuance",exact:true}).click();
    await page.getByText("Offer issuance confirmed.",{exact:false}).waitFor();
    const r = await receipt(page); assert.deepEqual(r.issues.at(-1),r.issues.at(-2));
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
