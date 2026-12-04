// GitHub Actions workload identity for the report-only Creator Scout readback.
// Mirrors Bliss.Api/Security/GeminiEngineeringWorkload.cs with a separate audience, so a token minted
// for one integration can never be replayed against the other. Pure WebCrypto: runs in Deno and Node.
export const ISSUER = "https://token.actions.githubusercontent.com";
export const AUDIENCE = "alpha-aiag://bliss/creator-scout-readback/v1";
export const REPOSITORY = "Alpha-Galaxy/alpha-shipping-yard-test";
export const REPOSITORY_ID = "1425746248";
export const OWNER_ID = "331360402";
export const REF = "refs/heads/main";
export const APPROVED_ACTORS = new Set(["119336582", "284761460"]);
const WORKFLOW = /^Alpha-Galaxy\/alpha-shipping-yard-test\/\.github\/workflows\/[A-Za-z0-9_-]+\.ya?ml@refs\/heads\/main$/;

export const isApprovedWorkflow = w => typeof w === "string" && WORKFLOW.test(w)
  && w !== REPOSITORY + "/.github/workflows/alpha-bridge-251.yml@" + REF;

const b64urlBytes = s => {
  if (typeof s !== "string" || !/^[A-Za-z0-9_-]*$/.test(s)) throw Error("B64");
  const p = s.replace(/-/g, "+").replace(/_/g, "/");
  const bin = atob(p.padEnd(Math.ceil(p.length / 4) * 4, "="));
  return Uint8Array.from(bin, c => c.charCodeAt(0));
};
const json = s => JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(b64urlBytes(s)));

/** Returns the verified claims, or null. `keys` is GitHub's JWKS `keys` array. */
export async function verifyWorkloadToken({ token, keys, workflow, nowSeconds }) {
  try {
    if (!isApprovedWorkflow(workflow) || typeof token !== "string" || token.length > 20000) return null;
    const parts = token.split(".");
    if (parts.length !== 3) return null;
    const header = json(parts[0]), claims = json(parts[1]);
    if (header?.alg !== "RS256" || typeof header.kid !== "string" || header.crit !== undefined) return null;
    if (!Array.isArray(keys) || keys.length < 1 || keys.length > 40) return null;
    const jwks = keys.filter(k => k && k.kid === header.kid && k.kty === "RSA" && (k.use === undefined || k.use === "sig")
      && (k.alg === undefined || k.alg === "RS256"));
    if (jwks.length !== 1) return null;
    const key = await crypto.subtle.importKey("jwk", { kty: "RSA", n: jwks[0].n, e: jwks[0].e, alg: "RS256", ext: true },
      { name: "RSASSA-PKCS1-v1_5", hash: "SHA-256" }, false, ["verify"]);
    const ok = await crypto.subtle.verify("RSASSA-PKCS1-v1_5", key, b64urlBytes(parts[2]),
      new TextEncoder().encode(parts[0] + "." + parts[1]));
    if (!ok || !claims || typeof claims !== "object" || Array.isArray(claims)) return null;
    const s = name => typeof claims[name] === "string" ? claims[name] : null;
    const n = name => Number.isSafeInteger(claims[name]) ? claims[name] : null;
    const now = nowSeconds, iat = n("iat"), nbf = n("nbf"), exp = n("exp");
    const sub = s("sub");
    const subOk = sub === "repo:" + REPOSITORY + ":ref:" + REF
      || sub === "repo:Alpha-Galaxy@" + OWNER_ID + "/alpha-shipping-yard-test@" + REPOSITORY_ID + ":ref:" + REF;
    const valid = s("iss") === ISSUER && s("aud") === AUDIENCE && s("repository") === REPOSITORY
      && s("repository_id") === REPOSITORY_ID && s("repository_owner_id") === OWNER_ID
      && s("ref") === REF && s("ref_type") === "branch" && s("workflow_ref") === workflow
      && s("event_name") === "workflow_dispatch" && subOk && APPROVED_ACTORS.has(s("actor_id"))
      && iat !== null && nbf !== null && exp !== null && iat <= now + 30 && nbf <= now + 30
      && iat >= now - 600 && exp > now && exp > iat && exp - iat <= 600
      && /^[0-9a-f]{40}$/.test(s("sha") || "") && /^[1-9][0-9]*$/.test(s("run_id") || "")
      && /^[1-9][0-9]*$/.test(s("run_attempt") || "") && /^[A-Za-z0-9_-]{8,150}$/.test(s("jti") || "");
    return valid ? claims : null;
  } catch {
    return null;
  }
}
