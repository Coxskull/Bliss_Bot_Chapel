"use strict";
// Offline tests for the signed-in acceptance helpers (no network, no browser, no credentials).
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { fixtureKey, cookieFindings, ROLE_MATRIX } = require("./app-domain-signed-in-acceptance.cjs");
const HOST = "app.alphacreativecontent.com";

test("fixture keys are deterministic, per-identity, case-insensitive and UUID-shaped", () => {
  const a = fixtureKey("Test.Advertiser@example.test");
  assert.equal(a, fixtureKey("test.advertiser@example.test "));
  assert.notEqual(a, fixtureKey("other@example.test"));
  assert.match(a, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-8[0-9a-f]{3}-[0-9a-f]{12}$/);
  assert.ok(!a.includes("example"), "key must not reveal the email");
});

test("cookie findings require Secure, HttpOnly, Lax/Strict and host-only", () => {
  const good = [
    { name: "__Host-Bliss-Session", secure: true, httpOnly: true, sameSite: "Lax", domain: HOST, path: "/" },
    { name: "__Host-Bliss-Csrf", secure: true, httpOnly: true, sameSite: "Strict", domain: HOST, path: "/" },
  ];
  assert.ok(cookieFindings(good, HOST).every(([, ok]) => ok));
  const bad = [{ name: "__Host-Bliss-Session", secure: true, httpOnly: false, sameSite: "None", domain: ".alphacreativecontent.com", path: "/" }];
  const failed = cookieFindings(bad, HOST).filter(([, ok]) => !ok).map(([c]) => c);
  assert.deepEqual(failed, ["session cookie HttpOnly", "session cookie SameSite=Lax", "session cookie host-only on app host", "no cookie scoped to a parent domain"]);
  assert.deepEqual(cookieFindings([], HOST)[0], ["session cookie present", false]);
});

test("role matrix keeps advertiser, creator and staff surfaces disjoint", () => {
  assert.ok(ROLE_MATRIX.advertiser.deny.includes("/api/internal/creative-readiness"));
  assert.ok(ROLE_MATRIX.creator.deny.includes("/api/advertisers/me"));
  assert.ok(ROLE_MATRIX.advertiser.deny.includes("/api/creators/registration"));
  for (const r of Object.values(ROLE_MATRIX)) for (const p of r.allow) assert.ok(!r.deny.includes(p));
});
