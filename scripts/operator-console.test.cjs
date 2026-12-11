"use strict";
// Offline tests for the operator console shell helpers (no network, no browser).
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { sessionLabel, slug, sectionTitle, CONSOLES } = require("../frontend/public/operator-console.js");

test("session label reflects only what the server says", () => {
  assert.equal(sessionLabel(null).state, "unknown");
  assert.equal(sessionLabel({ isAuthenticated: false, authenticationEnabled: false }).state, "disabled");
  assert.deepEqual(sessionLabel({ isAuthenticated: false, authenticationEnabled: true }), { state: "anonymous", text: "Not signed in" });
  const op = sessionLabel({ isAuthenticated: true, authenticationEnabled: true, roles: ["bliss.operator"] });
  assert.equal(op.text, "Signed in · Operator"); assert.equal(op.staff, true);
  const adv = sessionLabel({ isAuthenticated: true, authenticationEnabled: true, roles: ["bliss.advertiser"] });
  assert.equal(adv.staff, false, "an advertiser session is never presented as staff");
  assert.equal(sessionLabel({ isAuthenticated: true, roles: [] }).text, "Signed in · no console role");
});

test("section ids are unique, stable and never collide with existing ids", () => {
  const used = new Set(["console-starter-offer"]);
  assert.equal(slug("Starter offer", used), "console-starter-offer-2");
  assert.equal(slug("Starter offer", used), "console-starter-offer-3");
  assert.equal(slug("¿Qué? <script>", used), "console-que-script");
  assert.equal(slug("", used), "console-section");
});

test("section titles come from the heading, label or summary and are bounded", () => {
  const fake = (h, label) => ({ querySelector: () => (h === null ? null : { textContent: h }), getAttribute: () => label ?? null });
  assert.equal(sectionTitle(fake("  Starter   Package\n payment  ")), "Starter Package payment");
  assert.equal(sectionTitle(fake(null, "Pending applications")), "Pending applications");
  assert.equal(sectionTitle(fake("x".repeat(80))).length, 62);
  assert.equal(sectionTitle(fake(null, null)), "");
});

test("console switcher includes the Commercial Desk and preserves the four existing consoles", () => {
  assert.deepEqual(CONSOLES.map(c => c[0]), ["/commercial-desk.html", "/staff-creative-preparation.html", "/advertiser-operator-review.html",
    "/creator-operator-review.html", "/internal-academy-assessment.html"]);
});
