import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import vm from "node:vm";

const read = p => readFileSync(new URL("../" + p, import.meta.url), "utf8");
const fixed = /\$\s*149\b|149\s*USD\b|USD\s*149\b|data-amount-cents="14900"/i;

test("all active public pricing copy and SEO request customized proposals", () => {
  for (const name of ["index.html", "global-media.html", "services.html", "join-advertiser.html",
    "advertising-medellin.html", "advertising-bucharest.html", "workspace-access.html", "advertiser-dashboard.html"]) {
    const page = read("frontend/public/" + name);
    assert.doesNotMatch(page, fixed, name);
    assert.doesNotMatch(page, /service=starter|>[^<]*Starter Package[^<]*</i, name);
    if (name !== "join-advertiser.html") assert.match(page, /service=custom/, name);
    assert.doesNotMatch(page, /https:\/\/buy\.stripe\.com/, name);
  }
  const catalog = read("frontend/public/services.html");
  for (const phrase of ["country", "currency", "customer budget", "objectives", "market evidence", "no universal price", "minimum", "conversion"])
    assert.ok(catalog.toLowerCase().includes(phrase), phrase);
});

test("legacy inquiry URLs prefill customized policy without changing consent or budget contracts", () => {
  const source = read("frontend/public/alpha-intake.js");
  assert.match(source, /requestedService === "starter" \|\| requestedService === "custom"/);
  assert.doesNotMatch(source, fixed);
  assert.match(source, /inquiry is free and creates no order or payment obligation/);
  assert.match(source, /draft\.budget_amount = value\("budget_amount"\)/);
  assert.match(source, /draft\.budget_currency = value\("budget_currency"\)/);
  assert.doesNotMatch(read("frontend/public/join-advertiser.html"), /name="(?:contact_consent|marketing_opt_in)"[^>]*\bchecked\b/);
});

test("guided pricing uses the current published policy and rejects stale fixed-price catalogs", async () => {
  const source = read("frontend/public/wedding-planner.js");
  const start = source.indexOf("async function askAlphaCatalogAnswer(");
  const end = source.indexOf("function askAlphaGuideActions(", start);
  const catalog = read("frontend/public/services.html");
  for (const stale of [false, true]) {
    const requests = [];
    const context = vm.createContext({
      askAlphaStarterAction: () => ({ href: "/join-advertiser.html?service=custom" }),
      askAlphaActions: { planning: {}, catalog: {}, advertiser: {} }, AbortController, setTimeout, clearTimeout,
      fetch: async (url, options) => { requests.push({ url, options }); return new Response(catalog, { headers: { "content-type": "text/html" } }); },
      DOMParser: class { parseFromString(html) { return { querySelector(selector) {
        if (selector === "#ask-alpha-starter-catalog") return { dataset: stale ? { amountCents: "14900", currency: "usd" } : { pricingPolicy: "country-native-custom" }, textContent: html.match(/<p id="ask-alpha-starter-catalog"[^>]*>([\s\S]*?)<\/p>/)[1].replace(/<[^>]+>/g, "") };
        if (selector === "#ask-alpha-planning-catalog") return { textContent: "Planning", querySelectorAll: () => [] };
        return { textContent: "No public checkout. Country-specific scope requires market evidence." };
      } }; } }
    });
    vm.runInContext(source.slice(start, end), context);
    const result = await context.askAlphaCatalogAnswer("pricing", "How much does advertising cost?");
    assert.doesNotMatch(result.answer, fixed);
    assert.match(result.answer, stale ? /could not verify/ : /no universal price/);
    assert.equal(requests.length, 1);
    assert.equal(requests[0].url, "/services.html");
    assert.equal(requests[0].options.method, "GET");
    assert.equal(requests[0].options.credentials, "omit");
  }
});

test("new frontend legacy issuance is retired while accepted-order readback remains", () => {
  const staff = read("frontend/public/staff-creative-preparation.js");
  assert.doesNotMatch(staff, /fetch\("\/api\/internal\/creative-preparation\/starter-(?:offer|checkout)"/);
  assert.match(staff, /el\("checkout-issue"\)\.disabled=true/);
  assert.match(staff, /el\("offer-save"\)\.disabled=true/);
  assert.match(read("frontend/public/staff-creative-preparation.html"), /<fieldset disabled hidden>/);
  const customer = read("frontend/public/advertiser-campaign-drafts.js");
  assert.doesNotMatch(customer, /serviceOffer\("ACCEPT"|acceptedExactTerms/);
  assert.match(customer, /Review existing accepted order/);
  assert.match(customer, /result\.status==="OFFERED".*New legacy fixed-price offers are retired/);
  assert.match(customer, /result\.amountCents!==14900/);
  assert.match(customer, /Historically accepted service price/);
  assert.match(customer, /Save order acceptance record/);
});

test("public AI facts contain no fixed amount and keep historical contracts distinct", () => {
  const source = read("supabase/functions/alpha-public-intake/ask-alpha.mjs");
  assert.doesNotMatch(source, fixed);
  assert.match(source, /There is no universal price, minimum, fixed tier or automatic currency conversion/);
  assert.match(source, /Missing evidence requires more information, not an invented price/);
  assert.match(source, /historical accepted contracts and receipts remain valid/i);
  assert.match(source, /PROVIDER_PRICE_UNVERIFIED/);
});
