import assert from "node:assert/strict";
import { readFileSync, existsSync } from "node:fs";
const base = ".vercel-portal/";
const read = name => readFileSync(base+name,"utf8");
const application = new URL(process.env.BLISS_APPLICATION_ORIGIN);
assert.equal(application.protocol, "https:");
assert.equal(application.origin + "/", application.href, "application configuration must be an origin");
const applicationHref = route => 'href="' + new URL(route, application).href + '"';
const forms = [
  ["join-creator.html","creator"],
  ["join-advertiser.html","advertiser"],
  ["privacy-request.html","privacy"]
];
for(const [file,kind] of forms){
  assert.ok(existsSync(base+file),file+" deployed");
  const html = read(file);
  assert.ok(html.includes('data-kind="'+kind+'"'),kind+" form");
  assert.ok(html.includes('name="processing_acknowledged" required'),"purpose acknowledgement");
  assert.ok(html.includes('name="adult_confirmed" required'),"adult confirmation");
  assert.ok(html.includes('name="marketing_opt_in"'),"optional marketing checkbox");
  assert.ok(!html.includes('name="marketing_opt_in" checked'),"never pre-check marketing");
  assert.ok(html.includes('name="middle_name"'),"honeypot");
  assert.ok(html.includes("/alpha-privacy.html"),"policy disclosed");
  assert.ok(html.includes("type=\"email\""),"email field");
}
const portal=read("index.html");
assert.ok(portal.includes('href="/join-creator.html"'),"public creator home CTA");
assert.ok(portal.includes('href="/join-advertiser.html"'),"public advertiser home CTA");
assert.ok(portal.includes('href="/creator-account.html"'),"creator account entry point");
assert.ok(portal.includes(applicationHref("/creator-login.html")),"creator-specific home login uses application origin");
assert.ok(portal.includes(applicationHref("/advertiser-login.html")),"advertiser-specific home login uses application origin");
assert.ok(!portal.includes('href="/creator-login.html"') && !portal.includes('href="/advertiser-login.html"'),
  "corporate homepage does not split login onto Vercel");
for(const file of ["services.html","contact.html"]){
  assert.ok(existsSync(base+file), file + " published");
  assert.ok(read(file).includes("ALPHA GLOBAL MEDIA LLC"), file + " identifies legal business");
}
const services=read("services.html");
assert.ok(services.includes("Advertising and creator collaboration services"), "services identified");
assert.ok(services.includes("transaction currency"), "quote currency disclosed per engagement");
assert.ok(services.includes("No online checkout is enabled"), "unavailable payments disclosed");
assert.ok(services.includes("/contact.html"), "services link to contact");
const contact=read("contact.html");
for(const path of ["/join-advertiser.html","/join-creator.html","/privacy-request.html"])
  assert.ok(contact.includes('href="'+path+'"'), "contact route available: "+path);
assert.ok(portal.includes('href="/contact.html"'), "public contact link visible on homepage");
assert.ok(portal.includes('href="/services.html"'), "public services link visible on homepage");
for(const file of ["join-creator.html","join-advertiser.html"]){
  assert.ok(read(file).includes("PUBLIC INQUIRY · NOT AN ACCOUNT"), "clear inquiry-only status");
  assert.ok(!read(file).includes("ALPHA INTEREST FORM · NOT YET VERIFIED"), "no misleading unverified business banner");
}
assert.ok(existsSync(base+"creator-account.html"),"creator account explainer published");
const account=read("creator-account.html");
assert.ok(account.includes("Secure registration is handled by the application server and remains subject to its access controls."),"creator registration access controls remain disclosed");
assert.ok(account.includes(applicationHref("/creator-registration.html")),"registration and API stay on application origin");
assert.ok(account.includes(applicationHref("/creator-dashboard.html")),"dashboard link stays on application origin");
assert.ok(account.includes(applicationHref("/api/auth/login?returnUrl=%2Fcreator-dashboard.html")),"login and OIDC callback stay on application origin");
assert.ok(!existsSync(base+"creator-dashboard.html"),"authenticated dashboard is not split onto Vercel");
assert.ok(!existsSync(base+"creator-dashboard.js"),"dashboard API script remains on Railway");
assert.ok(!existsSync(base+"creator-registration.html"),"password registration page stays on Railway origin");
assert.ok(!existsSync(base+"creator-registration.js"),"registration API client stays on Railway origin");
for(const file of ["alpha-privacy.html","alpha-terms.html","alpha-intake.css","alpha-intake.js"]){
  assert.ok(existsSync(base+file),file+" copied");
}
for(const file of ["creator-registration-preview.html","creator-registration-preview.js","oauth-consent.html","brand-intake.html"]){
  assert.ok(!existsSync(base+file),file+" must remain unpublished");
}
assert.ok(!existsSync(base+"creator-registration.html"),"creator signup/password page stays on Railway origin");
assert.ok(!existsSync(base+"creator-registration.js"),"creator registration API client stays on Railway origin");
assert.ok(!existsSync(base+"advertiser-registration.html"),"advertiser signup/password page stays on Railway origin");
assert.ok(!existsSync(base+"advertiser-registration.js"),"advertiser registration API client stays on Railway origin");

for (const [file, route] of [
  ["creator-login.html", "/api/auth/login?returnUrl=%2Fcreator-dashboard.html"],
  ["advertiser-login.html", "/api/auth/login?returnUrl=%2Fadvertiser-registration.html"]
]) {
  assert.ok(existsSync(base + file), file + " is publicly discoverable");
  const page = read(file);
  const expected = applicationHref(route);
  assert.ok(page.includes(expected), file + " authenticates on protected Railway origin");
  assert.ok(!page.includes('href="/api/auth/login?returnUrl='), file + " must not submit auth on public Vercel origin");
  assert.ok(!page.includes('<input type="password"'), file + " does not solicit passwords on Vercel");
  assert.ok(!page.includes("SUPABASE_SERVICE_ROLE_KEY"), file + " contains no service credential");
}
assert.ok(!existsSync(base + "advertiser-dashboard.html"), "private advertiser dashboard stays on Railway");
assert.ok(!existsSync(base + "advertiser-dashboard.js"), "advertiser profile client stays on Railway");

const js=read("alpha-intake.js");
assert.ok(js.includes('response.status === 201'),"don't claim success without HTTP 201");
assert.ok(js.includes('result.receipt_id'),"receipt readback required");
assert.ok(js.includes('credentials: "omit"'),"no auth cookies across origins");
assert.ok(!js.includes("SUPABASE_SERVICE_ROLE_KEY"),"no server secret in browser");
assert.ok(!js.includes("localStorage"),"no local PII cache");
console.log("Public ALPHA intake forms: 35+ privacy, routing and publication invariants PASS");

// Stripe P0: all published pages must have valid public links and no unapproved paid policies.
await import("./stripe-public-link-smoke.mjs");
