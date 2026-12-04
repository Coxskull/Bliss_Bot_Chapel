// Offline contract for the report-only Creator Scout readback. Fictional rows and locally generated keys only.
import test from "node:test";
import assert from "node:assert/strict";
import { verifyWorkloadToken, AUDIENCE, ISSUER } from "../supabase/functions/alpha-creator-scout-readback/workload.mjs";
import { buildCreatorScoutReport, marketCode, sha256 } from "../supabase/functions/alpha-creator-scout-readback/projection.mjs";
import { createScoutHandler } from "../supabase/functions/alpha-creator-scout-readback/http-handler.mjs";

const WORKFLOW = "Alpha-Galaxy/alpha-shipping-yard-test/.github/workflows/creator-scout-report.yml@refs/heads/main";
const NOW = 1796400000;
const b64u = bytes => Buffer.from(bytes).toString("base64url");
const pair = await crypto.subtle.generateKey({ name: "RSASSA-PKCS1-v1_5", modulusLength: 2048,
  publicExponent: new Uint8Array([1, 0, 1]), hash: "SHA-256" }, true, ["sign", "verify"]);
const other = await crypto.subtle.generateKey({ name: "RSASSA-PKCS1-v1_5", modulusLength: 2048,
  publicExponent: new Uint8Array([1, 0, 1]), hash: "SHA-256" }, true, ["sign", "verify"]);
const jwk = { ...(await crypto.subtle.exportKey("jwk", pair.publicKey)), kid: "k1", use: "sig", alg: "RS256" };
const KEYS = [jwk];
const baseClaims = () => ({ iss: ISSUER, aud: AUDIENCE, repository: "Alpha-Galaxy/alpha-shipping-yard-test",
  repository_id: "1425746248", repository_owner_id: "331360402", ref: "refs/heads/main", ref_type: "branch",
  workflow_ref: WORKFLOW, event_name: "workflow_dispatch", sub: "repo:Alpha-Galaxy/alpha-shipping-yard-test:ref:refs/heads/main",
  actor_id: "119336582", iat: NOW - 5, nbf: NOW - 5, exp: NOW + 295, sha: "a".repeat(40), run_id: "4733", run_attempt: "1",
  jti: "fixture-jti-0001" });
async function token(claims = baseClaims(), { key = pair.privateKey, header = { alg: "RS256", kid: "k1", typ: "JWT" } } = {}) {
  const h = b64u(JSON.stringify(header)), p = b64u(JSON.stringify(claims));
  const sig = await crypto.subtle.sign("RSASSA-PKCS1-v1_5", key, new TextEncoder().encode(h + "." + p));
  return h + "." + p + "." + b64u(new Uint8Array(sig));
}
const verify = (t, extra = {}) => verifyWorkloadToken({ token: t, keys: KEYS, workflow: WORKFLOW, nowSeconds: NOW, ...extra });

test("workload identity: only the exact pinned GitHub workflow token is accepted", async () => {
  assert.ok(await verify(await token()));
  const mutate = async patch => verify(await token({ ...baseClaims(), ...patch }));
  for (const patch of [{ aud: "alpha-aiag://bliss/gemini-engineering/v1" }, { iss: "https://evil.example" },
    { repository: "x/y" }, { repository_id: "1" }, { repository_owner_id: "1" }, { ref: "refs/heads/dev" },
    { ref_type: "tag" }, { workflow_ref: WORKFLOW.replace("creator-scout-report", "other") }, { event_name: "pull_request" },
    { event_name: "schedule" }, { sub: "repo:x/y:ref:refs/heads/main" }, { actor_id: "1" }, { exp: NOW - 1 },
    { iat: NOW - 700 }, { exp: NOW + 900, iat: NOW - 5 }, { nbf: NOW + 120 }, { sha: "short" }, { run_id: "0" }, { jti: "x" }])
    assert.equal(await mutate(patch), null, JSON.stringify(patch));
  assert.equal(await verify(await token(baseClaims(), { key: other.privateKey })), null, "wrong signing key");
  assert.equal(await verify(await token(baseClaims(), { header: { alg: "none", kid: "k1" } })), null, "alg none");
  assert.equal(await verify(await token(baseClaims(), { header: { alg: "RS256", kid: "k2" } })), null, "unknown kid");
  const t = await token(); const [h, p, s] = t.split(".");
  assert.equal(await verify(h + "." + b64u(JSON.stringify({ ...baseClaims(), actor_id: "284761460" })) + "." + s), null, "tampered body");
  assert.equal(await verify(t, { workflow: "Alpha-Galaxy/alpha-shipping-yard-test/.github/workflows/alpha-bridge-251.yml@refs/heads/main" }), null);
  assert.equal(await verify(t, { keys: [] }), null);
  assert.equal(await verify("not.a.jwt"), null);
});

const row = (id, patch = {}) => ({ id, kind: "creator", market: "Manila, Philippines", created_at: "2026-11-20T08:15:00Z",
  processing_acknowledged: true, adult_confirmed: true, notice_version: "AGM-FULL-SPECTRUM-BUDGET-2026-11-08-V1",
  intake_status: "NOT_YET_VERIFIED", full_name: "Fixture Person", email: "fixture@example.test", website: "https://example.test/x", ...patch });
const A = "11111111-1111-4111-8111-111111111111", B = "22222222-2222-4222-8222-222222222222";

test("projection: consented creators only, no contact or free text, opaque stable ids, exact digests", async () => {
  const r = await buildCreatorScoutReport([row(A), row(B, { market: "Medellín", intake_status: "UNDER_REVIEW", created_at: "2026-11-22T01:00:00Z" })], "2026-12-04T14:00:00.000Z");
  assert.equal(r.count, 2); assert.equal(r.heldWithoutConsent, 0);
  const text = JSON.stringify(r);
  for (const secret of ["Fixture Person", "fixture@example.test", "example.test", A, B, "Philippines", "Medellín"])
    assert.ok(!text.includes(secret), "leaked " + secret);
  assert.deepEqual(r.items.map(x => [x.market, x.receivedDate, x.reviewState]), [["MEDELLIN", "2026-11-22", "UNDER_REVIEW"], ["MANILA", "2026-11-20", "UNREVIEWED"]]);
  assert.equal(r.items[1].scoutId, (await sha256("alpha-creator-scout/v1\n" + A)).slice(0, 32));
  for (const item of r.items) { const { evidenceSha256, ...rest } = item; assert.equal(evidenceSha256, await sha256(JSON.stringify(rest))); }
  const { reportSha256, ...body } = r; assert.equal(reportSha256, await sha256(JSON.stringify(body)));
  assert.equal(r.contactAuthorized, false); assert.equal(r.invitationAuthorized, false);
  // Same rows, same report (deterministic apart from generatedAt).
  assert.deepEqual((await buildCreatorScoutReport([row(B, { market: "Medellín", intake_status: "UNDER_REVIEW", created_at: "2026-11-22T01:00:00Z" }), row(A)], r.generatedAt)).items, r.items);
});

test("projection: unconsented rows are counted but never itemized; malformed rows fail closed", async () => {
  const r = await buildCreatorScoutReport([row(A, { notice_version: "UNKNOWN" }), row(B)], "2026-12-04T14:00:00.000Z");
  assert.equal(r.count, 1); assert.equal(r.heldWithoutConsent, 1);
  for (const bad of [[row(A, { kind: "advertiser" })], [row(A), row(A)], [row("not-a-uuid")], [row(A, { created_at: "x" })],
    [row(A, { intake_status: "DELETED" })], Array.from({ length: 201 }, (_, i) => row(`00000000-0000-4000-8000-${String(i).padStart(12, "0")}`))])
    await assert.rejects(buildCreatorScoutReport(bad, "t"));
  assert.equal(marketCode("Kuala Lumpur"), "KUALA_LUMPUR"); assert.equal(marketCode("Santo Domingo, DR"), "SANTO_DOMINGO");
  assert.equal(marketCode("Manila and Jakarta"), "OTHER"); assert.equal(marketCode("Tokyo"), "OTHER"); assert.equal(marketCode(null), "OTHER");
});

function handler({ env = {}, rows = [row(A)], dbError = null, seen = {} } = {}) {
  const getEnv = n => ({ ALPHA_CREATOR_SCOUT_READBACK_ENABLED: "true", SUPABASE_URL: "https://fixture.supabase.co",
    SUPABASE_SERVICE_ROLE_KEY: "service", ALPHA_CREATOR_SCOUT_WORKFLOW_REF: WORKFLOW, ...env })[n];
  const createClient = () => ({ from(table) { seen.table = table; const q = {
    select(cols) { seen.cols = cols; return q; }, eq(c, v) { seen.eq = [c, v]; return q; },
    order() { return q; }, limit(n) { seen.limit = n; return Promise.resolve({ data: rows, error: dbError }); } }; return q; } });
  return createScoutHandler({ getEnv, createClient, fetchJwks: async () => ({ keys: KEYS }), now: () => new Date(NOW * 1000) });
}
const call = (h, init = {}, path = "") => h(new Request("https://fixture.supabase.co/functions/v1/alpha-creator-scout-readback" + path, init));

test("http: disabled, wrong method/query/browser context and missing or bad identity are refused before any read", async () => {
  const seen = {};
  assert.equal((await call(handler({ env: { ALPHA_CREATOR_SCOUT_READBACK_ENABLED: "false" }, seen }))).status, 503);
  const t = await token();
  assert.equal((await call(handler({ seen }), { method: "POST", headers: { Authorization: "Bearer " + t } })).status, 405);
  assert.equal((await call(handler({ seen }), { headers: { Authorization: "Bearer " + t } }, "?limit=1")).status, 405);
  assert.equal((await call(handler({ seen }), { headers: { Authorization: "Bearer " + t, Origin: "https://x.test" } })).status, 403);
  assert.equal((await call(handler({ seen }), { headers: { Authorization: "Bearer " + t, Cookie: "a=b" } })).status, 403);
  assert.equal((await call(handler({ seen }))).status, 401);
  assert.equal((await call(handler({ seen }), { headers: { Authorization: "Bearer " + await token({ ...baseClaims(), aud: "x" }) } })).status, 401);
  assert.equal((await call(handler({ env: { ALPHA_CREATOR_SCOUT_WORKFLOW_REF: "" }, seen }), { headers: { Authorization: "Bearer " + t } })).status, 503);
  assert.equal(seen.table, undefined, "no database read before authorization");
});

test("http: exact token reads only non-contact creator columns and returns the report; read errors fail closed", async () => {
  const seen = {}, t = await token();
  const res = await call(handler({ seen }), { headers: { Authorization: "Bearer " + t } });
  assert.equal(res.status, 200); assert.equal(res.headers.get("Cache-Control"), "no-store, max-age=0");
  const body = await res.json();
  assert.equal(body.schema, "alpha.bliss.creator-scout-readback/v1"); assert.equal(body.count, 1);
  assert.equal(seen.table, "alpha_public_intake_requests"); assert.deepEqual(seen.eq, ["kind", "creator"]); assert.equal(seen.limit, 201);
  for (const f of ["full_name", "email", "website", "organization", "description", "category", "budget"]) assert.ok(!seen.cols.includes(f), f);
  assert.equal((await call(handler({ dbError: { message: "x" } }), { headers: { Authorization: "Bearer " + t } })).status, 503);
  assert.equal((await call(handler({ rows: Array.from({ length: 201 }, (_, i) => row(`00000000-0000-4000-8000-${String(i).padStart(12, "0")}`)) }),
    { headers: { Authorization: "Bearer " + t } })).status, 503);
});
