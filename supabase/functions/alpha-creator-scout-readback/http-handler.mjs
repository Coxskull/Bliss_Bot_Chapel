// HTTP boundary. Read-only; one exact GET; GitHub workload identity only (no browser, cookie or CORS).
import { verifyWorkloadToken } from "./workload.mjs";
import { buildCreatorScoutReport, MAX_ROWS } from "./projection.mjs";

const respond = (status, body) => new Response(JSON.stringify(body), { status, headers: {
  "Content-Type": "application/json; charset=utf-8", "Cache-Control": "no-store, max-age=0",
  "X-Content-Type-Options": "nosniff" } });

/** Dependencies are injected so the contract can be tested offline with fictional rows. */
export function createScoutHandler({ getEnv, createClient, fetchJwks, now = () => new Date() }) {
  return async function scoutRequest(req) {
    if (getEnv("ALPHA_CREATOR_SCOUT_READBACK_ENABLED") !== "true") return respond(503, { error: "Creator Scout readback is not enabled" });
    if (req.method !== "GET" || new URL(req.url).search) return respond(405, { error: "Only one unfiltered GET is supported" });
    if (req.headers.get("Cookie") || req.headers.get("Origin")) return respond(403, { error: "Workload request required" });
    const bearer = req.headers.get("Authorization") || "";
    if (!/^Bearer [A-Za-z0-9._-]{20,20000}$/.test(bearer)) return respond(401, { error: "Workload identity required" });
    const url = getEnv("SUPABASE_URL"), key = getEnv("SUPABASE_SERVICE_ROLE_KEY"), workflow = getEnv("ALPHA_CREATOR_SCOUT_WORKFLOW_REF");
    if (!url || !key || !workflow) return respond(503, { error: "Creator Scout readback is not configured" });
    let claims = null;
    try {
      const jwks = await fetchJwks();
      claims = await verifyWorkloadToken({ token: bearer.slice(7), keys: jwks?.keys, workflow,
        nowSeconds: Math.floor(now().getTime() / 1000) });
    } catch { claims = null; }
    if (!claims) return respond(401, { error: "Workload identity required" });
    try {
      const db = createClient(url, key, { auth: { autoRefreshToken: false, persistSession: false } });
      // Contact and free-text fields are never selected, so they cannot leak through a projection bug.
      const { data, error } = await db.from("alpha_public_intake_requests")
        .select("id,kind,market,created_at,processing_acknowledged,adult_confirmed,notice_version,intake_status")
        .eq("kind", "creator").order("created_at", { ascending: false }).limit(MAX_ROWS + 1);
      if (error || !Array.isArray(data) || data.length > MAX_ROWS) throw Error("SCOUT_READ");
      return respond(200, await buildCreatorScoutReport(data, now().toISOString()));
    } catch {
      return respond(503, { error: "Creator Scout readback unavailable; no changes were made" });
    }
  };
}
