"use strict";
// Offline tests for the browser navigation classifier (no network, no browser).
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { classify, launchProblems } = require("./app-domain-browser-navigation.cjs");
const APP = "https://app.alphacreativecontent.com";

test("classifies statuses and redirects", () => {
  assert.equal(classify(APP + "/services.html", 200), "public");
  assert.equal(classify(APP + "/api/auth/login?returnUrl=%2F", 302, "https://giujjtscdvtpyjpnceag.supabase.co/auth/v1/authorize?x"), "sign-in");
  assert.equal(classify(APP + "/x", 302, "https://evil.example.test/"), "redirect-foreign");
  assert.equal(classify(APP + "/favicon.ico", 302, "/api/auth/login"), "redirect-official");
  assert.equal(classify(APP + "/api/advertisers/me", 401), "protected");
  assert.equal(classify(APP + "/operations", 503), "closed");
  assert.equal(classify(APP + "/nope.html", 404), "missing");
  assert.equal(classify("https://bliss-bot-production-5eb8.up.railway.app/", 200), "railway-host-link");
  assert.equal(classify("https://www.linkedin.com/company/x", 200), "external");
  assert.equal(classify("https://alphacreativecontent.com/", 200), "public");
});

test("launch criteria flag banner, disabled links, dead and Railway links, but accept sign-in and public", () => {
  const p = launchProblems({ banner: true, links: [
    { text: "Services", href: null, disabled: true },
    { text: "Ops", target: APP + "/operations", cls: "closed" },
    { text: "Old", target: "https://bliss-bot-production-5eb8.up.railway.app/", cls: "railway-host-link" },
    { text: "Sign in", target: APP + "/api/auth/login", cls: "sign-in" },
    { text: "Home", target: APP + "/", cls: "public" },
    { text: "Account", target: APP + "/api/advertisers/me", cls: "protected" },
  ] });
  assert.equal(p.length, 4);
  assert.match(p[0], /banner/); assert.match(p[1], /disabled link/); assert.match(p[2], /closed/); assert.match(p[3], /railway-host-link/);
});
