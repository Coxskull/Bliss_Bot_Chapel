import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { resolve, dirname } from "node:path";

// Task #19 — actual generated-public-portal assertions; no POST, secrets or paid providers.
const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const read = path => readFileSync(resolve(root, path), "utf8");
const pagePath = ".vercel-portal/index.html";
assert.ok(existsSync(resolve(root, pagePath)), "generated public homepage must exist");
const page = read(pagePath);
const source = read("frontend/public/global-media.html");
const css = read(".vercel-portal/global-media.css");
const fail = message => { throw new Error("TASK19 PUBLIC CTA: " + message); };
const first = page.indexOf('<div class="hero-actions"');
const last = first < 0 ? -1 : page.indexOf("</div>", first);
if (first < 0 || last < 0) fail("Missing public hero call-to-action group");
const hero = page.slice(first, last + 6);
for (const [route, label] of [
  ["/join-advertiser.html", "Advertiser inquiry"],
  ["/join-creator.html", "Creator inquiry"],
  ["#ask-alpha", "Ask Alpha guided help"]
]) {
  assert.ok(hero.includes('href="' + route + '"'), label + " is directly reachable from homepage hero");
}
for (const [route, kind] of [
  ["join-advertiser.html", "advertiser"],
  ["join-creator.html", "creator"]
]) {
  assert.ok(existsSync(resolve(root, ".vercel-portal", route)), route + " exists in PUBLIC output");
  const html = read(".vercel-portal/" + route);
  assert.ok(html.includes('data-kind="' + kind + '"'), route + " has correct inquiry kind");
  assert.ok(html.includes('name="processing_acknowledged" required'), route + " requires privacy processing acknowledgement");
  assert.ok(html.includes('name="adult_confirmed" required'), route + " requires adult confirmation");
  assert.ok(html.includes('name="marketing_opt_in"'), route + " keeps marketing consent optional");
}
for (const route of ["/alpha-privacy.html", "/alpha-terms.html"]) {
  assert.ok(page.includes('href="' + route + '"'), route + " linked from homepage");
  assert.ok(existsSync(resolve(root, ".vercel-portal", route.slice(1))), route + " published");
}
assert.ok(source.includes('href="#main-content"') && page.includes('<main id="main-content">'), "functional keyboard skip link");
assert.ok(page.includes('<meta name="viewport"'), "mobile viewport provided");
assert.match(hero, /role="group" aria-label="Choose a public next step"/, "CTA grouping must be announced");
assert.ok(page.includes("not create an account or purchase a campaign"), "interest-only scope is clear");
if (process.env.ALPHA_ASK_ALPHA_FRONTEND_ENABLED === "true") {
  assert.ok(page.includes('data-ask-alpha-ai="true"'), "AI preview requires exact release flag");
  assert.ok(page.includes('id="ask-alpha-ai-consent-panel" hidden'), "AI preview requires explicit consent panel");
  assert.ok(page.includes("Optional AI answers are available with your explicit processing consent"),
    "AI preview clearly discloses optional model processing");
} else {
  assert.ok(page.includes('data-ask-alpha-ai="false"'), "AI stays off without release flag");
  assert.ok(page.includes("not a live AI model"), "Ask Alpha remains transparently scripted");
}
assert.match(css, /\.hero-actions a:focus-visible\s*\{/, "visible keyboard focus style exists");
assert.match(css, /\.hero-actions a\s*\{[^}]*min-height:\s*48px/, "tap targets >= 48px");
assert.match(css, /@media\s*\(max-width:\s*600px\)[\s\S]*?\.hero-actions a\s*\{[^}]*width:\s*100%/, "mobile CTA stacking exists");
assert.ok(!existsSync(resolve(root, ".vercel-portal/creator-dashboard.html")), "protected creator dashboard never copied");
assert.ok(!existsSync(resolve(root, ".vercel-portal/advertiser-dashboard.html")), "protected advertiser dashboard never copied");
assert.ok(!hero.includes("https://"), "public inquiry hero must use same-origin URLs");
console.log("TASK19_PUBLIC_CTA_STATIC_BUILD_PASS — both forms, consent, mobile, accessibility and restricted routing validated");

const creatorLogin = read(".vercel-portal/creator-login.html");
for (const route of ["/api/auth/login?returnUrl=%2Fcreator-dashboard.html", "/creator-registration.html"]) {
  assert.ok(creatorLogin.includes('href="' + route + '"'), "creator account entry uses official-domain redirect: " + route);
  const path = new URL(route, 'https://alphacreativecontent.com').pathname;
  const redirect = JSON.parse(read("vercel.json")).redirects.find(rule => rule.source === path);
  assert.equal(redirect?.destination, 'https://bliss-bot-production-5eb8.up.railway.app' + path);
  assert.equal(redirect?.statusCode, 303, "entry redirects never forward POST bodies");
}
assert.ok(!creatorLogin.includes('href="/creator-signin-preview.html"') && !creatorLogin.includes('/creator-signin-preview.html'), "obsolete preview is not the creator login entry");
assert.ok(!existsSync(resolve(root, ".vercel-portal/creator-registration.html")), "creator registration and its credentials remain on application origin");
assert.ok(creatorLogin.includes("manual review") && creatorLogin.includes("payout permissions"), "creator access and commercial boundaries disclosed");
console.log("TASK4_CREATOR_PUBLIC_ENTRY_BUILD_PASS");


 // Eight market acquisition links are suggestions only; no automated consent or checkout.
 const services = read(".vercel-portal/services.html");
 const intake = read(".vercel-portal/join-advertiser.html");
 const script = read(".vercel-portal/alpha-intake.js");
 for (const [market,currency] of Object.entries({MANILA:"PHP",KUALA_LUMPUR:"MYR",MEDELLIN:"COP",SANTO_DOMINGO:"DOP",BUCHAREST:"RON",MADRID:"EUR",LISBON:"EUR",VILNIUS:"EUR"})) {
   assert.ok(services.includes('href="/join-advertiser.html?service=starter&amp;market='+market+'"'),market+" direct Starter inquiry link");
   assert.ok(intake.includes('<option value="'+market+'">'),market+" supported intake option");
   assert.ok(intake.includes('<option value="'+currency+'">'),market+" local budget currency option");
   assert.ok(script.includes(market+': ["'+currency+'",'),market+" allowlisted market suggestion");
 }
 assert.ok(services.includes("proposed service price remains $149 USD"));
 assert.ok(intake.includes('name="contact_consent" required'));
 assert.ok(!/name="contact_consent"[^>]*\bchecked\b/.test(intake),"contact consent never prechecked");
 console.log("EIGHT_MARKET_STARTER_INQUIRY_BUILD_PASS");
const starter = page.match(/<section class="journey" id="starter-package"[\s\S]*?<\/section>/)?.[0];
assert.ok(starter, "Starter offer visible on generated commercial homepage");
for (const phrase of ["Digital Advertising Starter Package", "$149 USD", "proposed one-time service price", "Two static or carousel advertising creatives", "One short social advertising video", "Three advertising copy sets", "One agreed language and one revision", "48–72 hours after confirmed payment and a complete approved brief", "This is a free inquiry, not a purchase or a request for payment."]) {
  assert.ok(starter.includes(phrase), "Starter homepage scope: " + phrase);
}
assert.ok(starter.includes('href="/join-advertiser.html?service=starter"'), "Direct same-origin Starter inquiry");
assert.ok(starter.includes('href="/services.html"'), "Existing detailed offer and market selection");
assert.ok(starter.includes("Paid media, ongoing management, booked creators and campaign publication are excluded."), "Starter exclusions");
assert.ok(!/https?:\/\/|<form\b|checkout\.stripe|buy\.stripe/i.test(starter), "No payment or data submission from featured offer");
console.log("STARTER_HOMEPAGE_INQUIRY_BUILD_PASS");
