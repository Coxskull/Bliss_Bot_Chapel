"use strict";
// Task 13 (#571) signed-in hosted acceptance on https://app.alphacreativecontent.com.
// Real browser login through the production flow (Supabase OAuth server -> /login.html consent ->
// /signin-oidc), then session, cookie, CSRF, CORS, role-boundary, reload-persistence, tenant and
// logout checks. Credentials come ONLY from GitHub Actions secrets for owner-provided TEST identities;
// they are never printed, logged, screenshotted or written to the report.
//
// Identities (each optional; missing ones are SKIPPED, never counted as passing):
//   BLISS_ACCEPT_ADVERTISER_EMAIL / _PASSWORD      approved test advertiser A
//   BLISS_ACCEPT_ADVERTISER_B_EMAIL / _PASSWORD    second approved test advertiser (tenant boundary)
//   BLISS_ACCEPT_CREATOR_EMAIL / _PASSWORD         test creator
//   BLISS_ACCEPT_STAFF_EMAIL / _PASSWORD           issuer-bound staff test identity
// Writes: only with --writes true. One idempotent DRAFT campaign per test advertiser, fixed request
// key, clearly labelled; repeated runs reuse it. No offer, payment, AI, outreach or dispatch.
const fs = require("node:fs/promises");
const path = require("node:path");
const crypto = require("node:crypto");

const APP = "https://app.alphacreativecontent.com";
const APEX = "https://alphacreativecontent.com";
const IDP_HOST = "giujjtscdvtpyjpnceag.supabase.co";
const FIXTURE_NAME = "AGM-571 acceptance fixture - do not process";
const FIXTURE_BRIEF = "Automated signed-in acceptance record for owner-provided test identity. Not a customer order.";
// Labelled test businesses created ONLY through the real registration API by the dedicated test identities.
// Staff approval refuses any queue row whose business name does not carry this exact prefix.
const TEST_BUSINESS_PREFIX = "ALPHA ACCEPTANCE TEST - not a customer - ";
// Fixed, dedicated acceptance identities provisioned under the owner's authority.
// These public account identifiers are not passwords or authentication tokens.
const TEST_EMAILS = Object.freeze({
  advertiser: "bliss-accept-advertiser-a@alphacreativecontent.com",
  advertiser_b: "bliss-accept-advertiser-b@alphacreativecontent.com",
  creator: "bliss-accept-creator@alphacreativecontent.com",
  staff: "bliss-accept-staff@alphacreativecontent.com"
});
const TEST_ADVERTISER_SUBJECTS = Object.freeze({
  advertiser: "aa872cdf-aef1-4e3f-9e2a-e8bc68777707",
  advertiser_b: "b54df20b-fdd1-4c39-98d4-c79bca6767c1"
});
function dedicatedIdentitySet(ids) {
  return ids.length === 4 && new Set(ids.map(x => x.role)).size === 4 &&
    ids.every(x => Object.hasOwn(TEST_EMAILS, x.role) && x.email === TEST_EMAILS[x.role] &&
      typeof x.password === "string" && x.password.length > 0);
}
function authenticatedTestSession(s, id) {
  return s?.status === 200 && s.body?.isAuthenticated === true && s.body?.accessAllowed === true &&
    s.body?.email === TEST_EMAILS[id.role] && id.email === TEST_EMAILS[id.role] &&
    roleOk(s.body.roles, id.role) && typeof s.body.csrfToken === "string" && s.body.csrfToken.length > 10;
}
function writePermitted(s, id, results) {
  return authenticatedTestSession(s, id) &&
    !results.some(r => r.status === "FAIL" || r.status === "SKIP");
}
const ADVERTISER_PRIVACY_NOTICE = "advertiser-privacy-2026-11-20-v2";
const ADVERTISER_TERMS = "advertiser-terms-2026-11-20-v2";
function registrationBody(lane, email) {
  return { requestKey: fixtureKey(email + ":registration"), businessName: TEST_BUSINESS_PREFIX + (lane === "advertiser" ? "Advertiser A" : "Advertiser B"),
    countryCode: "US", website: null, processingConsent: true, termsAccepted: true, marketingOptIn: false,
    privacyNoticeVersion: ADVERTISER_PRIVACY_NOTICE, termsVersion: ADVERTISER_TERMS };
}
// Staff may approve a queue row only if it is one of the receipts this run's test identities created AND it is
// labelled as a test business. Returns the exact approval body or null. Real applicants are never matched.
function approvalFor(row, ownReceipts) {
  const expected = row && ownReceipts.get(row.receiptId);
  if (!expected || row.advertiserId !== expected.advertiserId || row.subject !== expected.subject
    || row.businessName !== expected.businessName || row.status !== "PENDING_REVIEW"
    || row.processingConsent !== true || row.termsAccepted !== true
    || row.privacyNoticeVersion !== ADVERTISER_PRIVACY_NOTICE || row.termsVersion !== ADVERTISER_TERMS) return null;
  return { receiptId: row.receiptId, advertiserId: row.advertiserId, subject: row.subject,
    businessIdentityReviewed: true, consentReviewed: true };
}

// Expected status per role for read endpoints (GET). 503 = route closed by release flag (reported).
// Supported acceptance-identity model (#882): advertisers and the creator are ROLE-FREE registrants approved
// only through real staff operator review (membership-backed); staff holds exactly bliss.operator.
// Lane-specific allow checks that depend on the lifecycle (registration/approval) are handled in main().
const ROLE_MATRIX = {
  advertiser: { allow: [], deny: ["/api/creators/registration", "/api/internal/creative-readiness",
    "/api/advertisers/operator-review", "/api/internal/commercial-opportunities"] },
  creator: { allow: [], deny: ["/api/advertisers/me", "/api/internal/creative-readiness",
    "/api/creators/operator-review", "/api/advertisers/operator-review"] },
  staff: { allow: ["/api/internal/creative-readiness", "/api/advertisers/operator-review"],
    deny: ["/api/advertisers/me", "/api/creators/registration"] },
};
// Exact role SET expected in /api/auth/session (any extra role, including bliss.admin for staff, is a failure).
const EXACT_ROLES = { advertiser: [], creator: [], staff: ["bliss.operator"] };
const EXPECTED_ROLE = { advertiser: "advertiser", advertiser_b: "advertiser", creator: "creator", staff: "staff" };
// App-authored #status strings from tools/supabase-login/login.js. Only an EXACT match is ever reported;
// anything else (including provider text) is reported as UNLISTED. Never contains credentials or user data.
const LOGIN_STATUS_WHITELIST = new Set([
  "Preparing secure sign in…", "Checking your session…", "Checking the Bliss Bot sign-in request…",
  "Enter the email and password for your approved ALPHA account.", "Signing in…",
  "Sign-in failed. Check your email and password, then try again.",
  "Sign-in could not reach the account service. Check your connection and try again.",
  "Sign-in could not be completed. Check your connection and try again.",
  "Sign-in is taking too long. Check your connection and try again.",
  "Signed in, but the session could not be confirmed. Try again or start again from Bliss Bot.",
  "Signed in. Review the request below.", "Completing authorization…", "Returning to Bliss Bot…",
  "Continuing to Bliss Bot…", "The authorization decision could not be completed.", "This application is not approved.",
  "Unable to validate this sign-in request. Start again from Bliss Bot.", "Unexpected callback. Start again from Bliss Bot.",
  "Start sign in from Bliss Bot to continue.", "Test sign in is not available yet.",
  "Secure sign in could not load. Refresh this page or start again from Bliss Bot."]);
function loginStatusClass(text) {
  const t = String(text ?? "").trim();
  return t === "" ? "EMPTY" : LOGIN_STATUS_WHITELIST.has(t) ? t : "UNLISTED";
}
// Fixed, value-free failure categories: never echo exception text (it can contain URLs, selectors or input).
function failureCategory(e) {
  const m = String(e && e.message || "");
  if (/challenge/i.test(m)) return "CHALLENGE_NOT_AS_EXPECTED";
  if (/credential page/i.test(m)) return "CREDENTIAL_PAGE_NOT_TRUSTED";
  if (/Timeout/i.test(m)) return "TIMEOUT";
  if (/net::|ERR_/i.test(m)) return "NETWORK";
  return "UNEXPECTED";
}
const LOGIN_PAGE = { advertiser: "/advertiser-login.html", advertiser_b: "/advertiser-login.html",
  creator: "/creator-login.html", staff: "/advertiser-login.html" };

// Deterministic per-identity fixture key (UUID shape) so writes are idempotent and never collide.
function fixtureKey(email) {
  const h = crypto.createHash("sha256").update("agm-571-acceptance-fixture:" + email.trim().toLowerCase()).digest("hex");
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-4${h.slice(13, 16)}-8${h.slice(17, 20)}-${h.slice(20, 32)}`;
}
function cookieFindings(cookies, appHost) {
  const out = [];
  const session = cookies.find(c => c.name === "__Host-Bliss-Session");
  out.push(["session cookie present", !!session]);
  if (session) {
    out.push(["session cookie Secure", session.secure === true]);
    out.push(["session cookie HttpOnly", session.httpOnly === true]);
    out.push(["session cookie SameSite=Lax", session.sameSite === "Lax"]);
    out.push(["session cookie host-only on app host", session.domain === appHost && session.path === "/"]);
  }
  const csrf = cookies.find(c => c.name === "__Host-Bliss-Csrf");
  out.push(["csrf cookie present", !!csrf]);
  if (csrf) out.push(["csrf cookie Secure+HttpOnly+Strict+host-only",
    csrf.secure && csrf.httpOnly && csrf.sameSite === "Strict" && csrf.domain === appHost && csrf.path === "/"]);
  out.push(["no cookie scoped to a parent domain", !cookies.some(c => c.domain.startsWith("."))]);
  return out;
}
// Credentials may only be typed on the exact official login page carrying an authorization id.
// The issuer's authorization pages on the official host: /oauth-consent.html (configured authorization path)
// and /login.html. Both serve the same reviewed form and oauth-consent.bundle.js. Nothing else is trusted.
const CREDENTIAL_PAGES = new Set(["/oauth-consent.html", "/login.html"]);
function trustedCredentialPage(href) {
  try {
    const u = new URL(href);
    return u.protocol === "https:" && u.origin === APP && CREDENTIAL_PAGES.has(u.pathname)
      && /^[A-Za-z0-9-]{8,128}$/.test(u.searchParams.get("authorization_id") ?? "") && !u.username && !u.password;
  } catch { return false; }
}
function roleOk(roles, role) {
  if (!Array.isArray(roles)) return false;
  const want = EXACT_ROLES[EXPECTED_ROLE[role]];
  return roles.length === want.length && [...roles].sort().every((r, i) => r === [...want].sort()[i]);
}
// AdvertiserSelfSummaryDto(Guid AdvertiserId, Name, CountryCode, Website, AuthorityStatus): JSON advertiserId
// (nonzero UUID) and authorityStatus "VERIFIED".
const UUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
function ownBusinessId(me) {
  const id = me?.body?.advertiserId;
  if (me?.status !== 200 || typeof id !== "string" || !UUID_RE.test(id) || /^0{8}-0{4}-0{4}-0{4}-0{12}$/.test(id)) return null;
  return me.body.authorityStatus === "VERIFIED" ? id : null;
}
// Advertiser lifecycle from the role-free registration lane. registration-status: 404 = not registered yet,
// 200 = own receipt + membership status. Anything else is a contract failure.
function advertiserState(statusResponse) {
  if (statusResponse.status === 404) return "NOT_REGISTERED";
  if (statusResponse.status === 200 && typeof statusResponse.body?.status === "string") return statusResponse.body.status;
  return null;
}
module.exports = { fixtureKey, cookieFindings, ROLE_MATRIX, trustedCredentialPage, roleOk, failureCategory, EXPECTED_ROLE, advertiserState, EXACT_ROLES, ownBusinessId, registrationBody, approvalFor, TEST_BUSINESS_PREFIX, loginStatusClass, TEST_EMAILS, dedicatedIdentitySet, authenticatedTestSession, writePermitted };

async function main() {
  const argv = process.argv.slice(2);
  const opt = k => { const i = argv.indexOf("--" + k); return i >= 0 ? argv[i + 1] : undefined; };
  const writes = opt("writes") === "true";
  const out = path.resolve(opt("out") ?? "BrowserEvidence/signed-in");
  await fs.mkdir(out, { recursive: true });
  const identities = ["advertiser", "advertiser_b", "creator", "staff"].map(role => {
    const p = "BLISS_ACCEPT_" + role.toUpperCase();
    return { role, email: process.env[p + "_EMAIL"], password: process.env[p + "_PASSWORD"] };
  });
  const results = [];
  // ok: true PASS | false FAIL | null SKIP (missing/unavailable: never acceptance) |
  // "INTENTIONAL" (operator chose writes=false) | "PENDING_APPROVAL" (identity fine, staff approval not yet done).
  const statusOf = ok => ok === "INTENTIONAL" || ok === "PENDING_APPROVAL" ? ok : ok === null ? "SKIP" : ok ? "PASS" : "FAIL";
  const rec = (role, check, ok, detail = "") => { const status = statusOf(ok); results.push({ role, check, status, detail });
    console.log(`${status} [${role}] ${check}${detail ? " — " + detail : ""}`); };
  // A misconfigured or missing identity must stop the write run before any login or mutation.
  if (!dedicatedIdentitySet(identities)) {
    for (const id of identities) rec(id.role, "dedicated acceptance identity configured", false);
    await fs.writeFile(path.join(out, "signed-in-report.json"), JSON.stringify({ writes, pass: 0, fail: 4, skip: 0, results }, null, 2));
    process.exitCode = 1;
    return;
  }
  const { chromium } = require("playwright");
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined });
  const appHost = new URL(APP).host;
  const draftKeys = {};
  const pendingReceipts = new Map();
  const sessions = {};

  for (const id of identities) {
    if (!id.email || !id.password) { rec(id.role, "identity provided", null, "secret not configured"); continue; }
    const role = id.role.startsWith("advertiser") ? "advertiser" : id.role;
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    let step = "start";
    const page = await context.newPage();
    try {
      // 1. Real sign-in through the production flow.
      await page.goto(APP + LOGIN_PAGE[id.role], { waitUntil: "networkidle" });
      const idpRequest = page.waitForRequest(r => new URL(r.url()).host === IDP_HOST, { timeout: 20000 });
      await page.locator('a[href^="/api/auth/login"]').first().click();
      const authorize = new URL((await idpRequest).url());
      const challengeOk = authorize.protocol === "https:" && authorize.host === IDP_HOST
        && authorize.searchParams.get("redirect_uri") === APP + "/signin-oidc" && authorize.searchParams.get("code_challenge_method") === "S256";
      rec(id.role, "challenge: exact IdP, app redirect_uri, S256", challengeOk);
      if (!challengeOk) throw new Error("challenge not as expected; credentials not entered");
      step = "await-credential-page";
      await page.waitForURL(u => u.origin === APP && CREDENTIAL_PAGES.has(u.pathname), { timeout: 30000 });
      if (!trustedCredentialPage(page.url())) throw new Error("credential page not trusted; credentials not entered");
      const form = page.locator("form#login");
      step = "await-login-form";
      await form.waitFor({ state: "visible", timeout: 30000 });
      await form.locator('[name="email"]').fill(id.email);
      await form.locator('[name="password"]').fill(id.password);
      await form.locator("button").first().click();
      // Supabase remembers a prior approval for this client: then the page returns to the app directly
      // without showing consent (login.js: no authorization_id in details -> redirect). Accept either path.
      step = "await-consent-or-return-after-sign-in";
      const returnedToApp = u => u.host === appHost && !CREDENTIAL_PAGES.has(u.pathname) && !u.pathname.startsWith("/signin-oidc");
      // Promise.any: first success wins; the other branch's later timeout is absorbed (no unhandled rejection).
      const next = await Promise.any([
        page.locator("section#consent").waitFor({ state: "visible", timeout: 30000 }).then(() => "consent"),
        page.waitForURL(returnedToApp, { timeout: 30000 }).then(() => "returned"),
      ]).catch(() => { throw new Error("Timeout: neither consent nor return to app after sign-in"); });
      rec(id.role, "consent step", true, next === "consent" ? "approved now" : "previously approved (remembered by the issuer)");
      if (next === "consent") await page.locator("#approve").click();
      step = "await-return-to-app";
      await page.waitForURL(u => u.host === appHost && !CREDENTIAL_PAGES.has(u.pathname) && !u.pathname.startsWith("/signin-oidc"), { timeout: 30000 });
      rec(id.role, "completed OIDC login back on app host", true);
      step = "signed-in-checks";

      const api = (p, init = {}) => page.evaluate(async ([p, init]) => {
        const r = await fetch(p, { credentials: "same-origin", cache: "no-store", ...init });
        let body = null; try { body = await r.json(); } catch {}
        return { status: r.status, body };
      }, [p, init]);
      // 2. Session and cookies.
      const s = await api("/api/auth/session");
      rec(id.role, "session authenticated with access", s.status === 200 && s.body?.isAuthenticated === true && s.body?.accessAllowed === true);
      rec(id.role, `holds exactly ${JSON.stringify(EXACT_ROLES[role])} (least privilege)`, roleOk(s.body?.roles, id.role), `roles=${JSON.stringify(s.body?.roles ?? [])}`);
      rec(id.role, "CSRF token issued to the signed-in session", typeof s.body?.csrfToken === "string" && s.body.csrfToken.length > 10);
      for (const [check, ok] of cookieFindings(await context.cookies(APP), appHost)) rec(id.role, check, ok);
      const sessionOk = authenticatedTestSession(s, id);
      rec(id.role, "session belongs to the exact dedicated test identity", sessionOk);
      if (!sessionOk) throw new Error("dedicated session prerequisite failed");
      sessions[id.role] = s.body;
      const requireWriteToken = async () => {
        const current = await api("/api/auth/session");
        if (!writes || !writePermitted(current, id, results))
          throw new Error("test write prerequisite failed");
        return current.body.csrfToken;
      };
      // 3. Reload persistence of the session.
      await page.reload({ waitUntil: "networkidle" });
      rec(id.role, "session persists across reload", (await api("/api/auth/session")).body?.isAuthenticated === true);
      // 4. Role boundaries (reads). Never 500; allow -> 200; deny -> 401/403 (503 = closed by flag, noted).
      for (const p of ROLE_MATRIX[role].allow) { const r = await api(p);
        rec(id.role, `allowed ${p}`, r.status === 200, `got ${r.status}`); }
      for (const p of ROLE_MATRIX[role].deny) { const r = await api(p);
        rec(id.role, `denied ${p}`, [401, 403, 503].includes(r.status), `got ${r.status}`); }
      // 5. CSRF: an unsafe request without the token is refused and the session survives.
      const noToken = await api("/api/auth/logout", { method: "POST" });
      rec(id.role, "POST without CSRF token refused (400)", noToken.status === 400, `got ${noToken.status}`);
      rec(id.role, "session intact after refused CSRF request", (await api("/api/auth/session")).body?.isAuthenticated === true);
      // 6. Cross-origin read from the apex must not be granted (no CORS with credentials).
      const cross = await context.newPage();
      await cross.goto(APEX + "/", { waitUntil: "domcontentloaded" }).catch(() => {});
      const crossResult = await cross.evaluate(async app => {
        try { const r = await fetch(app + "/api/auth/session", { credentials: "include" }); return "readable:" + r.status; }
        catch { return "blocked"; } }, APP);
      rec(id.role, "cross-origin credentialed read blocked", crossResult === "blocked", crossResult);
      await cross.close();
      if (role === "advertiser") {
        const st = await api("/api/advertisers/registration-status");
        let state = advertiserState(st);
        rec(id.role, "registration status readable on the role-free lane (200/404)", state !== null, `got ${st.status}`);
        // Journey step 1 (writes only): register the labelled test business through the real API, once.
        if (writes && ["NOT_REGISTERED", "PENDING_REVIEW"].includes(state)) {
          // Replay the same request key on a pending fixture to bind the actual advertiserId.
          const token = await requireWriteToken();
          const reg = await api("/api/advertisers/register", { method: "POST",
            headers: { "content-type": "application/json", "X-CSRF-TOKEN": token },
            body: JSON.stringify(registrationBody(id.role, id.email)) });
          rec(id.role, "labelled test business registered via the real API (201/200)", [200, 201].includes(reg.status), `got ${reg.status}`);
          const after = await api("/api/advertisers/registration-status");
          state = advertiserState(after);
          rec(id.role, "registration is PENDING_REVIEW with consents recorded", state === "PENDING_REVIEW"
            && after.body?.processingConsent === true && after.body?.termsAccepted === true && after.body?.marketingOptIn === false, `state=${state}`);
          const receiptBound = [200, 201].includes(reg.status) && state === "PENDING_REVIEW" &&
            after.body?.receiptId === reg.body?.receiptId && UUID_RE.test(reg.body?.receiptId ?? "") &&
            UUID_RE.test(reg.body?.advertiserId ?? "") &&
            after.body.processingConsent === true && after.body.termsAccepted === true && after.body.marketingOptIn === false &&
            after.body.privacyNoticeVersion === ADVERTISER_PRIVACY_NOTICE && after.body.termsVersion === ADVERTISER_TERMS;
          rec(id.role, "bind exact test receipt and advertiser identity", receiptBound);
          if (!receiptBound) throw new Error("test registration receipt binding failed");
          pendingReceipts.set(reg.body.receiptId, { advertiserId: reg.body.advertiserId,
            subject: TEST_ADVERTISER_SUBJECTS[id.role], businessName: registrationBody(id.role, id.email).businessName });
        }
        draftKeys[id.role + "_state"] = state;
        const me = await api("/api/advertisers/me");
        if (state === "ACTIVE") {
          const business = ownBusinessId(me);
          rec(id.role, "approved membership resolves own VERIFIED business (200)", business !== null, `got ${me.status}`);
          draftKeys[id.role + "_business"] = business;
        } else {
          rec(id.role, "no business profile before approval (403)", me.status === 403, `got ${me.status}`);
          rec(id.role, "membership approved through operator review", "PENDING_APPROVAL", `state=${state}`);
        }
      }
      if (role === "creator") {
        const r = await api("/api/creators/registration");
        rec(id.role, "creator registration endpoint available (200 existing / 404 not registered; not creator registration completion)", [200, 404].includes(r.status), `got ${r.status}`);
      }
      if (role === "staff" && writes) {
        // Journey step 2: approve ONLY this run's labelled test receipts through the real operator review.
        const q = await api("/api/advertisers/operator-review");
        const rows = Array.isArray(q.body) ? q.body : [];
        let approved = 0;
        for (const receiptId of pendingReceipts.keys()) {
          const body = approvalFor(rows.find(r => r.receiptId === receiptId), pendingReceipts);
          if (!body) { rec(id.role, "test receipt found in the operator queue with exact consents", false, "receipt not matched"); continue; }
          const token = await requireWriteToken();
          const a = await api("/api/advertisers/operator-review", { method: "POST",
            headers: { "content-type": "application/json", "X-CSRF-TOKEN": token }, body: JSON.stringify(body) });
          rec(id.role, "operator approved a test advertiser membership (200)", a.status === 200, `got ${a.status}`);
          if (a.status === 200) approved++;
        }
        // Nothing pending (e.g. already ACTIVE from an earlier run) records nothing: it is neither a pass nor a skip.
        if (pendingReceipts.size > 0)
          rec(id.role, "approved exactly this run's test receipts", approved === pendingReceipts.size, `${approved}/${pendingReceipts.size}`);
      }
      if (role === "staff") {
        const r = await api("/api/internal/creative-readiness");
        // Report only boolean readiness switches (payment eligibility evidence), never identifiers.
        const flags = {}; const walk = (o, pre) => { for (const [k, v] of Object.entries(o ?? {})) {
          if (typeof v === "boolean") flags[pre + k] = v; else if (v && typeof v === "object" && !Array.isArray(v)) walk(v, pre + k + "."); } };
        walk(r.body, ""); rec(id.role, "readiness switches (booleans only)", r.status === 200, JSON.stringify(flags));
      }
      // 7. Opt-in write + reload persistence (advertisers only, idempotent fixture draft).
      if (role === "advertiser" && draftKeys[id.role + "_state"] !== "ACTIVE") {
        rec(id.role, "own campaign drafts", "PENDING_APPROVAL", "requires an ACTIVE approved membership");
      } else if (role === "advertiser") {
        const key = fixtureKey(id.email); draftKeys[id.role] = key;
        if (writes) {
          const token = await requireWriteToken();
          const w = await api("/api/advertisers/my-campaign-drafts", { method: "POST",
            headers: { "content-type": "application/json", "X-CSRF-TOKEN": token },
            body: JSON.stringify({ requestKey: key, name: FIXTURE_NAME, brief: FIXTURE_BRIEF }) });
          rec(id.role, "fixture draft write accepted (201 new / 200 idempotent)", [200, 201].includes(w.status), `got ${w.status}`);
          await page.reload({ waitUntil: "networkidle" });
        } else rec(id.role, "fixture draft write", "INTENTIONAL", "writes disabled for this run (read-only verification)");
        const list = await api("/api/advertisers/my-campaign-drafts");
        const listOk = list.status === 200 && Array.isArray(list.body);
        const ids = listOk ? list.body.map(d => d.campaignId) : null;
        draftKeys[id.role + "_list"] = ids;
        if (list.status === 503) rec(id.role, "own drafts readable", null, "UNAVAILABLE (503): drafts release off; not a pass");
        else rec(id.role, "own drafts readable (200, array)", listOk, `got ${list.status}`);
        if (writes && listOk) rec(id.role, "fixture draft persisted after reload", ids.includes(key));
      }
      // 8. Tenant boundary: B cannot see or claim A's fixture key.
      if (id.role === "advertiser_b" && draftKeys.advertiser_business && draftKeys.advertiser_b_business)
        rec(id.role, "A and B resolve to distinct businesses", draftKeys.advertiser_business !== draftKeys.advertiser_b_business);
      if (id.role === "advertiser_b" && draftKeys.advertiser) {
        if (!Array.isArray(draftKeys.advertiser_b_list) || !Array.isArray(draftKeys.advertiser_list))
          rec(id.role, "tenant isolation (lists)", null, "UNAVAILABLE: both advertisers need a 200 array list; not a pass");
        else rec(id.role, "cannot list advertiser A's fixture", !draftKeys.advertiser_b_list.includes(draftKeys.advertiser));
        if (writes) {
          const token = await requireWriteToken();
          const steal = await api("/api/advertisers/my-campaign-drafts", { method: "POST",
            headers: { "content-type": "application/json", "X-CSRF-TOKEN": token },
            body: JSON.stringify({ requestKey: draftKeys.advertiser, name: FIXTURE_NAME, brief: FIXTURE_BRIEF }) });
          rec(id.role, "cannot claim advertiser A's draft key (409, no data)", steal.status === 409 && !steal.body?.campaignId, `got ${steal.status}`);
        }
      }
      // 9. Logout with the token ends the session and clears the cookie.
      const token = (await api("/api/auth/session")).body?.csrfToken;
      await api("/api/auth/logout", { method: "POST", headers: { "X-CSRF-TOKEN": token }, redirect: "manual" });
      const after = await api("/api/auth/session");
      rec(id.role, "logout ends the session", after.body?.isAuthenticated === false);
      rec(id.role, "session cookie cleared after logout", !(await context.cookies(APP)).some(c => c.name === "__Host-Bliss-Session"));
      // 10. No silent re-login: starting sign-in again must ask for the password (login form), not jump to
      // consent from a browser-held IdP session. Nothing is typed.
      step = "relogin-after-logout";
      await page.goto(APP + LOGIN_PAGE[id.role], { waitUntil: "networkidle" });
      await page.locator('a[href^="/api/auth/login"]').first().click();
      await page.waitForURL(u => u.origin === APP && CREDENTIAL_PAGES.has(u.pathname), { timeout: 30000 });
      const askedAgain = await page.locator("form#login").waitFor({ state: "visible", timeout: 20000 }).then(() => true).catch(() => false);
      const consentShown = await page.locator("section#consent").isVisible().catch(() => false);
      rec(id.role, "no silent re-login after logout (password required again)", askedAgain && !consentShown,
        `form=${askedAgain} consent=${consentShown}`);
    } catch (e) {
      // Diagnostics: fixed step name, page path only (never the query), whitelisted app status text only.
      let where = "unknown", statusText = "UNAVAILABLE";
      try { where = new URL(page.url()).origin === APP ? new URL(page.url()).pathname : "off-app:" + new URL(page.url()).host; } catch {}
      try { statusText = loginStatusClass(await page.locator("#status").first().textContent({ timeout: 2000 })); } catch {}
      rec(id.role, "flow completed", false, `${failureCategory(e)} step=${step} path=${where} status=${JSON.stringify(statusText)}`);
    } finally { await context.close(); }
  }
  await browser.close();
  const summary = { at: new Date().toISOString(), writes, pass: results.filter(r => r.status === "PASS").length,
    fail: results.filter(r => r.status === "FAIL").length, skip: results.filter(r => r.status === "SKIP").length,
    intentional: results.filter(r => r.status === "INTENTIONAL").length,
    pendingApproval: results.filter(r => r.status === "PENDING_APPROVAL").length, results };
  await fs.writeFile(path.join(out, "signed-in-report.json"), JSON.stringify(summary, null, 2));
  console.log(`SUMMARY pass=${summary.pass} fail=${summary.fail} skip=${summary.skip} intentional=${summary.intentional} pending_approval=${summary.pendingApproval} writes=${writes}`);
  if (summary.pass === 0 && summary.fail === 0) console.log("NO IDENTITIES CONFIGURED — this run is not acceptance evidence.");
  // A skipped lane is never acceptance: the run must not finish green unless every lane was exercised.
  const verdict = acceptanceVerdict(summary);
  console.log(`VERDICT ${verdict}`);
  process.exitCode = verdict === "ACCEPTED" || verdict === "ACCEPTED_READ_ONLY" ? 0 : verdict === "FAILED" ? 1 : 3;
  console.log("SCOPE creator lane = role-free registration endpoint availability only; completed registration and verified creator capability " +
    "(bliss.creator + verified profile /api/creators/me) is NOT exercised and is not part of this verdict.");
}
// FAILED > lanes missing/unavailable > approval pending > read-only accepted > fully accepted.
function acceptanceVerdict(summary) {
  if (summary.fail > 0) return "FAILED";
  if (summary.skip > 0 || summary.pass === 0) return "NOT_ACCEPTANCE_LANES_MISSING";
  if ((summary.pendingApproval ?? 0) > 0) return "NOT_ACCEPTANCE_APPROVAL_PENDING";
  if ((summary.intentional ?? 0) > 0) return "ACCEPTED_READ_ONLY";
  return "ACCEPTED";
}
module.exports.acceptanceVerdict = acceptanceVerdict;
if (require.main === module) main().catch(e => { console.error("FATAL " + failureCategory(e)); process.exitCode = 1; });
