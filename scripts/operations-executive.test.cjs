"use strict";
// Unit check of the read-only executive overview (frontend/operations/executive.js) with stubbed console helpers.
const test = require("node:test");
const assert = require("node:assert/strict");
const vm = require("node:vm");
const fs = require("node:fs");
const path = require("node:path");

const source = fs.readFileSync(path.resolve(__dirname, "../frontend/operations/executive.js"), "utf8");

function load(responses) {
  const nodes = new Map();
  const node = () => ({ innerHTML: "", textContent: "", attrs: {}, setAttribute(k, v) { this.attrs[k] = v; }, addEventListener() {} });
  const calls = [];
  const ctx = {
    document: { addEventListener() {}, getElementById: () => null },
    $: selector => { if (!nodes.has(selector)) nodes.set(selector, node()); return nodes.get(selector); },
    escapeHtml: value => String(value ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#039;" }[c])),
    emptyState: message => `<div class="empty-state">${message}</div>`,
    toast() {},
    api: async (pathName, options) => {
      calls.push({ pathName, options });
      const answer = responses[pathName];
      if (answer instanceof Error) throw answer;
      return answer;
    },
    Promise, Date, Array, String
  };
  vm.runInNewContext(source, ctx);
  return { ctx, nodes, calls };
}

const httpError = status => Object.assign(new Error(`HTTP ${status}`), { status });

test("all readings render from existing GET APIs only, read-only", async () => {
  const { ctx, nodes, calls } = load({
    "/api/runtime/status": { environment: "Production", processStatus: "Healthy", databaseStatus: "Healthy", authenticationEnabled: true,
      pendingMigrations: ["20261205010000_CreatorIndustryEvidence"] },
    "/api/operations/metrics": { advertiserCount: 3, creatorCount: 5, slotCount: 2, delivery: "NOT_SENT" },
    "/api/match-reviews/queue": [{}, {}],
    "/api/operations/routes": { stored: 7, suppressed: 1, withheld: 0, delivery: "NOT_SENT" },
    "/api/wedding-planner/workspaces": [{}]
  });
  const results = await ctx.loadExecutive();
  assert.equal(results.length, 5);
  assert.ok(calls.every(call => call.options === undefined), "GET only: no method, body or headers");
  const html = nodes.get("#executive-readings").innerHTML;
  for (const text of ["Production", "20261205010000_CreatorIndustryEvidence", "Measured advertisers", ">3<", "Matches waiting for review", ">2<", "Stored prospects", ">7<", "Planning workspaces"])
    assert.ok(html.includes(text), text);
  assert.match(nodes.get("#executive-updated").textContent, /^5 of 5 readings available/);
  const cards = nodes.get("#executive-cards").innerHTML;
  assert.equal((cards.match(/class="agm-kpi"/g) || []).length, 5, "one shared KPI card per source");
  assert.equal((cards.match(/agm-badge--success/g) || []).length, 5, "4 available sources plus the runtime Healthy badge");
  assert.ok(cards.includes("Source available") && cards.includes(">Healthy<"), "runtime card separates availability from health");
  assert.ok(cards.includes(">3<") && cards.includes(">2<"), "cards show the stored headline values");
  assert.ok(html.includes('class="agm-table agm-table--compact"'));
  assert.equal(nodes.get("#executive-readings").attrs["aria-busy"], "false");
});

test("one unavailable API shows its own message and never blanks or invents the others", async () => {
  const { ctx, nodes } = load({
    "/api/runtime/status": httpError(503),
    "/api/operations/metrics": { advertiserCount: 0, creatorCount: 0, slotCount: 0 },
    "/api/match-reviews/queue": [],
    "/api/operations/routes": httpError(403),
    "/api/wedding-planner/workspaces": []
  });
  await ctx.loadExecutive();
  const html = nodes.get("#executive-readings").innerHTML;
  assert.ok(html.includes("Unavailable (HTTP 503)"));
  assert.ok(html.includes("Unavailable (HTTP 403)"));
  assert.ok(html.includes("Measured advertisers"));
  assert.ok(!html.includes("Stored prospects"), "no value for an unavailable source");
  assert.match(nodes.get("#executive-updated").textContent, /^3 of 5 readings available/);
  const cards = nodes.get("#executive-cards").innerHTML;
  assert.equal((cards.match(/agm-kpi--unavailable/g) || []).length, 2);
  assert.ok(cards.includes(">HTTP 503<") && cards.includes(">HTTP 403<"), "unavailable cards carry their own status");
  assert.ok(!cards.includes(">7<"), "no value for an unavailable source");
});

test("nothing available says so plainly; stored text is escaped", async () => {
  const down = load(Object.fromEntries(["/api/runtime/status", "/api/operations/metrics", "/api/match-reviews/queue",
    "/api/operations/routes", "/api/wedding-planner/workspaces"].map(p => [p, httpError(503)])));
  await down.ctx.loadExecutive();
  assert.equal(down.nodes.get("#executive-updated").textContent, "No reading is available right now. Nothing was estimated.");
  assert.ok(down.nodes.get("#executive-readings").innerHTML.includes('agm-state agm-state--error'), "shared error state");
  const hostile = load({
    "/api/runtime/status": { environment: "<img src=x onerror=alert(1)>", processStatus: "Healthy", databaseStatus: "Healthy",
      databaseDescription: "<img src=y onerror=alert(2)>" },
    "/api/operations/metrics": null, "/api/match-reviews/queue": [], "/api/operations/routes": {}, "/api/wedding-planner/workspaces": []
  });
  await hostile.ctx.loadExecutive();
  const html = hostile.nodes.get("#executive-readings").innerHTML;
  assert.ok(!html.includes("<img"), "stored text is escaped");
  assert.ok(html.includes("&lt;img"));
  assert.ok(html.includes("No stored reading."), "a null reading is an empty state, not zeros");
  const cards = hostile.nodes.get("#executive-cards").innerHTML;
  assert.ok(!cards.includes("<img") && cards.includes("&lt;img"), "card text is escaped");
  assert.ok(cards.includes("agm-badge--neutral"), "empty reading uses the neutral badge");
});

test("runtime card never shows a healthy badge for an unhealthy database", async () => {
  const { ctx, nodes } = load({
    "/api/runtime/status": { environment: "Production", processStatus: "Healthy", databaseStatus: "Unhealthy",
      databaseDescription: "Application database migrations are pending.", authenticationEnabled: true },
    "/api/operations/metrics": {}, "/api/match-reviews/queue": [], "/api/operations/routes": {}, "/api/wedding-planner/workspaces": []
  });
  await ctx.loadExecutive();
  const cards = nodes.get("#executive-cards").innerHTML;
  const runtime = cards.split("</li>")[0];
  assert.ok(runtime.includes("agm-kpi--attention"));
  assert.ok(runtime.includes(">Unhealthy<"), "headline is the stored database status");
  assert.ok(runtime.includes("agm-badge--info\">Source available<"));
  assert.ok(runtime.includes("agm-badge--warning\">Process Healthy · Database Unhealthy<"));
  assert.ok(!runtime.includes("agm-badge--success"), "no green badge on the runtime card");
  assert.ok(runtime.includes("Application database migrations are pending."));
  assert.ok(nodes.get("#executive-readings").innerHTML.includes("Database detail"));
});

test("console wiring: nav entry, view section, route and script are all present", () => {
  const html = fs.readFileSync(path.resolve(__dirname, "../frontend/operations/index.html"), "utf8");
  const app = fs.readFileSync(path.resolve(__dirname, "../frontend/operations/app.js"), "utf8");
  assert.ok(html.includes('data-view="executive"'));
  assert.ok(html.includes('id="view-executive"'));
  assert.ok(html.includes('/operations/executive.js'));
  assert.ok(html.includes('id="executive-cards"'));
  assert.ok(html.includes('href="/operations/financial-review/index.html"'));
  assert.match(app, /"status","executive"\]/);
  assert.match(app, /view==="executive"&&typeof loadExecutive==="function"/);
});
