import "jsr:@supabase/functions-js/edge-runtime.d.ts";
import { createClient } from "npm:@supabase/supabase-js@2.95.0";
import { createScoutHandler } from "./http-handler.mjs";
import { ISSUER } from "./workload.mjs";

// Report-only Creator Scout readback (AGM-MCIOI-013 #07/#13). Deploy with verify_jwt=false: the
// caller is a GitHub Actions workload, verified here against GitHub's issuer keys, not a Supabase user.
// Disabled unless ALPHA_CREATOR_SCOUT_READBACK_ENABLED=true and ALPHA_CREATOR_SCOUT_WORKFLOW_REF names
// the one approved Factory workflow. No new secret: SUPABASE_URL/SERVICE_ROLE_KEY are platform-provided.
Deno.serve(createScoutHandler({
  getEnv: (name: string) => Deno.env.get(name),
  createClient,
  fetchJwks: async () => {
    const r = await fetch(ISSUER + "/.well-known/jwks", { redirect: "error", signal: AbortSignal.timeout(10000) });
    if (!r.ok) throw new Error("JWKS");
    const text = await r.text();
    if (text.length > 65536) throw new Error("JWKS");
    return JSON.parse(text);
  }
}));
