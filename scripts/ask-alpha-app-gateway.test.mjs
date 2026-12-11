import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { stripTypeScriptTypes } from "node:module";
import vm from "node:vm";

const source = readFileSync(new URL("../supabase/functions/alpha-public-intake/index.ts", import.meta.url), "utf8");
const app = "https://app.alphacreativecontent.com";
function gateway() {
  let serve;
  const calls = [];
  const context = vm.createContext({ Request, Response, Headers, URL, console,
    Deno: { serve: fn => { serve = fn; }, env: { get: name =>
      ({ SUPABASE_URL: "https://example.invalid", SUPABASE_SERVICE_ROLE_KEY: "synthetic-not-a-credential" })[name] } },
    BUDGET_NOTICE: "synthetic", createClient: () => { calls.push("client"); return {}; },
    handleAskAlpha: async ({ origin, out }) => { calls.push("chat"); return out(origin, { error: "AI_TEMPORARILY_UNAVAILABLE" }, 503); }
  });
  vm.runInContext(stripTypeScriptTypes(source.replace(/^import .*;\n/gm, "")), context);
  const request = (origin, method = "POST", payload = { action: "ask_alpha" }) => serve(new Request("https://example.invalid", {
    method, headers: { ...(origin ? { Origin: origin } : {}), "Content-Type": "application/json" },
    ...(method === "POST" ? { body: JSON.stringify(payload) } : {})
  }));
  return { request, calls };
}

test("official app preflight and chat reach the existing independently gated handler", async () => {
  const { request, calls } = gateway();
  const options = await request(app, "OPTIONS");
  assert.equal(options.status, 204);
  assert.equal(options.headers.get("Access-Control-Allow-Origin"), app);
  assert.equal(options.headers.get("Access-Control-Allow-Headers"), "Content-Type");
  assert.deepEqual(calls, []);
  const chat = await request(app);
  assert.equal(chat.status, 503);
  assert.equal(chat.headers.get("Access-Control-Allow-Origin"), app);
  assert.deepEqual(calls, ["client", "chat"]);
});

test("foreign, lookalike, missing and non-HTTPS origins fail before any service call", async () => {
  for (const origin of [null, "https://foreign.example", app + ".evil.example", "http://app.alphacreativecontent.com", app + "/"]) {
    const { request, calls } = gateway();
    for (const method of ["OPTIONS", "POST"]) {
      const response = await request(origin, method);
      assert.equal(response.status, 403, String(origin));
      assert.equal(response.headers.get("Access-Control-Allow-Origin"), null);
    }
    assert.deepEqual(calls, []);
  }
});

test("app origin cannot invoke corporate intake or image actions", async () => {
  for (const payload of [{ kind: "advertiser" }, { action: "ask_alpha_illustration" }, { action: "unknown" }]) {
    const { request, calls } = gateway();
    const response = await request(app, "POST", payload);
    assert.equal(response.status, 403);
    assert.deepEqual(calls, []);
  }
});

test("existing corporate origins still pass preflight and chat", async () => {
  for (const origin of ["https://alphacreativecontent.com", "https://www.alphacreativecontent.com", "https://bliss-bot.vercel.app"]) {
    const { request } = gateway();
    assert.equal((await request(origin, "OPTIONS")).status, 204);
    assert.equal((await request(origin)).status, 503);
  }
});
