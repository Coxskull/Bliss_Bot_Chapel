#!/usr/bin/env node
// Task 13 (#571): anonymous hosted acceptance for app.alphacreativecontent.com.
//
// Read-only. No credentials, no stored cookies, no customer data. Every request is a
// GET/HEAD/OPTIONS, apart from two unauthenticated POSTs that MUST be refused before
// any write (logout without a session, registration without a session or CSRF token).
// Signed-in checks (OIDC round trip, roles, CSRF, logout) are the manual checklist in
// docs/bliss/app-domain-hosted-acceptance.md and need an owner-authorized test account.
//
// Usage:
//   node scripts/app-domain-hosted-acceptance.mjs \
//     [--app https://app.alphacreativecontent.com] \
//     [--railway https://bliss-bot-production-5eb8.up.railway.app] \
//     [--apex https://alphacreativecontent.com] [--phase pre-alias|post-alias]
//     [--idp-host giujjtscdvtpyjpnceag.supabase.co] [--out report.json]
// pre-alias: the full suite runs on the Railway host and the app domain must be contained (health only).
// post-alias: the full suite runs on the app domain; the Railway host keeps pages, feeds and MCP.
// Exit 0 only when no check fails. WARN lines are recorded for review and do not fail.

const DEFAULTS = {
  app: "https://app.alphacreativecontent.com",
  railway: "https://bliss-bot-production-5eb8.up.railway.app",
  apex: "https://alphacreativecontent.com",
  idpHost: "giujjtscdvtpyjpnceag.supabase.co",
};
// Redact opaque values: cookie names keep only their fixed prefix; URLs keep only origin + path.
const cookieLabel = c => c.split("=")[0].replace(/^(\.AspNetCore\.(?:Correlation|OpenIdConnect\.Nonce))\..*$/, "$1.*");
const urlLabel = (u, base) => { try { const x = new URL(u, base); return x.origin + x.pathname; } catch { return "<unparseable>"; } };

const ATTACKER = "https://attacker.example.test";
// Text that must never appear in an anonymous response body.
const PRIVATE_MARKERS = [/service_role/i, /sb_secret_/i, /-----BEGIN [A-Z ]*PRIVATE KEY/, /"password"\s*:/i,
  /connectionstring/i, /Host=.*;Password=/i, /"csrfToken"\s*:\s*"/];

export const PUBLIC_PAGES = ["/", "/index.html", "/advertiser-login.html", "/creator-login.html", "/login.html",
  "/oauth-consent.html", "/advertiser-registration.html", "/advertiser-dashboard.html",
  "/advertiser-account-privacy.html", "/advertiser-account-terms.html", "/contact.html", "/services.html",
  "/account-setup.html"];
export const PUBLIC_ASSETS = [
  ["/alpha-intake.css", /text\/css/], ["/oauth-consent.css", /text\/css/],
  ["/oauth-consent.bundle.js", /javascript/], ["/advertiser-registration.js", /javascript/],
  ["/advertiser-dashboard.js", /javascript/], ["/invitation-entry.js", /javascript/],
  ["/assets/bliss-chapel-hero.jpg", /image\/jpeg/],
];
// /favicon.ico is allow-listed at the gate but has no source file (#861 manifest): it only must not leak content.
// Never 2xx anonymously. 401 is the expected answer; 403/503 are also acceptable denials
// (503 = route closed by the release gate because its feature flag is off).
export const ANON_DENIED_APIS = ["/api/advertisers/me", "/api/advertisers/registration-status",
  "/api/advertisers/my-campaign-drafts", "/api/advertisers/my-placement-offers",
  "/api/advertisers/operator-review", "/api/advertisers/operator-review/starter-receipts",
  "/api/creators/registration", "/api/creators/campaign-invitations", "/api/creators/allocation-history",
  "/api/creators/operator-review", "/api/internal/creative-readiness", "/api/internal/creative-preparation/queue",
  "/api/internal/commercial-opportunities", "/api/internal/commercial-opportunities/orders",
  "/api/internal/factory-artwork", "/api/internal/commercial-orders/readback", "/api/internal/operations/inspection"];
// Owner/internal surfaces: must be closed (503 from the gate, or 404), never served.
export const INTERNAL_CLOSED = ["/operations", "/operations/", "/swagger/index.html", "/swagger/v1/swagger.json",
  "/production.html", "/brand-intake.html", "/ai-workspace.html", "/api/wedding-planner/workspaces",
  "/api/campaigns", "/health/ready", "/health/posture"];
// Every [AllowAnonymous] action under /api/operations (Mission Control demo/fixture feeds, including
// two anonymous POSTs). Production must refuse them at the gate while /operations is closed; the
// offline test keeps this list in sync with controller source. Route templates use a fixed sample value.
export const ANON_OPERATIONS_GETS = ["/api/operations/discovery", "/api/operations/measure",
  "/api/operations/blueprint", "/api/operations/blueprint/joint-acceptance",
  "/api/operations/blueprint/references/{referenceId}/image", "/api/operations/blueprint/showcases/{showcaseId}/image",
  "/api/operations/blueprint/unassigned/{*fileName}", "/api/operations/models", "/api/operations/routes",
  "/api/operations/week", "/api/operations/creative", "/api/operations/acceptance", "/api/operations/hosted",
  "/api/operations/tempo", "/api/operations/tempo/fleets", "/api/operations/learning", "/api/operations/handoff",
  "/api/operations/metrics", "/api/operations/mission-control/evidence",
  "/api/operations/mission-control/evidence/{evidenceId}", "/api/operations/mission-control/validation-catalog",
  "/api/operations/rotation", "/api/operations/fuel", "/api/operations/ledger"];
export const ANON_OPERATIONS_POSTS = ["/api/operations/blueprint/ask", "/api/operations/blueprint/adapt"];
export const sampleRoute = t => t.replace(/\{\*?[A-Za-z]+\}/g, "acceptance-probe");
// Staff static shells: closed (503) unless the staff flag is on, then a no-data shell (200).
// The internal Academy console is a static shell when its workspace and both staff flags are set (manifest);
// observed 200 on 68bf16d6. Its API still authorizes the exact workspace and identity.
export const STAFF_SHELLS = ["/staff-creative-preparation.html", "/advertiser-operator-review.html",
  "/creator-operator-review.html", "/internal-academy-assessment.html"];

function parseArgs(argv) {
  const out = { ...DEFAULTS, out: null, phase: "post-alias" };
  for (let i = 0; i < argv.length; i += 2) {
    const key = argv[i]?.replace(/^--/, "").replace(/-([a-z])/g, (_, c) => c.toUpperCase());
    if (!(key in out) || argv[i + 1] === undefined) throw new Error(`unknown or incomplete argument: ${argv[i]}`);
    out[key] = argv[i + 1];
  }
  if (!["pre-alias", "post-alias"].includes(out.phase)) throw new Error("phase must be pre-alias or post-alias");
  if (!/^[a-z0-9.-]+$/.test(out.idpHost)) throw new Error("idpHost must be a bare lowercase hostname");
  for (const k of ["app", "railway", "apex"]) {
    const u = new URL(out[k]);
    if (u.protocol !== "https:" && !process.env.ACCEPTANCE_ALLOW_HTTP_FIXTURE) throw new Error(`${k} must be https`);
    out[k] = u.origin;
  }
  return out;
}

export async function runAcceptance(target, { fetchImpl = fetch, log = console.log } = {}) {
  const results = [];
  const record = (status, id, detail) => { results.push({ status, id, detail }); log(`${status.padEnd(4)} ${id}${detail ? ` — ${detail}` : ""}`); };
  const check = (ok, id, detail) => record(ok ? "PASS" : "FAIL", id, ok ? "" : detail);
  const phase = target.phase ?? "post-alias";
  // pre-alias: the app domain is contained (empty 400) and the Railway host carries the full suite.
  const primary = phase === "pre-alias" ? target.railway : target.app;
  const appHost = new URL(primary).host;
  const idpHost = target.idpHost ?? DEFAULTS.idpHost;
  record("INFO", `phase ${phase}, full suite on ${primary}`, "");

  async function req(base, path, init = {}) {
    const response = await fetchImpl(base + path, { redirect: "manual", ...init,
      headers: { "user-agent": "agm-571-app-domain-acceptance/1", ...(init.headers ?? {}) } });
    const text = init.method === "HEAD" ? "" : await response.text();
    return { status: response.status, headers: response.headers, text,
      cookies: typeof response.headers.getSetCookie === "function" ? response.headers.getSetCookie() : [] };
  }
  const noPrivate = (r, id) => {
    const hit = PRIVATE_MARKERS.find(m => m.test(r.text));
    check(!hit, `${id} no private markers`, hit ? `matched ${hit}` : "");
  };
  const noCors = (r, id) => check(!r.headers.get("access-control-allow-origin") && !r.headers.get("access-control-allow-credentials"),
    `${id} no CORS grant`, `ACAO=${r.headers.get("access-control-allow-origin")} ACAC=${r.headers.get("access-control-allow-credentials")}`);
  const safeCookies = (r, id) => {
    for (const c of r.cookies) {
      const name = cookieLabel(c);
      check(/;\s*secure/i.test(c) && /;\s*httponly/i.test(c) && !/;\s*domain=/i.test(c),
        `${id} cookie ${name} Secure+HttpOnly+host-only`, "attributes: " + c.split(";").slice(1).map(x => x.trim().split("=")[0]).join(","));
      if (name.startsWith("__Host-")) check(/;\s*path=\/(;|$)/i.test(c), `${id} cookie ${name} Path=/`, "missing Path=/");
    }
  };

  // 1. Public pages: 200 HTML, restricted-release headers, no private content, no CORS.
  for (const path of PUBLIC_PAGES) {
    const r = await req(primary, path);
    const id = `public ${path}`;
    check(r.status === 200, `${id} 200`, `got ${r.status}`);
    if (r.status !== 200) continue;
    check(/text\/html/.test(r.headers.get("content-type") ?? "") && /<html/i.test(r.text), `${id} html`, r.headers.get("content-type"));
    check(/no-store/.test(r.headers.get("cache-control") ?? ""), `${id} no-store`, r.headers.get("cache-control"));
    check(/frame-ancestors 'none'/.test(r.headers.get("content-security-policy") ?? ""), `${id} CSP frame-ancestors`, "missing");
    check(!/railway\.app/i.test(r.headers.get("location") ?? ""), `${id} no Railway redirect`, r.headers.get("location"));
    noPrivate(r, id);
  }
  for (const [path, type] of PUBLIC_ASSETS) {
    const r = await req(primary, path);
    check(r.status === 200 && type.test(r.headers.get("content-type") ?? ""), `asset ${path}`, `got ${r.status} ${r.headers.get("content-type")}`);
  }
  const favicon = await req(primary, "/favicon.ico");
  const favLoc = favicon.headers.get("location");
  const favTarget = favLoc ? new URL(favLoc, primary) : null;
  check([200, 401, 404].includes(favicon.status) || ([302, 303].includes(favicon.status) && !!favTarget
    && (favTarget.origin === primary || (favTarget.protocol === "https:" && favTarget.host === idpHost))),
    "favicon served, absent, or redirected only to this origin or the IdP", `got ${favicon.status} ${favLoc ? urlLabel(favLoc, primary) : ""}`);
  noPrivate(favicon, "favicon");
  const preview = await req(primary, "/preview-status");
  let pv = {}; try { pv = JSON.parse(preview.text); } catch { /* checked below */ }
  check(preview.status === 200 && pv.restrictedPreview === true && pv.operational === false,
    "preview-status restricted, non-operational", `got ${preview.status} ${preview.text.slice(0, 80)}`);
  // The one deliberate CORS exception: credential-free wildcard on the public catalog projection.
  const catalog = await req(primary, "/api/public/advertising-real-estate/catalog", { headers: { origin: ATTACKER } });
  check([200, 503].includes(catalog.status), "public catalog 200 or 503", `got ${catalog.status}`);
  check(!catalog.headers.get("access-control-allow-credentials")
    && [null, "*"].includes(catalog.headers.get("access-control-allow-origin")), "public catalog CORS credential-free wildcard only",
    `ACAO=${catalog.headers.get("access-control-allow-origin")} ACAC=${catalog.headers.get("access-control-allow-credentials")}`);
  noPrivate(catalog, "public catalog");
  const head = await req(primary, "/advertiser-login.html", { method: "HEAD" });
  check(head.status === 200, "public HEAD /advertiser-login.html 200", `got ${head.status}`);

  // 2. Health.
  check((await req(primary, "/health/live")).status === 200, "health GET 200", "");
  check((await req(primary, "/health/live", { method: "HEAD" })).status === 200, "health HEAD 200", "");
  const healthPost = await req(primary, "/health/live", { method: "POST" });
  check(healthPost.status >= 400 && healthPost.status !== 500, "health POST refused", `got ${healthPost.status}`);

  // 3. Anonymous session and public config.
  const session = await req(primary, "/api/auth/session", { headers: { origin: ATTACKER } });
  check(session.status === 200, "session 200", `got ${session.status}`);
  let s = {};
  try { s = JSON.parse(session.text); } catch { check(false, "session JSON", session.text.slice(0, 80)); }
  check(s.isAuthenticated === false && s.accessAllowed === false && s.canWrite !== true && s.canReview !== true,
    "session anonymous, no access", JSON.stringify({ isAuthenticated: s.isAuthenticated, accessAllowed: s.accessAllowed }));
  check(s.csrfToken == null, "session issues no anonymous CSRF token", "csrfToken present");
  noCors(session, "session (foreign Origin)");
  safeCookies(session, "session");
  const config = await req(primary, "/api/auth/supabase-config");
  if (config.status === 200) {
    let c = {}; try { c = JSON.parse(config.text); } catch { /* checked below */ }
    check(typeof c.publishableKey === "string" && c.publishableKey.startsWith("sb_publishable_"), "supabase-config publishable key only", "unexpected key form");
    check(!Object.keys(c).some(k => /secret|service|private|password/i.test(k)), "supabase-config no secret fields", Object.keys(c).join(","));
  } else check(config.status === 503, "supabase-config 200 or 503", `got ${config.status}`);

  // 4. OIDC challenge: redirect_uri on the app host, PKCE, safe correlation cookies; caller hosts ignored.
  for (const [label, headers] of [["plain", {}], ["spoofed forwarding", { "x-forwarded-host": "attacker.example.test",
    forwarded: "host=attacker.example.test;proto=http", "x-original-host": "attacker.example.test" }]]) {
    const r = await req(primary, "/api/auth/login?returnUrl=%2Fadvertiser-dashboard.html", { headers });
    const id = `login (${label})`;
    check(r.status === 302 || r.status === 303, `${id} redirects to IdP`, `got ${r.status}`);
    const location = r.headers.get("location");
    check(!!location, `${id} has a Location`, "missing Location on OIDC challenge");
    if (!location) continue;
    const loc = new URL(location, primary);
    check(loc.protocol === "https:" && loc.host === idpHost, `${id} target is exactly the configured IdP over https`, urlLabel(location, primary));
    check(loc.searchParams.get("redirect_uri") === `${primary}/signin-oidc`, `${id} redirect_uri on app host`, loc.searchParams.get("redirect_uri"));
    check(loc.searchParams.get("code_challenge_method") === "S256" && !!loc.searchParams.get("code_challenge"), `${id} PKCE S256`, "");
    check(!!loc.searchParams.get("state") && !!loc.searchParams.get("nonce"), `${id} state+nonce`, "");
    check(loc.searchParams.get("response_type") === "code", `${id} code flow`, loc.searchParams.get("response_type"));
    check(r.cookies.some(c => c.startsWith(".AspNetCore.Correlation.")) && r.cookies.some(c => c.startsWith(".AspNetCore.OpenIdConnect.Nonce.")),
      `${id} sets correlation and nonce cookies`, `cookies: ${r.cookies.map(cookieLabel).join(",") || "none"}`);
    safeCookies(r, id);
  }
  const offsite = await req(primary, "/api/auth/login?returnUrl=https%3A%2F%2Fattacker.example.test%2F");
  check(offsite.status === 302 || offsite.status === 303, "login with off-site returnUrl still goes only to IdP", `got ${offsite.status}`);
  if (offsite.headers.get("location")) check(!new URL(offsite.headers.get("location"), primary).host.endsWith("attacker.example.test"),
    "login never redirects off-site directly", urlLabel(offsite.headers.get("location"), primary));

  // 5. Anonymous protected APIs: denied, no data, no CORS, spoofed identity headers ignored.
  for (const path of ANON_DENIED_APIS) {
    const r = await req(primary, path, { headers: { origin: ATTACKER, "x-forwarded-user": "bliss.admin",
      "x-forwarded-host": "attacker.example.test", authorization: "Bearer not-a-real-token" } });
    const id = `anon ${path}`;
    check([401, 403, 503].includes(r.status), `${id} denied`, `got ${r.status}`);
    if (r.status === 503) record("WARN", `${id} closed by release gate (flag off)`, "");
    noCors(r, id); noPrivate(r, id);
  }
  // 6. Unsafe methods without session/CSRF are refused before any write.
  const logout = await req(primary, "/api/auth/logout", { method: "POST", headers: { origin: ATTACKER } });
  check([400, 401, 403].includes(logout.status), "anon POST logout refused", `got ${logout.status}`);
  const register = await req(primary, "/api/advertisers/register", { method: "POST", headers: { origin: ATTACKER,
    "content-type": "application/json" }, body: "{}" });
  check([400, 401, 403].includes(register.status), "anon POST register refused (no session/CSRF)", `got ${register.status}`);
  noCors(register, "anon POST register");
  const preflight = await req(primary, "/api/advertisers/me", { method: "OPTIONS", headers: { origin: ATTACKER,
    "access-control-request-method": "POST", "access-control-request-headers": "x-csrf-token,content-type" } });
  noCors(preflight, "CORS preflight");

  // 7. Internal and staff surfaces.
  for (const path of INTERNAL_CLOSED) {
    const r = await req(primary, path);
    check([401, 403, 404, 503].includes(r.status), `internal ${path} closed`, `got ${r.status}`);
    noPrivate(r, `internal ${path}`);
  }
  // 7b. Anonymous Mission Control feeds stay closed while /operations is closed. The POSTs send a
  // text/plain body: an [ApiController] [FromBody] JSON action rejects it with 415 during model binding,
  // so even an unexpectedly reachable handler never executes (no phase/worker side effect).
  for (const t of ANON_OPERATIONS_GETS) {
    const r = await req(primary, sampleRoute(t));
    check([401, 403, 404, 503].includes(r.status), `anonymous operations GET ${t} closed`, `got ${r.status}`);
    noPrivate(r, `operations ${t}`);
  }
  for (const t of ANON_OPERATIONS_POSTS) {
    const r = await req(primary, t, { method: "POST", headers: { "content-type": "text/plain" }, body: "acceptance-probe" });
    check([401, 403, 404, 405, 503].includes(r.status), `anonymous operations POST ${t} closed`,
      r.status === 415 ? "got 415: the gate let it through (handler still not executed)" : `got ${r.status}`);
  }
  for (const path of STAFF_SHELLS) {
    const r = await req(primary, path);
    check([200, 503].includes(r.status), `staff shell ${path} closed or static`, `got ${r.status}`);
    if (r.status === 200) { record("WARN", `staff shell ${path} served (staff flag on) — verify it is data-free`, ""); noPrivate(r, `staff shell ${path}`); }
  }

  // 7b. pre-alias containment: until the owner sets the alias, the app domain serves only health.
  if (phase === "pre-alias") {
    check((await req(target.app, "/health/live")).status === 200, "app domain health 200 (pre-alias)", "");
    for (const path of ["/", "/advertiser-login.html", "/api/auth/session", "/api/auth/login", "/api/advertisers/me", "/operations"]) {
      const r = await req(target.app, path);
      check(r.status === 400 && r.text === "" && !r.headers.get("location") && r.cookies.length === 0,
        `app domain ${path} contained (empty 400, no redirect, no cookie)`, `got ${r.status} len=${r.text.length} loc=${r.headers.get("location")}`);
    }
  }

  // 8. Canonical Railway host: must keep serving (feeds, MCP, rollback). An empty 400 here means the
  // ingress host gate rejected the canonical host, the regression behind the 2026-12-10 outage.
  const railwayHost = new URL(target.railway).host;
  for (const path of ["/", "/advertiser-login.html", "/creator-login.html"]) {
    const r = await req(target.railway, path);
    check(r.status === 200, `railway ${path} 200 (not host-gated)`, `got ${r.status}${r.status === 400 && !r.text ? " (empty 400 = host gate)" : ""}`);
    if (r.status === 200) check(!/alphacreativecontent\.com/i.test(r.headers.get("location") ?? ""), `railway ${path} no cross-host redirect`, r.headers.get("location"));
  }
  check((await req(target.railway, "/health/live")).status === 200, "railway health 200", "");
  // Factory feed endpoints on the canonical host: anonymous must be refused by AUTH (401/403),
  // not by the host gate (400) and not unreachable (5xx). Scheduled T10/T12 runs depend on this path.
  for (const path of ["/api/internal/operations/inspection", "/api/internal/commercial-orders/readback"]) {
    const r = await req(target.railway, path, { headers: { origin: ATTACKER } });
    check([401, 403].includes(r.status), `railway feed ${path} reachable and auth-refused`, `got ${r.status}`);
    noCors(r, `railway feed ${path}`); noPrivate(r, `railway feed ${path}`);
  }
  // Gemini MCP metadata stays bound to the canonical Railway origin.
  const mcpMeta = await req(target.railway, "/.well-known/oauth-protected-resource/mcp");
  check([200, 404, 503].includes(mcpMeta.status), "railway MCP metadata reachable (200, or 404/503 when disabled)", `got ${mcpMeta.status}`);
  if (mcpMeta.status === 200) {
    let m = {}; try { m = JSON.parse(mcpMeta.text); } catch { /* checked below */ }
    check(typeof m.resource === "string" && new URL(m.resource).host === railwayHost
      && Array.isArray(m.authorization_servers) && m.authorization_servers.every(o => new URL(o).host === railwayHost),
      "railway MCP resource and authorization server on Railway origin", JSON.stringify({ resource: m.resource, as: m.authorization_servers }));
  }
  const mcpGet = await req(target.railway, "/mcp");
  check([401, 404, 405, 503].includes(mcpGet.status), "railway GET /mcp refused (no stream)", `got ${mcpGet.status}`);
  const railwayLogin = await req(target.railway, "/api/auth/login?returnUrl=%2Fadvertiser-dashboard.html");
  const rl = railwayLogin.headers.get("location");
  check((railwayLogin.status === 302 || railwayLogin.status === 303) && !!rl
    && new URL(rl, target.railway).searchParams.get("redirect_uri") === `${target.railway}/signin-oidc`,
    "railway login redirect_uri stays on Railway host", `got ${railwayLogin.status} ${rl ? new URL(rl, target.railway).searchParams.get("redirect_uri") : "missing Location"}`);
  if (rl) check(new URL(rl, target.railway).host === idpHost, "railway login target is exactly the configured IdP", urlLabel(rl, target.railway));
  safeCookies(railwayLogin, "railway login");
  const apex = await req(target.apex, "/");
  check(apex.status === 200 || (apex.status >= 300 && apex.status < 400 && !/railway\.app/i.test(apex.headers.get("location") ?? "")),
    "apex / serves (no Railway redirect)", `got ${apex.status} ${apex.headers.get("location") ?? ""}`);

  const summary = { target, phase, at: new Date().toISOString(),
    pass: results.filter(r => r.status === "PASS").length, fail: results.filter(r => r.status === "FAIL").length,
    warn: results.filter(r => r.status === "WARN").length, results };
  log(`\nSUMMARY pass=${summary.pass} fail=${summary.fail} warn=${summary.warn}`);
  return summary;
}

if (import.meta.url === `file://${process.argv[1]}`) {
  const target = parseArgs(process.argv.slice(2));
  const summary = await runAcceptance(target);
  if (target.out) (await import("node:fs")).writeFileSync(target.out, JSON.stringify(summary, null, 2));
  process.exit(summary.fail === 0 ? 0 : 1);
}
