"use strict";
// Unit check of the Fleet / Spend and pause view (frontend/operations/tempo.js) with stubbed console helpers.
// Verifies the shared brand-system components show stored values only.
const test = require("node:test");
const assert = require("node:assert/strict");
const vm = require("node:vm");
const fs = require("node:fs");
const path = require("node:path");

const source = fs.readFileSync(path.resolve(__dirname, "../frontend/operations/tempo.js"), "utf8");

function load(responses) {
  const nodes = new Map();
  const node = () => ({ innerHTML: "", textContent: "" });
  const calls = [];
  const ctx = {
    document: { addEventListener() {}, getElementById: () => null },
    $: selector => { if (!nodes.has(selector)) nodes.set(selector, node()); return nodes.get(selector); },
    escapeHtml: value => String(value ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#039;" }[c])),
    emptyState: message => `<div class="empty-state">${message}</div>`,
    toast() {},
    api: async (pathName, options) => { calls.push({ pathName, options }); return responses[pathName]; },
    String, Array, Number, Object
  };
  vm.runInNewContext(source, ctx);
  return { ctx, nodes, calls };
}

const lanes = [
  { lane: "DISCOVERY", displayName: "Discovery", tempo: "FULL", ceilingAmount: null, notice: "n1" },
  { lane: "VERIFICATION", displayName: "Verification", tempo: "REDUCED", ceilingAmount: 40, ceilingCurrency: "USD", notice: "n2" },
  { lane: "POLICY", displayName: "Policy", tempo: "STOPPED", ceilingAmount: null, notice: "n3" }
];
const fleets = { notice: "f", ocean: "o", bliss: "b", fleets: [{ displayName: "Ocean", notice: "Ocean fleet", lanes: [{ displayName: "Discovery", place: "Sea" }] }] };

test("summary cards count stored lanes only and tempo uses shared badges", async () => {
  const { ctx, nodes, calls } = load({ "/api/operations/tempo": { notice: "board", lanes, audits: [] }, "/api/operations/tempo/fleets": fleets });
  await ctx.loadLaneTempo();
  assert.ok(calls.every(call => call.options === undefined), "reads are GET only");
  const cards = nodes.get("#tempo-summary").innerHTML;
  assert.equal((cards.match(/class="agm-kpi"/g) || []).length, 5);
  for (const [label, value] of [["Lanes on the board", 3], ["Full", 1], ["Reduced", 1], ["Stopped", 1], ["Ceilings recorded", 1]])
    assert.match(cards, new RegExp(`${label}</p><p class="agm-kpi__value">${value}<`), label);
  const table = nodes.get("#tempo-lanes").innerHTML;
  assert.ok(table.includes('class="agm-table agm-table--compact"'));
  assert.ok(table.includes('agm-badge--success">FULL<') && table.includes('agm-badge--warning">REDUCED<') && table.includes('agm-badge--danger">STOPPED<'));
  assert.ok(table.includes("No spend ceiling is recorded. None was invented."));
  assert.ok(nodes.get("#tempo-audits").innerHTML.includes("No lane tempo has been recorded"), "empty audit list keeps its empty state");
});

test("an empty board shows zero lanes, unknown tempo stays neutral and text is escaped", async () => {
  const empty = load({ "/api/operations/tempo": { lanes: [], audits: [] }, "/api/operations/tempo/fleets": { fleets: [] } });
  await empty.ctx.loadLaneTempo();
  assert.match(empty.nodes.get("#tempo-summary").innerHTML, /Lanes on the board<\/p><p class="agm-kpi__value">0</);
  const odd = load({ "/api/operations/tempo": { lanes: [{ displayName: "<b>x</b>", tempo: "<i>NEW</i>", notice: "" }],
    audits: [{ lane: "L", tempo: "FULL", reason: "r", notice: "n" }] }, "/api/operations/tempo/fleets": { fleets: [] } });
  await odd.ctx.loadLaneTempo();
  const table = odd.nodes.get("#tempo-lanes").innerHTML;
  assert.ok(table.includes('agm-badge--neutral">&lt;i&gt;NEW&lt;/i&gt;<'), "unknown tempo is neutral and escaped");
  assert.ok(!table.includes("<b>x</b>"));
  assert.ok(odd.nodes.get("#tempo-audits").innerHTML.includes('agm-badge--success">FULL<'));
});

test("fleet table uses the shared compact table", () => {
  const html = fs.readFileSync(path.resolve(__dirname, "../frontend/operations/index.html"), "utf8");
  assert.ok(html.includes('<ul id="tempo-summary" class="agm-kpi-grid"'));
  assert.match(html, /<table class="agm-table agm-table--compact">\s*<thead><tr><th>Fleet<\/th>/);
  assert.ok(html.includes("/operations/tempo.js?v=fleet-2"));
});
