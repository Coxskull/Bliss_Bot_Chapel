// Offline proof that the hosted acceptance sweep passes a compliant deployment and fails closed
// on each regression it exists to catch. Local fixture servers only; no network, no credentials.
import { test } from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { runAcceptance, PUBLIC_PAGES, PUBLIC_ASSETS, ANON_DENIED_APIS, INTERNAL_CLOSED, STAFF_SHELLS } from "./app-domain-hosted-acceptance.mjs";

function fixture(appOrigin, faults = {}) {
  const html = '<!doctype html><html><body>shell</body></html>';
  const base = { "cache-control": "no-store", "content-security-policy": "default-src 'self'; frame-ancestors 'none'" };
  return (req, res) => {
    const url = new URL(req.url, "http://x");
    const send = (status, body = "", headers = {}) => {
      const h = { ...base, ...headers };
      if (faults.cors) { h["access-control-allow-origin"] = req.headers.origin ?? "*"; h["access-control-allow-credentials"] = "true"; }
      res.writeHead(status, h); res.end(req.method === "HEAD" ? undefined : body);
    };
    const p = url.pathname;
    if (p === "/health/live") return req.method === "POST" ? send(503, "{}") : send(200, "{\"status\":\"Healthy\"}");
    if (PUBLIC_PAGES.includes(p)) return faults.railwayRedirect && p === "/"
      ? send(303, "", { location: "https://bliss.up.railway.app/" }) : send(200, html, { "content-type": "text/html" });
    const asset = PUBLIC_ASSETS.find(([a]) => a === p);
    if (asset) return send(200, "x", { "content-type": p.endsWith(".css") ? "text/css" : p.endsWith(".js") ? "text/javascript" : "image/jpeg" });
    if (p === "/favicon.ico") return faults.faviconForeign ? send(302, "", { location: "https://evil.example.test/x" })
      : send(302, "", { location: "/api/auth/login?returnUrl=%2Ffavicon.ico" });
    if (p === "/preview-status") return send(200, JSON.stringify({ restrictedPreview: true, operational: faults.operational === true }));
    if (p === "/api/public/advertising-real-estate/catalog") { res.writeHead(200, { ...base, "access-control-allow-origin": "*",
      ...(faults.catalogCredentials ? { "access-control-allow-credentials": "true" } : {}) }); return res.end("{\"items\":[]}"); }
    if (p === "/api/auth/session") return send(200, JSON.stringify({ authenticationEnabled: true, isAuthenticated: false,
      accessAllowed: faults.anonAccess === true, canWrite: false, canReview: false, csrfToken: null }), { "content-type": "application/json" });
    if (p === "/api/auth/supabase-config") return send(200, JSON.stringify({ url: "https://idp.example.test",
      publishableKey: "sb_publishable_fixture", clientId: "fixture", ...(faults.secret ? { serviceRoleKey: "x" } : {}) }));
    if (p === "/api/auth/login") {
      const spoofed = faults.trustForwardedHost && req.headers["x-forwarded-host"];
      const host = spoofed ? `https://${spoofed}` : faults.railwayCallback ? "https://bliss.up.railway.app" : appOrigin;
      const q = new URLSearchParams({ client_id: "fixture", response_type: "code", redirect_uri: `${host}/signin-oidc`,
        code_challenge: "abc", code_challenge_method: "S256", state: "s", nonce: "n" });
      const attrs = `; path=/signin-oidc; secure; samesite=none; httponly${faults.domainCookie ? "; domain=.alphacreativecontent.com" : ""}`;
      const cookies = [`.AspNetCore.Correlation.opaqueStateHash=v${attrs}`];
      if (!faults.noNonce) cookies.push(`.AspNetCore.OpenIdConnect.Nonce.opaqueProtectedPayload=N${attrs}`);
      if (faults.noLocation) return send(302, "", { "set-cookie": cookies });
      const idp = faults.wrongIdp ? "https://other-idp.example.test" : "https://idp.example.test";
      return send(302, "", { location: `${idp}/authorize?${q}`, "set-cookie": cookies });
    }
    if (p === "/api/auth/logout" || p === "/api/advertisers/register") return send(faults.anonWrite ? 200 : 401, "");
    if (faults.feedGated && p.startsWith("/api/internal/")) return send(400, "");
    if (ANON_DENIED_APIS.includes(p)) return faults.anonData && p === "/api/advertisers/me"
      ? send(200, "{\"email\":\"x\"}") : send(401, "");
    if (p === "/.well-known/oauth-protected-resource/mcp") return send(200, JSON.stringify({
      resource: `${faults.mcpOnApp ? faults.appOrigin : appOrigin}/mcp`, authorization_servers: [faults.mcpOnApp ? faults.appOrigin : appOrigin] }));
    if (p === "/mcp") return send(405, "");
    if (INTERNAL_CLOSED.includes(p)) return faults.openOps && p === "/operations" ? send(200, html) : send(503, "{\"operational\":false}");
    if (STAFF_SHELLS.includes(p)) return send(503, "{}");
    if (req.method === "OPTIONS") return send(204, "");
    send(503, "{}");
  };
}

async function withServers(faults, fn) {
  const servers = [];
  const listen = handlerFactory => new Promise(resolve => {
    const s = http.createServer((req, res) => s.handler(req, res)); servers.push(s);
    s.listen(0, "127.0.0.1", () => { const origin = `http://127.0.0.1:${s.address().port}`; s.handler = handlerFactory(origin); resolve(origin); });
  });
  try {
    let appOrigin;
    const contained = (req, res) => {
      if (req.url === "/health/live") { res.writeHead(200); return res.end("{}"); }
      if (faults.leakPreAlias && req.url === "/") { res.writeHead(200, { "content-type": "text/html" }); return res.end("<html></html>"); }
      res.writeHead(400); res.end();
    };
    const app = await listen(origin => { appOrigin = origin; return faults.preAlias ? contained : fixture(origin, faults); });
    const railway = await listen(origin => faults.railwayHostGated
      ? (req, res) => { if (req.url === "/health/live") { res.writeHead(200); return res.end("{}"); } res.writeHead(400); res.end(); }
      : fixture(origin, { mcpOnApp: faults.mcpOnApp, appOrigin, feedGated: faults.feedGated }));
    const apex = await listen(() => (req, res) => { res.writeHead(200, { "content-type": "text/html" }); res.end("<html></html>"); });
    return await fn({ app, railway, apex, idpHost: "idp.example.test", phase: faults.preAlias ? "pre-alias" : "post-alias" });
  } finally { servers.forEach(s => s.close()); }
}

const run = faults => withServers(faults, target => runAcceptance(target, { log: () => {} }));
const failed = summary => summary.results.filter(r => r.status === "FAIL").map(r => r.id);

test("compliant deployment passes with zero failures", async () => {
  const s = await run({});
  assert.deepEqual(failed(s), []);
  assert.ok(s.pass > 100);
});

for (const [fault, expect] of [
  ["cors", /no CORS grant/], ["anonAccess", /session anonymous/], ["secret", /supabase-config no secret fields/],
  ["railwayCallback", /redirect_uri on app host/], ["trustForwardedHost", /login \(spoofed forwarding\) redirect_uri/],
  ["domainCookie", /host-only/], ["anonData", /anon \/api\/advertisers\/me denied/], ["anonWrite", /anon POST/],
  ["openOps", /internal \/operations closed/], ["railwayRedirect", /public \/ 200/],
  ["operational", /preview-status restricted/], ["catalogCredentials", /public catalog CORS/],
  ["railwayHostGated", /railway \/ 200 \(not host-gated\)/], ["feedGated", /railway feed .* auth-refused/],
  ["mcpOnApp", /MCP resource and authorization server on Railway origin/],
  ["wrongIdp", /exactly the configured IdP/], ["noLocation", /has a Location/], ["noNonce", /correlation and nonce cookies/],
  ["faviconForeign", /favicon served, absent, or redirected only/],
]) {
  test(`fails closed on ${fault}`, async () => {
    const ids = failed(await run({ [fault]: true }));
    assert.ok(ids.some(id => expect.test(id)), `expected a failure matching ${expect}, got ${JSON.stringify(ids)}`);
  });
}

test("pre-alias phase: full suite on the Railway host, contained app domain passes", async () => {
  const s = await run({ preAlias: true });
  assert.deepEqual(failed(s), []);
  assert.equal(s.phase, "pre-alias");
  assert.ok(s.results.some(r => /app domain \/ contained/.test(r.id) && r.status === "PASS"));
});

test("pre-alias phase fails if the app domain serves content before the alias is approved", async () => {
  const ids = failed(await run({ preAlias: true, leakPreAlias: true }));
  assert.ok(ids.some(id => /app domain \/ contained/.test(id)), JSON.stringify(ids));
});

test("post-alias phase fails on a still-contained app domain", async () => {
  const ids = await withServers({ preAlias: true }, target => runAcceptance({ ...target, phase: "post-alias" }, { log: () => {} }));
  assert.ok(failed(ids).some(id => /^public \/ 200/.test(id)));
});

test("report output never contains opaque cookie or redirect values", async () => {
  const lines = [];
  await withServers({ wrongIdp: true }, target => runAcceptance(target, { log: l => lines.push(l) }));
  const text = lines.join("\n");
  assert.ok(!/opaqueStateHash|opaqueProtectedPayload/.test(text), "cookie payload leaked");
  assert.ok(!/code_challenge=|state=s|nonce=n/.test(text), "redirect query leaked");
  assert.ok(/\.AspNetCore\.OpenIdConnect\.Nonce\.\*/.test(text));
});

test("Mission Control feed list matches controller source, and none is anonymous", async () => {
  const { readdirSync, readFileSync } = await import("node:fs");
  const { ANON_OPERATIONS_GETS, ANON_OPERATIONS_POSTS, sampleRoute } = await import("./app-domain-hosted-acceptance.mjs");
  const dir = new URL("../Bliss.Api/Controllers/", import.meta.url);
  const gets = [], posts = [];
  for (const f of readdirSync(dir).filter(n => n.endsWith(".cs"))) {
    const s = readFileSync(new URL(f, dir), "utf8");
    const route = s.match(/\[Route\("(api\/operations[^"]*)"\)\]\s*(?:\[[^\]]+\]\s*)*public\s+(?:sealed\s+)?class/);
    if (!route) continue;
    // Mission Control feeds: formerly [AllowAnonymous], now staff policies. None may be anonymous again.
    assert.ok(!/\[AllowAnonymous\]/.test(s), `${f}: no anonymous action may exist under /api/operations`);
    for (const m of s.matchAll(/\[HttpGet(?:\("([^"]*)"\))?\]\s*\[(?:AllowAnonymous|Authorize\(Policy = BlissAuthorization\.StaffReadPolicy\))\]/g))
      gets.push("/" + route[1] + (m[1] ? "/" + m[1] : ""));
    // The two formerly anonymous POSTs are pinned to the operator/admin write policy.
    for (const m of s.matchAll(/\[HttpPost\("(ask|adapt)"\)\]\s*\[(?:AllowAnonymous|Authorize\(Policy = BlissAuthorization\.WritePolicy\))\]/g))
      if (route[1] === "api/operations/blueprint") posts.push("/" + route[1] + "/" + m[1]);
  }
  assert.deepEqual([...ANON_OPERATIONS_GETS].sort(), gets.sort(), "every anonymous operations GET is probed");
  assert.deepEqual([...ANON_OPERATIONS_POSTS].sort(), posts.sort(), "every anonymous operations POST is probed");
  assert.equal(sampleRoute("/a/{id}/b/{*file}"), "/a/acceptance-probe/b/acceptance-probe");
});
