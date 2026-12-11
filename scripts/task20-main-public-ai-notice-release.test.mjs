import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
const privacy=readFileSync("frontend/public/alpha-privacy.html","utf8");
const home=readFileSync("frontend/public/global-media.html","utf8");
assert.match(privacy,/<h1>Privacy Notice — Public Interest Forms and Optional Ask Alpha AI<\/h1>/);
assert.match(privacy,/id="ask-alpha-ai"/);
assert.match(privacy,/AGM-ASK-ALPHA-AI-2026-11-08/);
assert.match(privacy,/Only after an explicit AI-processing choice/);
assert.match(privacy,/optional AI-processing checkbox is not marketing consent/);
assert.match(privacy,/OpenAI Responses API/);
assert.match(privacy,/UNKNOWN/);
assert.match(privacy,/human-contact page/);
assert.match(privacy,/It may be unavailable while these controls are verified/);
assert.match(home,/href="\/alpha-privacy.html#ask-alpha-ai"/);
assert.match(home,/not a live AI model or human support/);
assert.match(home,/Guided answers stay in this tab; optional AI processing requires the separate consent described above/);
assert.match(home,/Illustration generation is separate/);
assert.match(home,/your message and up to four recent chat turns are sent/);
assert.match(home,/data-ask-alpha-ai="false"/);
assert.match(home,/id="ask-alpha-ai-consent-panel" hidden/);
assert.match(home,/id="ask-alpha-ai-consent" type="checkbox"/);
assert.doesNotMatch(home,/id="ask-alpha-ai-consent" type="checkbox" checked/);
assert.doesNotMatch(home,/ALPHA_ASK_ALPHA_FRONTEND_ENABLED\s*=\s*true/);
console.log("TASK20_MAIN_PUBLIC_AI_NOTICE_DEFAULT_OFF_PASS");

/* Focused parity check: published catalog, exact current backend offer, and guided routing. */
const catalog=readFileSync("frontend/public/services.html","utf8");
const offer=readFileSync("Bliss.Api/Operations/StarterServiceOffer.cs","utf8");
const guide=readFileSync("frontend/public/wedding-planner.js","utf8");
const entry=catalog.match(/id="ask-alpha-starter-catalog" data-package-version="([^"]+)" data-amount-cents="(\d+)" data-currency="([a-z]{3})"/);
assert.ok(entry,"Published catalog metadata missing");
const version=offer.match(/CurrentPackageVersion\s*=\s*"([^"]+)"/)?.[1];
const price=offer.match(/t\.AmountCents\s*==\s*(\d+)\s*&&\s*t\.Currency\s*==\s*"([a-z]{3})"/);
assert.ok(version&&price,"Canonical offer amount/version unavailable");
assert.deepEqual(entry.slice(1),[version,price[1],price[2]]);
assert.match(catalog,/Digital Advertising Starter Package — \$149 USD one-time proposed service price/);
assert.match(catalog,/two static or carousel advertising creatives, one short social advertising video and three advertising copy sets, in one agreed language with one revision/);
assert.match(offer,/two static or carousel advertising images and one short social media or vertical video advertisement/);
assert.match(offer,/three advertising copy sets, one primary language, and one included revision round/);
assert.match(catalog,/48–72 hours after confirmed payment/);
assert.match(offer,/48–72 hours after confirmed payment/);
assert.match(catalog,/id="ask-alpha-planning-catalog"/);
assert.match(catalog,/id="ask-alpha-custom-pricing"/);
assert.match(guide,/fetch\("\/services\.html",\{method:"GET",cache:"no-store",credentials:"omit",redirect:"error"/);
assert.match(guide,/else if \(askAlphaCommercialIntent\(cleaned\) && !askAlphaCanExplainWithAi\(cleaned\)\)/);
assert.match(guide,/Published catalog lookup only\. No AI provider call, inquiry, booking or payment was made/);
assert.match(guide,/I will not guess the current price or availability/);
assert.match(guide,/href:"\/join-advertiser\.html\?service=starter"/);
assert.match(guide,/href:"\/join-advertiser\.html\?service=planning"/);
const intentCode=guide.slice(guide.indexOf("function askAlphaCommercialIntent("),guide.indexOf("async function askAlphaCatalogAnswer("));
const {runInNewContext}=await import("node:vm");
const classify=runInNewContext(intentCode+"\naskAlphaCommercialIntent");
for(const [question,expected] of [
  ["How much does an ad cost?","pricing"],["What is the Starter Package?","starter"],
  ["Campaign planning and coordination","planning"],["Refund my Starter Package",null],
  ["Privacy and Starter Package",null],["What is my payment status?",null]
])assert.equal(classify(question),expected);
console.log("ASK_ALPHA_PUBLISHED_CATALOG_PARITY_PASS");
