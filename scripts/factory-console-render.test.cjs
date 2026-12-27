"use strict";
// Mission Control Factory console rendering (#575 8088156027): nested Factory values must never render as "[object Object]".
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

function load() {
  const escapeHtml = s => String(s).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const context = { escapeHtml, emptyState: m => `<p>${escapeHtml(m)}</p>`, document: { addEventListener() {} }, console };
  vm.createContext(context);
  vm.runInContext(fs.readFileSync(path.join(__dirname, "../frontend/operations/factory.js"), "utf8") + "\nthis.factoryRender=factoryRender;this.factoryScalar=factoryScalar;", context);
  return context;
}

test("productivity payload with mixed null/object fields renders without [object Object]", () => {
  const { factoryRender } = load();
  const payload = { schema: "alpha.mission-productivity/v1", generatedAt: "2026-12-26T07:00:00Z",
    summary: { missions: 2, enabled: 1, newWork: { missionsWithDeltas: 0, newlyDiscovered: 0 }, reportMissions: [] },
    missions: [
      { missionId: "held-discoveries-PH-advertiser_scout", sourceMode: "AUTHORIZED_SOURCE", enabled: true, report: null,
        latest: { receiptId: "e366d0a9-fe08-4dd8-8f2f-7f6864a758eb", snapshot: { population: 84 } }, deltas: { status: "UNAVAILABLE_SNAPSHOT_ONLY" } },
      { missionId: "receipt-audit-PH", sourceMode: "AUTHORIZED_SOURCE", enabled: false, report: { kind: "INTEGRITY_AUDIT", checked: 4 },
        latest: null, deltas: { status: "UNAVAILABLE_SNAPSHOT_ONLY" } }] };
  const html = factoryRender(payload);
  assert.doesNotMatch(html, /\[object Object\]/);
  assert.match(html, /Summary · New Work<\/td><td>Missions With Deltas: 0/);
  assert.match(html, /Missions/);
  assert.match(html, /held-discoveries-PH-advertiser_scout/);
  // "report" is an object in one row, so it is not a scalar column.
  assert.doesNotMatch(html, /<th>Report<\/th>/);
});

test("scalar summaries for nested values are readable and bounded", () => {
  const { factoryScalar } = load();
  assert.equal(factoryScalar({ kind: "INTEGRITY_AUDIT", checked: 4, nested: { x: 1 } }), "Kind: INTEGRITY_AUDIT · Checked: 4");
  assert.equal(factoryScalar({ only: { deep: true } }), "Details recorded");
  assert.equal(factoryScalar([1, 2]), "2 items");
  assert.equal(factoryScalar(null), "Not recorded");
  assert.equal(factoryScalar(false), "No");
});

// #575 8114144213: the origin banner never labels the environment from the host; readings report it.
function loadConsole(answers) {
  const escapeHtml = s => String(s).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const nodes = {};
  const $ = sel => (nodes[sel] ||= { innerHTML: "", textContent: "" });
  const api = async url => { const a = answers[url.split("/").pop()]; if (a instanceof Error) throw a; return a; };
  const context = { escapeHtml, emptyState: m => `<p>${escapeHtml(m)}</p>`, document: { addEventListener() {} }, console, $, api };
  vm.createContext(context);
  vm.runInContext(fs.readFileSync(path.join(__dirname, "../frontend/operations/factory.js"), "utf8") + "\nthis.loadFactoryConsole=loadFactoryConsole;", context);
  return { context, nodes };
}
const refusal = (code, status = 503) => Object.assign(new Error(`${code} [abcd1234…]`), { status });

test("default origin with production readings is not described as staging", async () => {
  const prod = { factorySource: "DEFAULT_ORIGIN", payload: { classification: { mode: "PRODUCTION" } } };
  const { context, nodes } = loadConsole({ productivity: prod, "commercial-desk": prod, "missions-preview": refusal("OWNER_MISSIONS_DISABLED") });
  await context.loadFactoryConsole();
  const banner = nodes["#factory-source"].textContent;
  assert.equal(banner, "Factory origin: default engine host (Factory__BaseAddress not set). Readings report PRODUCTION.");
  assert.doesNotMatch(banner, /staging Factory|requires the production/i);
  assert.match(nodes["#factory-missions-preview"].innerHTML, /Missions are not enabled on this Factory\. \(OWNER_MISSIONS_DISABLED\) Nothing was estimated\./);
});

test("unknown refusal text is never echoed; the generic message is shown", async () => {
  const ok = { factorySource: "CONFIGURED", payload: {} };
  const { context, nodes } = loadConsole({ productivity: ok, "commercial-desk": ok, "missions-preview": refusal("postgres://user:secret@host") });
  await context.loadFactoryConsole();
  assert.equal(nodes["#factory-source"].textContent, "Factory origin: configured.");
  assert.equal(nodes["#factory-missions-preview"].innerHTML, "<p>The Factory reading is unavailable right now. Nothing was estimated.</p>");
});

// #575 8115882825: one console load at a time; readings fetched one after another; a second call joins the running load.
test("concurrent console loads coalesce and readings are fetched sequentially", async () => {
  let inFlight = 0, maxInFlight = 0; const calls = [];
  const answers = { productivity: {}, "missions-preview": {}, "commercial-desk": {} };
  const { context } = loadConsole(answers);
  context.api = async url => {
    calls.push(url.split("/").pop()); inFlight++; maxInFlight = Math.max(maxInFlight, inFlight);
    await new Promise(r => setTimeout(r, 5)); inFlight--;
    return { factorySource: "DEFAULT_ORIGIN", payload: { classification: { mode: "PRODUCTION" } } };
  };
  const first = context.loadFactoryConsole(), second = context.loadFactoryConsole();
  assert.equal(first, second, "a call during a load joins it");
  await first;
  assert.deepEqual(calls, ["productivity", "missions-preview", "commercial-desk"]);
  assert.equal(maxInFlight, 1);
  await context.loadFactoryConsole();
  assert.equal(calls.length, 6, "a later call starts a fresh load");
});
