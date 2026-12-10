"use strict";
// Offline tests for the browser navigation classifier (no network, no browser).
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { classify, launchProblems, followOfficial, isProbeable } = require("./app-domain-browser-navigation.cjs");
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

test("official 301/307/308 redirects are followed (bounded) to the final destination; IdP and foreign are not fetched", async () => {
  const map = {
    [APP + "/join-advertiser.html"]: { status: 308, location: "https://alphacreativecontent.com/join-advertiser.html" },
    "https://alphacreativecontent.com/join-advertiser.html": { status: 200, location: null },
    [APP + "/api/auth/login"]: { status: 302, location: "https://giujjtscdvtpyjpnceag.supabase.co/auth/v1/authorize?x" },
    [APP + "/loop"]: { status: 301, location: APP + "/loop" },
    [APP + "/out"]: { status: 307, location: "https://evil.example.test/" },
  };
  const fetched = [];
  const get = async u => { fetched.push(u); return map[u]; };
  const a = await followOfficial(get, APP + "/join-advertiser.html");
  assert.equal(a.status, 200); assert.equal(a.hops, 1); assert.equal(classify(a.url, a.status, a.location), "public");
  const b = await followOfficial(get, APP + "/api/auth/login");
  assert.equal(classify(b.url, b.status, b.location), "sign-in");
  const c = await followOfficial(get, APP + "/loop");
  assert.equal(c.hops, 3);
  const d = await followOfficial(get, APP + "/out");
  assert.equal(classify(d.url, d.status, d.location), "redirect-foreign");
  assert.ok(!fetched.some(u => /supabase|evil/.test(u)), "IdP and foreign hosts are never fetched");
  assert.equal(classify(APP + "/x", 308, "https://alphacreativecontent.com/x"), "redirect-official");
});

test("only official and Railway hosts are probeable", () => {
  assert.ok(isProbeable(APP + "/"));
  assert.ok(isProbeable("https://www.alphacreativecontent.com/"));
  assert.equal(isProbeable("https://www.linkedin.com/company/x"), false);
  assert.equal(isProbeable("https://giujjtscdvtpyjpnceag.supabase.co/"), false);
});
