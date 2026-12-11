#!/usr/bin/env node
// AGM-LAUNCH-DYNAMIC-001: owner-authorized provisioning of the four DEDICATED acceptance identities.
// Run by the owner on their own machine (never in CI, never by an agent holding the key). Windows PowerShell,
// macOS or Linux, from a checkout of the reviewed commit:
//
//   node scripts/provision-acceptance-identities.mjs --domain alphacreativecontent.com --confirm CREATE-FOUR-TEST-IDENTITIES
//
// The script then asks for the Supabase service_role key with HIDDEN input (nothing is echoed, nothing enters
// shell history, the key lives only in this process's memory). Copy it from the Supabase dashboard
// (project giujjtscdvtpyjpnceag > Project Settings > API keys) and paste at the prompt. Never paste it into chat.
//
// What it does, and nothing else:
//  * creates four NEW Supabase Auth users through the supported Auth admin API (no SQL on auth tables),
//    email pre-confirmed so no invitation or email is ever sent;
//  * advertiser A, advertiser B and creator get NO role or tenant claim: they start as ordinary pending
//    registrants and are approved only through the real staff operator-review flow during acceptance;
//  * staff gets exactly one server-owned role, bliss.operator (least privilege for the Commercial Desk);
//  * every identity is marked app_metadata.bliss_acceptance_test=true;
//  * passwords are generated in memory and piped over stdin to `gh secret set` (8 secrets). They are never
//    printed, logged, written to disk or returned. Only lane names and Auth subject UUIDs are printed.
// Safety: preflights gh (authenticated, admin on the repo) and the Auth admin API before any change; aborts
// BEFORE creating anything if any of the four emails already exists; never updates, resets or re-roles an
// existing account; no retries. If anything fails mid-run, it DELETES ONLY the users this run created (and
// reports any secret it had already written), so a clean re-run is possible. Pre-existing users are never touched.
import { randomBytes } from "node:crypto";
import { spawn, spawnSync } from "node:child_process";
import { pathToFileURL } from "node:url";

export const REPO = "Coxskull/Bliss_Bot_Chapel";
export const EXPECTED_ISSUER_HOST = "giujjtscdvtpyjpnceag.supabase.co";
export const LANES = [
  { lane: "advertiser", local: "bliss-accept-advertiser-a", secret: "BLISS_ACCEPT_ADVERTISER", appMetadata: {} },
  { lane: "advertiser_b", local: "bliss-accept-advertiser-b", secret: "BLISS_ACCEPT_ADVERTISER_B", appMetadata: {} },
  { lane: "creator", local: "bliss-accept-creator", secret: "BLISS_ACCEPT_CREATOR", appMetadata: {} },
  { lane: "staff", local: "bliss-accept-staff", secret: "BLISS_ACCEPT_STAFF", appMetadata: { bliss_roles: ["bliss.operator"] } },
];

export function password() {
  // 32 random bytes (256 bits) plus one character of each class for common password policies.
  return randomBytes(32).toString("base64url") + "aZ7!";
}

export function setSecretViaStdin(name, value, { spawnImpl = spawn, repo = REPO } = {}) {
  return new Promise((resolve, reject) => {
    const child = spawnImpl("gh", ["secret", "set", name, "--repo", repo], { stdio: ["pipe", "ignore", "pipe"] });
    let err = "";
    child.stderr?.on("data", d => { err += d; });
    child.on("error", reject);
    child.on("close", code => code === 0 ? resolve() : reject(new Error(`gh secret set ${name} failed (exit ${code})`)));
    child.stdin.end(value);
  });
}

export const ISSUER_URL = `https://${EXPECTED_ISSUER_HOST}`;

// Hidden terminal input: characters are not echoed and never reach shell history.
export function promptHidden(question, { input = process.stdin, output = process.stderr } = {}) {
  return new Promise((resolve, reject) => {
    if (!input.isTTY) return reject(new Error("an interactive terminal is required for the hidden key prompt"));
    output.write(question);
    let value = "";
    input.setRawMode(true); input.resume(); input.setEncoding("utf8");
    const done = err => { input.setRawMode(false); input.pause(); input.removeListener("data", onData); output.write("\n"); err ? reject(err) : resolve(value); };
    const onData = chunk => { for (const ch of chunk) {
      if (ch === "\r" || ch === "\n") return done();
      if (ch === "\u0003") return done(new Error("cancelled"));
      if (ch === "\u007f" || ch === "\b") value = value.slice(0, -1); else value += ch;
    } };
    input.on("data", onData);
  });
}

export function ghPreflight({ spawnSyncImpl = spawnSync, repo = REPO } = {}) {
  const r = spawnSyncImpl("gh", ["api", `repos/${repo}`, "--jq", ".permissions.admin"], { encoding: "utf8" });
  if (r.status !== 0 || String(r.stdout).trim() !== "true")
    throw new Error("gh must be signed in with ADMIN permission on the repo (run: gh auth status); nothing was created");
}

export async function provision({ url = ISSUER_URL, key, domain, fetchImpl = fetch, setSecret = setSecretViaStdin, log = console.log }) {
  const base = new URL(url);
  if (base.protocol !== "https:" || base.host !== EXPECTED_ISSUER_HOST)
    throw new Error(`SUPABASE_URL must be https://${EXPECTED_ISSUER_HOST} (the deployed issuer)`);
  if (!/^[a-z0-9.-]+\.[a-z]{2,}$/.test(domain ?? "")) throw new Error("--domain must be a bare company-controlled domain");
  if (!key || key.length < 20) throw new Error("SUPABASE_SERVICE_ROLE_KEY is required in the environment");
  const headers = { apikey: key, authorization: `Bearer ${key}`, "content-type": "application/json" };
  const admin = p => new URL(`/auth/v1/admin/${p}`, base);

  // Preflight: refuse if ANY target email already exists (never touch existing accounts).
  for (const l of LANES) {
    const email = `${l.local}@${domain}`;
    let page = 1;
    for (;;) {
      const r = await fetchImpl(admin(`users?page=${page}&per_page=1000`), { headers });
      if (!r.ok) throw new Error(`Auth admin list failed (${r.status}); nothing was created`);
      const body = await r.json();
      const users = Array.isArray(body?.users) ? body.users : [];
      if (users.some(u => String(u.email || "").toLowerCase() === email))
        throw new Error(`${l.lane}: ${email} already exists; aborting before any change (never reused or reset)`);
      if (users.length < 1000) break;
      page++;
    }
  }

  const created = []; const createdIds = []; const secretsWritten = [];
  const writeSecret = async (n, v) => { await setSecret(n, v); secretsWritten.push(n); };
  try {
  for (const l of LANES) {
    const email = `${l.local}@${domain}`;
    const secretValue = password();
    const r = await fetchImpl(admin("users"), { method: "POST", headers, body: JSON.stringify({
      email, password: secretValue, email_confirm: true,
      app_metadata: { ...l.appMetadata, bliss_acceptance_test: true },
      user_metadata: { purpose: "Bliss hosted acceptance test identity (not a customer)" } }) });
    if (!r.ok) throw new Error(`${l.lane}: Auth admin create failed (${r.status}); created so far: ${created.map(c => c.lane).join(",") || "none"}`);
    const user = await r.json();
    if (typeof user?.id !== "string") throw new Error(`${l.lane}: no subject returned`);
    createdIds.push(user.id);
    await writeSecret(`${l.secret}_EMAIL`, email);
    await writeSecret(`${l.secret}_PASSWORD`, secretValue);
    created.push({ lane: l.lane, subject: user.id, role: l.appMetadata.bliss_roles?.[0] ?? "none (pending registrant)" });
  }
  } catch (e) {
    // Roll back ONLY the users this run created; pre-existing users are never touched.
    const rolledBack = [];
    for (const id of createdIds) {
      const d = await fetchImpl(admin(`users/${id}`), { method: "DELETE", headers }).catch(() => ({ ok: false }));
      if (d.ok) rolledBack.push(id);
    }
    const stuck = createdIds.filter(id => !rolledBack.includes(id));
    throw new Error(`${e.message}; rolled back ${rolledBack.length}/${createdIds.length} user(s) created by this run` +
      (stuck.length ? `; MANUAL CLEANUP NEEDED for subject(s) ${stuck.join(", ")}` : "") +
      (secretsWritten.length ? `; secrets already written (will be overwritten on a clean re-run): ${secretsWritten.join(", ")}` : ""));
  }
  for (const c of created) log(`CREATED lane=${c.lane} subject=${c.subject} role=${c.role}`);
  const staff = created.find(c => c.lane === "staff");
  log("NEXT (owner, Railway): append the staff subject to BOTH Authentication:ApprovedRegistrationOperatorSubjects " +
    `and Authentication:ApprovedTestSubjects at the next free index: ${staff.subject}. Do NOT add any test subject to ` +
    "ApprovedAdvertiserSubjects or ApprovedCreatorSubjects; advertisers and creator are approved via operator review.");
  return created;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const args = process.argv.slice(2);
  const arg = n => { const i = args.indexOf(n); return i >= 0 ? args[i + 1] : undefined; };
  if (process.env.CI) { console.error("Refusing to run in CI: owner-run only."); process.exit(2); }
  if (arg("--confirm") !== "CREATE-FOUR-TEST-IDENTITIES") { console.error("Add --confirm CREATE-FOUR-TEST-IDENTITIES"); process.exit(2); }
  (async () => {
    ghPreflight();
    const key = await promptHidden(`Paste the Supabase service_role key for ${EXPECTED_ISSUER_HOST} (input hidden), then Enter: `);
    await provision({ key: key.trim(), domain: arg("--domain") });
  })().catch(e => { console.error(`ABORTED: ${e.message}`); process.exit(1); });
}
