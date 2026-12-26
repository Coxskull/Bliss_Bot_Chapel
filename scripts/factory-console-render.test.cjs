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
