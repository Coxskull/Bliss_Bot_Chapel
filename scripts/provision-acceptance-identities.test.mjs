import { test } from "node:test";
import assert from "node:assert/strict";
import { EventEmitter } from "node:events";
import { provision, setSecretViaStdin, password, LANES } from "./provision-acceptance-identities.mjs";

const URL_OK = "https://giujjtscdvtpyjpnceag.supabase.co";
const KEY = "fixture-service-role-key-not-real-000";
function fakeAuth({ existing = [] } = {}) {
  const calls = [];
  const fetchImpl = async (u, init = {}) => {
    calls.push({ url: String(u), method: init.method || "GET", body: init.body ? JSON.parse(init.body) : null, headers: init.headers });
    if ((init.method || "GET") === "GET") return { ok: true, status: 200, json: async () => ({ users: existing.map(email => ({ email })) }) };
    const n = calls.filter(c => c.method === "POST").length;
    return { ok: true, status: 200, json: async () => ({ id: `00000000-0000-4000-8000-00000000000${n}` }) };
  };
  return { calls, fetchImpl };
}

test("creates exactly four new identities, least privilege, secrets via stdin only, passwords never logged", async () => {
  const { calls, fetchImpl } = fakeAuth();
  const secrets = new Map(); const logs = [];
  const created = await provision({ url: URL_OK, key: KEY, domain: "test.example.com", fetchImpl,
    setSecret: async (n, v) => secrets.set(n, v), log: m => logs.push(m) });
  assert.equal(created.length, 4);
  const posts = calls.filter(c => c.method === "POST");
  assert.equal(posts.length, 4);
  for (const p of posts) {
    assert.ok(p.url.endsWith("/auth/v1/admin/users"));
    assert.equal(p.body.email_confirm, true, "no invitation email");
    assert.equal(p.body.app_metadata.bliss_acceptance_test, true);
    assert.ok(!("bliss_advertiser_id" in p.body.app_metadata) && !("bliss_creator_id" in p.body.app_metadata)
      && !("bliss_review_workspace_ids" in p.body.app_metadata), "no tenant claim is ever stamped");
  }
  assert.deepEqual(posts.map(p => p.body.app_metadata.bliss_roles ?? null), [null, null, null, ["bliss.operator"]]);
  assert.equal(secrets.size, 8);
  assert.deepEqual([...secrets.keys()].sort(), LANES.flatMap(l => [`${l.secret}_EMAIL`, `${l.secret}_PASSWORD`]).sort());
  const pw = [...secrets].filter(([k]) => k.endsWith("_PASSWORD")).map(([, v]) => v);
  assert.equal(new Set(pw).size, 4, "unique passwords");
  for (const v of pw) { assert.ok(v.length >= 40); for (const l of logs) assert.ok(!l.includes(v), "password never logged"); }
  for (const l of logs) assert.ok(!l.includes(KEY), "service key never logged");
  assert.ok(logs.some(l => l.includes("ApprovedRegistrationOperatorSubjects") && l.includes("ApprovedTestSubjects")));
});

test("aborts before any change if any target email already exists", async () => {
  const { calls, fetchImpl } = fakeAuth({ existing: ["bliss-accept-creator@test.example.com"] });
  let set = 0;
  await assert.rejects(provision({ url: URL_OK, key: KEY, domain: "test.example.com", fetchImpl,
    setSecret: async () => { set++; }, log: () => {} }), /already exists; aborting before any change/);
  assert.equal(calls.filter(c => c.method === "POST").length, 0);
  assert.equal(set, 0);
});

test("refuses any issuer other than the deployed one, and a bad domain", async () => {
  const { fetchImpl, calls } = fakeAuth();
  await assert.rejects(provision({ url: "https://bkutbglzivfdnoerigyb.supabase.co", key: KEY, domain: "test.example.com", fetchImpl }), /deployed issuer/);
  await assert.rejects(provision({ url: URL_OK, key: KEY, domain: "x@y", fetchImpl }), /--domain/);
  assert.equal(calls.length, 0);
});

test("secret value goes over stdin, never argv", async () => {
  const seen = {};
  const spawnImpl = (cmd, argv) => {
    seen.cmd = cmd; seen.argv = argv;
    const child = new EventEmitter(); child.stderr = new EventEmitter();
    child.stdin = { end: v => { seen.stdin = v; setImmediate(() => child.emit("close", 0)); } };
    return child;
  };
  await setSecretViaStdin("BLISS_ACCEPT_STAFF_PASSWORD", "s3cret-value", { spawnImpl });
  assert.equal(seen.cmd, "gh");
  assert.deepEqual(seen.argv, ["secret", "set", "BLISS_ACCEPT_STAFF_PASSWORD", "--repo", "Coxskull/Bliss_Bot_Chapel"]);
  assert.equal(seen.stdin, "s3cret-value");
  assert.ok(!seen.argv.join(" ").includes("s3cret-value"));
  assert.ok(password() !== password());
});
