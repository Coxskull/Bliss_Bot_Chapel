// AGM-015 T02: runtime behaviour of the advertiser budget panel against stubbed same-origin endpoints. Exact decimal
// input, own saved campaign scope, CSRF, idempotent retry, exact minor-unit display, unavailable-store handling, and no
// price, default currency or conversion anywhere in the page.
import test from "node:test";
import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";

const source = readFileSync(new URL("../frontend/public/advertiser-campaign-budget.js", import.meta.url), "utf8");
const html = readFileSync(new URL("../frontend/public/advertiser-dashboard.html", import.meta.url), "utf8");
const A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", B = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
const settle = async () => { for (let i = 0; i < 30; i++) await Promise.resolve(); };
const reply = (status, body) => ({ok: status >= 200 && status < 300, status, json: async () => body});
const budget = (over = {}) => ({id: "cccccccc-cccc-4ccc-8ccc-cccccccccccc", opportunityId: "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
  marketCountry: "PH", campaignId: A, amountMinor: 606967, currency: "PHP", currencyExponent: 2,
  statedAt: "2026-12-13T00:00:00Z", source: "ADVERTISER_BUDGET_STATEMENT", ...over});

function fixture({budgetGet = () => reply(200, {stated: false}), post = () => new Promise(() => {})} = {}) {
  const gets = [], posts = [], events = {};
  let keys = 0;
  const node = () => ({hidden: false, disabled: false, value: "", textContent: "", children: [],
    appendChild(c) { this.children.push(c); }, replaceChildren() { this.children = []; },
    addEventListener(type, fn) { this[type] = fn; }});
  const ids = ["budget-panel", "budget-form", "budget-campaign", "budget-amount", "budget-currency", "budget-market", "budget-save",
    "budget-status", "budget-current", "profile-panel"];
  const nodes = Object.fromEntries(ids.map(id => [id, node()]));
  nodes["budget-form"].reset = () => { nodes["budget-amount"].value = ""; nodes["budget-currency"].value = ""; };
  vm.runInNewContext(source, {
    document: {getElementById: id => nodes[id], createElement: node, addEventListener: (t, fn) => { events[t] = fn; }},
    crypto: {randomUUID: () => ["11111111-1111-4111-8111-111111111111", "22222222-2222-4222-8222-222222222222"][keys++] ?? "33333333-3333-4333-8333-333333333333"},
    fetch: async (url, options = {}) => {
      assert.equal(options.credentials, "same-origin");
      assert.equal(options.cache, "no-store");
      if (options.method === "POST") {
        assert.equal(url, "/api/advertisers/my-campaign-drafts/budget");
        assert.equal(options.headers["X-CSRF-TOKEN"], "fixture-csrf");
        posts.push(JSON.parse(options.body));
        return post(posts.at(-1));
      }
      gets.push(url);
      if (url === "/api/auth/session") return reply(200, {isAuthenticated: true, csrfToken: "fixture-csrf"});
      if (url === "/api/advertisers/my-campaign-drafts")
        return reply(200, [{campaignId: A, name: "Launch", brief: "b", status: "DRAFT", createdAt: "2026-12-01T00:00:00Z"},
          {campaignId: B, name: "Second", brief: "b", status: "DRAFT", createdAt: "2026-12-02T00:00:00Z"}]);
      assert.match(url, /^\/api\/advertisers\/my-campaign-drafts\/budget\?campaignId=[0-9a-f-]{36}$/);
      return budgetGet(url);
    }
  });
  const submit = () => nodes["budget-form"].submit({preventDefault() {}});
  return {nodes, gets, posts, events, submit};
}

test("loads own saved campaigns and reads the budget for the selected campaign only", async () => {
  const h = fixture();
  await settle();
  assert.equal(h.nodes["budget-panel"].hidden, false);
  assert.deepEqual(h.nodes["budget-campaign"].children.map(o => o.value), [A, B]);
  assert.ok(h.gets.includes(`/api/advertisers/my-campaign-drafts/budget?campaignId=${A}`));
  assert.equal(h.nodes["budget-current"].textContent, "No budget stated for this campaign yet.");
  assert.equal(h.nodes["budget-save"].disabled, false);
});

test("saves an exact decimal in the stated currency with CSRF and shows the exact stored amount", async () => {
  const h = fixture({post: body => reply(201, {budget: budget({campaignId: body.campaignId}), replay: false})});
  await settle();
  h.nodes["budget-amount"].value = " 6069.67 ";
  h.nodes["budget-currency"].value = "php";
  h.nodes["budget-market"].value = "ph";
  await h.submit(); await settle();
  assert.deepEqual(h.posts, [{campaignId: A, amount: "6069.67", currency: "PHP", marketCountry: "PH", idempotencyKey: "11111111-1111-4111-8111-111111111111"}]);
  assert.match(h.nodes["budget-current"].textContent, /^Current budget for this campaign: 6,069\.67 PHP \(market PH, stated .+\)\. It never sets a price\.$/);
  assert.equal(h.nodes["budget-status"].textContent, "Budget saved. No quote, order or charge was created.");
});

test("an interrupted save retries with the same key; a changed amount gets a new key", async () => {
  let fail = true;
  const h = fixture({post: body => fail ? Promise.reject(Error("interrupted")) : reply(200, {budget: budget({campaignId: body.campaignId, amountMinor: 10100}), replay: true})});
  await settle();
  h.nodes["budget-amount"].value = "100"; h.nodes["budget-currency"].value = "PHP"; h.nodes["budget-market"].value = "PH";
  await h.submit(); await settle();
  assert.equal(h.nodes["budget-status"].textContent, "Unable to confirm the save. Submit the unchanged budget again.");
  await h.submit(); await settle();
  assert.equal(h.posts[0].idempotencyKey, h.posts[1].idempotencyKey);
  h.nodes["budget-amount"].value = "101";
  await h.submit(); await settle();
  assert.notEqual(h.posts[2].idempotencyKey, h.posts[0].idempotencyKey);
  fail = false;
  await h.submit(); await settle();
  assert.equal(h.posts[3].idempotencyKey, h.posts[2].idempotencyKey);
  assert.equal(h.nodes["budget-status"].textContent, "Budget already saved.");
});

test("inexact or unsupported input is refused locally and nothing is posted", async () => {
  const h = fixture();
  await settle();
  for (const [value, code, country] of [["1,000", "PHP", "PH"], ["1e3", "PHP", "PH"], ["-5", "PHP", "PH"], ["0", "PHP", "PH"],
    ["0.00", "PHP", "PH"], ["12.34567", "PHP", "PH"], ["100", "PH", "PH"], ["100", "P1P", "PH"], ["100", "PHP", ""], ["100", "PHP", "PHL"], ["100", "PHP", "P1"]]) {
    h.nodes["budget-amount"].value = value; h.nodes["budget-currency"].value = code; h.nodes["budget-market"].value = country;
    await h.submit(); await settle();
  }
  assert.equal(h.posts.length, 0);
});

test("server refusals and an unavailable store save nothing and say so", async () => {
  const h = fixture({post: () => reply(400, {error: "BUDGET_AMOUNT_NOT_EXACT_MINOR_UNITS"})});
  await settle();
  h.nodes["budget-amount"].value = "1500.5"; h.nodes["budget-currency"].value = "JPY"; h.nodes["budget-market"].value = "JP";
  await h.submit(); await settle();
  assert.equal(h.nodes["budget-status"].textContent, "That currency does not have that many decimal places. Nothing was saved.");

  const unavailable = fixture({budgetGet: () => reply(503, {error: "BUDGET_STATEMENTS_UNAVAILABLE"})});
  await settle();
  assert.equal(unavailable.nodes["budget-current"].textContent, "Budget saving is not available yet.");
  assert.equal(unavailable.nodes["budget-save"].disabled, true);
});

test("stored amounts display exactly from minor units for any exponent", async () => {
  for (const [stored, text] of [
    [budget({amountMinor: 150000000, currency: "IDR", marketCountry: "ID"}), "1,500,000.00 IDR"],
    [budget({amountMinor: 1500000, currency: "JPY", currencyExponent: 0, marketCountry: "JP"}), "1,500,000 JPY"],
    [budget({amountMinor: 1, currency: "KWD", currencyExponent: 3, marketCountry: "KW"}), "0.001 KWD"],
  ]) {
    const h = fixture({budgetGet: () => reply(200, {stated: true, budget: stored})});
    await settle();
    assert.ok(h.nodes["budget-current"].textContent.includes(": " + text + " "), h.nodes["budget-current"].textContent);
  }
  const ambiguous = fixture({budgetGet: () => reply(200, {})});
  await settle();
  assert.equal(ambiguous.nodes["budget-current"].textContent, "Unable to verify the saved budget. Refresh and try again.");
  const bad = fixture({budgetGet: () => reply(200, {stated: true, budget: budget({amountMinor: 1.5})})});
  await settle();
  assert.equal(bad.nodes["budget-current"].textContent, "Unable to verify the saved budget. Refresh and try again.");
});

test("signing out clears the panel; the page carries no price, default currency or conversion", async () => {
  const h = fixture();
  await settle();
  h.events["alpha-profile-cleared"]();
  assert.equal(h.nodes["budget-panel"].hidden, true);
  assert.equal(h.nodes["budget-campaign"].children.length, 0);
  assert.doesNotMatch(source, /\b(PHP|USD|IDR|EUR|JPY)\b|exchange|convert\(|innerHTML/);
  assert.match(html, /<script defer src="\/advertiser-campaign-budget\.js"><\/script>/);
  assert.match(html, /It never sets a price, applies no currency conversion, and creates no quote, order or charge\./);
});

test("a mismatched amount in a positive receipt remains unconfirmed and retries the exact key", async () => {
  let correct = false;
  const h = fixture({post: body => reply(200, {budget: budget({
    campaignId: body.campaignId, amountMinor: correct ? 12345 : 12346}), replay: true})});
  await settle();
  h.nodes["budget-amount"].value = "123.45"; h.nodes["budget-currency"].value = "PHP"; h.nodes["budget-market"].value = "PH";
  await h.submit(); await settle();
  assert.equal(h.nodes["budget-status"].textContent, "Unable to confirm the save. Submit the unchanged budget again.");
  assert.equal(h.nodes["budget-amount"].value, "123.45");
  assert.equal(h.nodes["budget-current"].textContent, "No budget stated for this campaign yet.");
  correct = true;
  await h.submit(); await settle();
  assert.equal(h.posts[0].idempotencyKey, h.posts[1].idempotencyKey);
  assert.equal(h.nodes["budget-status"].textContent, "Budget already saved.");
  assert.match(h.nodes["budget-current"].textContent, /123\.45 PHP/);
});

test("a positive receipt without an explicit boolean replay flag is not confirmed", async () => {
  const h = fixture({post: () => reply(201, {budget: budget({amountMinor: 10000})})});
  await settle();
  h.nodes["budget-amount"].value = "100"; h.nodes["budget-currency"].value = "PHP"; h.nodes["budget-market"].value = "PH";
  await h.submit(); await settle();
  assert.equal(h.nodes["budget-status"].textContent, "Unable to confirm the save. Submit the unchanged budget again.");
  assert.equal(h.nodes["budget-amount"].value, "100");
});

test("positive receipts verify exact exponent scaling including trailing zeroes and nonrepresentable fractions", async () => {
  for (const [value, code, country, exponent, amountMinor, ok] of [
    ["1500.00", "JPY", "JP", 0, 1500, true],
    ["0.0010", "KWD", "KW", 3, 1, true],
    ["10.001", "PHP", "PH", 2, 1000, false],
    ["90000000000000", "PHP", "PH", 2, 9000000000000000, true]
  ]) {
    const h = fixture({post: () => reply(201, {budget: budget({currency: code, currencyExponent: exponent, marketCountry: country, amountMinor}), replay: false})});
    await settle();
    h.nodes["budget-amount"].value = value; h.nodes["budget-currency"].value = code; h.nodes["budget-market"].value = country;
    await h.submit(); await settle();
    assert.equal(h.nodes["budget-status"].textContent, ok ? "Budget saved. No quote, order or charge was created." : "Unable to confirm the save. Submit the unchanged budget again.");
  }
});
