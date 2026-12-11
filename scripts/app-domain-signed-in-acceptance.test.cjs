"use strict";
// Offline tests for the signed-in acceptance helpers (no network, no browser, no credentials).
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { fixtureKey, cookieFindings, ROLE_MATRIX, trustedCredentialPage, roleOk, failureCategory } = require("./app-domain-signed-in-acceptance.cjs");
const HOST = "app.alphacreativecontent.com";

test("fixture keys are deterministic, per-identity, case-insensitive and UUID-shaped", () => {
  const a = fixtureKey("Test.Advertiser@example.test");
  assert.equal(a, fixtureKey("test.advertiser@example.test "));
  assert.notEqual(a, fixtureKey("other@example.test"));
  assert.match(a, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-8[0-9a-f]{3}-[0-9a-f]{12}$/);
  assert.ok(!a.includes("example"), "key must not reveal the email");
});

test("cookie findings require Secure, HttpOnly, Lax/Strict and host-only", () => {
  const good = [
    { name: "__Host-Bliss-Session", secure: true, httpOnly: true, sameSite: "Lax", domain: HOST, path: "/" },
    { name: "__Host-Bliss-Csrf", secure: true, httpOnly: true, sameSite: "Strict", domain: HOST, path: "/" },
  ];
  assert.ok(cookieFindings(good, HOST).every(([, ok]) => ok));
  const bad = [{ name: "__Host-Bliss-Session", secure: true, httpOnly: false, sameSite: "None", domain: ".alphacreativecontent.com", path: "/" }];
  const failed = cookieFindings(bad, HOST).filter(([, ok]) => !ok).map(([c]) => c);
  assert.deepEqual(failed, ["session cookie HttpOnly", "session cookie SameSite=Lax", "session cookie host-only on app host", "csrf cookie present", "no cookie scoped to a parent domain"]);
  assert.deepEqual(cookieFindings([], HOST)[0], ["session cookie present", false]);
});

test("role matrix keeps advertiser, creator and staff surfaces disjoint", () => {
  assert.ok(ROLE_MATRIX.advertiser.deny.includes("/api/internal/creative-readiness"));
  assert.ok(ROLE_MATRIX.creator.deny.includes("/api/advertisers/me"));
  assert.ok(ROLE_MATRIX.advertiser.deny.includes("/api/creators/registration"));
  for (const r of Object.values(ROLE_MATRIX)) for (const p of r.allow) assert.ok(!r.deny.includes(p));
});

test("credentials are typed only on the exact official login page with an authorization id", () => {
  assert.ok(trustedCredentialPage("https://app.alphacreativecontent.com/login.html?authorization_id=abc12345-def"));
  assert.ok(trustedCredentialPage("https://app.alphacreativecontent.com/oauth-consent.html?authorization_id=abc12345-def"));
  assert.equal(trustedCredentialPage("https://bliss-bot-production-5eb8.up.railway.app/oauth-consent.html?authorization_id=abc12345-def"), false);
  assert.equal(trustedCredentialPage("https://app.alphacreativecontent.com/oauth-consent.html.evil?authorization_id=abc12345-def"), false);
  assert.equal(trustedCredentialPage("https://app.alphacreativecontent.com/advertiser-login.html?authorization_id=abc12345-def"), false);
  for (const bad of ["http://app.alphacreativecontent.com/login.html?authorization_id=abc12345",
    "https://app.alphacreativecontent.com.evil.test/login.html?authorization_id=abc12345",
    "https://bliss-bot-production-5eb8.up.railway.app/login.html?authorization_id=abc12345",
    "https://app.alphacreativecontent.com/login.html", "https://app.alphacreativecontent.com/login.html?authorization_id=<x>",
    "https://user:pw@app.alphacreativecontent.com/login.html?authorization_id=abc12345", "not a url"])
    assert.equal(trustedCredentialPage(bad), false, bad);
});

test("role check requires the lane role and rejects another lane's role", () => {
  // Least privilege: role-free advertisers and creator; staff exactly bliss.operator (never admin/reviewer extra).
  assert.ok(roleOk([], "advertiser"));
  assert.ok(roleOk([], "advertiser_b"));
  assert.ok(roleOk([], "creator"));
  assert.ok(roleOk(["bliss.operator"], "staff"));
  assert.equal(roleOk(["bliss.advertiser"], "advertiser"), false);
  assert.equal(roleOk(["bliss.operator", "bliss.admin"], "staff"), false);
  assert.equal(roleOk(["bliss.admin"], "staff"), false);
  assert.equal(roleOk(["bliss.reviewer"], "staff"), false);
  assert.equal(roleOk(["bliss.creator"], "creator"), false);
  assert.equal(roleOk(null, "staff"), false);
  const { advertiserState } = require("./app-domain-signed-in-acceptance.cjs");
  assert.equal(advertiserState({ status: 404 }), "NOT_REGISTERED");
  assert.equal(advertiserState({ status: 200, body: { status: "PENDING_REVIEW" } }), "PENDING_REVIEW");
  assert.equal(advertiserState({ status: 200, body: { status: "ACTIVE" } }), "ACTIVE");
  assert.equal(advertiserState({ status: 403 }), null);
  assert.equal(advertiserState({ status: 500 }), null);
});

test("failures are reported as fixed categories without exception text", () => {
  assert.equal(failureCategory(new Error("page.fill: secret@example.test at https://x/login.html?authorization_id=1")), "UNEXPECTED");
  assert.equal(failureCategory(new Error("Timeout 30000ms exceeded")), "TIMEOUT");
  assert.equal(failureCategory(new Error("challenge not as expected; credentials not entered")), "CHALLENGE_NOT_AS_EXPECTED");
  assert.equal(failureCategory(new Error("credential page not trusted; credentials not entered")), "CREDENTIAL_PAGE_NOT_TRUSTED");
});

test("a run with any skipped or unavailable check is never green acceptance", () => {
  const { acceptanceVerdict } = require("./app-domain-signed-in-acceptance.cjs");
  assert.equal(acceptanceVerdict({ pass: 0, fail: 0, skip: 4 }), "NOT_ACCEPTANCE_LANES_MISSING");
  assert.equal(acceptanceVerdict({ pass: 12, fail: 0, skip: 1 }), "NOT_ACCEPTANCE_LANES_MISSING");
  assert.equal(acceptanceVerdict({ pass: 0, fail: 0, skip: 0 }), "NOT_ACCEPTANCE_LANES_MISSING");
  assert.equal(acceptanceVerdict({ pass: 9, fail: 1, skip: 3 }), "FAILED");
  assert.equal(acceptanceVerdict({ pass: 20, fail: 0, skip: 0 }), "ACCEPTED");
  // An operator's deliberate writes=false is distinct from a missing lane; approval pending is its own state.
  assert.equal(acceptanceVerdict({ pass: 30, fail: 0, skip: 0, intentional: 2, pendingApproval: 0 }), "ACCEPTED_READ_ONLY");
  assert.equal(acceptanceVerdict({ pass: 30, fail: 0, skip: 0, intentional: 2, pendingApproval: 2 }), "NOT_ACCEPTANCE_APPROVAL_PENDING");
  assert.equal(acceptanceVerdict({ pass: 30, fail: 0, skip: 1, intentional: 2, pendingApproval: 2 }), "NOT_ACCEPTANCE_LANES_MISSING");
});

test("approved business check uses the real AdvertiserSelfSummaryDto field (advertiserId) and VERIFIED status", () => {
  const { ownBusinessId } = require("./app-domain-signed-in-acceptance.cjs");
  const dto = { advertiserId: "3f2b8c1e-0d4a-4c6e-9f10-2a7b5c9d1e44", name: "Fictional Test Co", countryCode: "US",
    website: null, authorityStatus: "VERIFIED" };
  assert.equal(ownBusinessId({ status: 200, body: dto }), dto.advertiserId);
  assert.equal(ownBusinessId({ status: 200, body: { id: dto.advertiserId, authorityStatus: "VERIFIED" } }), null, "old 'id' field is not the contract");
  assert.equal(ownBusinessId({ status: 200, body: { ...dto, advertiserId: "00000000-0000-0000-0000-000000000000" } }), null);
  assert.equal(ownBusinessId({ status: 200, body: { ...dto, authorityStatus: "PENDING" } }), null);
  assert.equal(ownBusinessId({ status: 403, body: dto }), null);
});

test("registration body is labelled, consented, non-marketing and idempotent per identity", () => {
  const { registrationBody, TEST_BUSINESS_PREFIX } = require("./app-domain-signed-in-acceptance.cjs");
  const a = registrationBody("advertiser", "bliss-accept-advertiser-a@x.test");
  assert.ok(a.businessName.startsWith(TEST_BUSINESS_PREFIX));
  assert.equal(a.processingConsent, true); assert.equal(a.termsAccepted, true); assert.equal(a.marketingOptIn, false);
  assert.equal(a.privacyNoticeVersion, "advertiser-privacy-2026-11-20-v2"); assert.equal(a.termsVersion, "advertiser-terms-2026-11-20-v2");
  assert.equal(a.requestKey, registrationBody("advertiser", "BLISS-ACCEPT-ADVERTISER-A@x.test").requestKey, "stable key per identity");
  assert.notEqual(a.requestKey, registrationBody("advertiser_b", "bliss-accept-advertiser-b@x.test").requestKey);
});

test("staff approval only ever matches this run's labelled test receipts", () => {
  const { approvalFor, TEST_BUSINESS_PREFIX } = require("./app-domain-signed-in-acceptance.cjs");
  const own = new Map([["r-test", { advertiserId: "a-1", subject: "s-1", businessName: TEST_BUSINESS_PREFIX + "Advertiser A" }]]);
  const ok = { receiptId: "r-test", advertiserId: "a-1", subject: "s-1", businessName: TEST_BUSINESS_PREFIX + "Advertiser A",
    status: "PENDING_REVIEW", processingConsent: true, termsAccepted: true, marketingOptIn: false,
    privacyNoticeVersion: "advertiser-privacy-2026-11-20-v2", termsVersion: "advertiser-terms-2026-11-20-v2" };
  assert.deepEqual(approvalFor(ok, own), { receiptId: "r-test", advertiserId: "a-1", subject: "s-1",
    businessIdentityReviewed: true, consentReviewed: true });
  assert.equal(approvalFor({ ...ok, receiptId: "r-real-customer" }, own), null, "never a receipt this run did not create");
  assert.equal(approvalFor({ ...ok, businessName: "Real Customer LLC" }, own), null, "never an unlabelled business");
  assert.equal(approvalFor({ ...ok, status: "ACTIVE" }, own), null);
  assert.equal(approvalFor({ ...ok, processingConsent: false }, own), null);
  assert.equal(approvalFor({ ...ok, termsVersion: "old" }, own), null);
  assert.equal(approvalFor({ ...ok, subject: "s-other" }, own), null);
  assert.equal(approvalFor({ ...ok, advertiserId: "a-other" }, own), null);
  assert.equal(approvalFor({ ...ok, businessName: TEST_BUSINESS_PREFIX + "Advertiser B" }, own), null);
  assert.equal(approvalFor(undefined, own), null);
});

test("dedicated identities and authenticated session prerequisites fail closed for writes", () => {
  const { TEST_EMAILS, dedicatedIdentitySet, authenticatedTestSession, writePermitted } = require("./app-domain-signed-in-acceptance.cjs");
  const ids = Object.entries(TEST_EMAILS).map(([role,email]) => ({role,email,password:"fixture-only"}));
  assert.equal(dedicatedIdentitySet(ids), true);
  assert.equal(dedicatedIdentitySet(ids.slice(0,3)), false);
  assert.equal(dedicatedIdentitySet(ids.map((x,i)=>i===0 ? {...x,email:"unrelated@example.test"}:x)), false);
  assert.equal(dedicatedIdentitySet(ids.map((x,i)=>i===0 ? {...x,password:""}:x)), false);
  const id = ids.find(x=>x.role==="staff");
  const s = {status:200,body:{isAuthenticated:true,accessAllowed:true,email:id.email,roles:["bliss.operator"],csrfToken:"fixture-csrf-token"}};
  assert.equal(authenticatedTestSession(s,id),true);
  assert.equal(writePermitted(s,id,[{status:"PENDING_APPROVAL"}]),true);
  assert.equal(writePermitted(s,id,[{status:"FAIL"}]),false);
  assert.equal(writePermitted(s,id,[{status:"SKIP"}]),false);
  assert.equal(writePermitted({...s,body:{...s.body,email:"other@example.test"}},id,[]),false);
  assert.equal(writePermitted({...s,body:{...s.body,roles:["bliss.admin"]}},id,[]),false);
  assert.equal(writePermitted({...s,body:{...s.body,csrfToken:null}},id,[]),false);
});

test("login status diagnostics report only exact app-authored strings", () => {
  const { loginStatusClass } = require("./app-domain-signed-in-acceptance.cjs");
  assert.equal(loginStatusClass("Sign-in failed. Check your email and password, then try again."), "Sign-in failed. Check your email and password, then try again.");
  assert.equal(loginStatusClass("  Signing in…  "), "Signing in…");
  assert.equal(loginStatusClass("Invalid login credentials for bliss-accept-staff@alphacreativecontent.com"), "UNLISTED");
  assert.equal(loginStatusClass(""), "EMPTY");
  assert.equal(loginStatusClass(null), "EMPTY");
});
