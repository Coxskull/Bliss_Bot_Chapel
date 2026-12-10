import assert from "node:assert/strict";
import { test } from "node:test";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import vm from "node:vm";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const read = path => readFileSync(resolve(root, path), "utf8");
const navigation = createRequire(import.meta.url)("../frontend/public/launch-navigation.js");
const guide = read("frontend/public/wedding-planner.js");
const validator = guide.slice(guide.indexOf("const askAlphaTierNames"), guide.indexOf("function askAlphaCatalogLines"))
  + guide.slice(guide.indexOf("function askAlphaValidCatalog"), guide.indexOf("async function askAlphaRealEstateAnswer"));
const ui = read("frontend/public/public-catalog.js");
const baseProduct = {
  productId: "ARE-P01", version: "V1", tier: "PREMIUM", exclusivity: "SHARED",
  maximumAdvertisers: 1, lifecycle: "DRAFT", offeredForSale: false, description: "Catalog format",
  geometryStatus: "GEOMETRY_VERIFIED", canvasWidth: 1920, canvasHeight: 1080,
  advertisingArea: 576000, coverageBasisPoints: 2778,
  slots: [{ slotId: "LEFT_VERTICAL", x: 0, y: 0, width: 320, height: 1080 },
    { slotId: "BOTTOM_FULL", x: 320, y: 900, width: 1280, height: 180 }],
};
const catalog = {
  schema: "alpha.advertising-real-estate-catalog/v1", status: "OK", observedAtUtc: "2026-12-10T12:00:00Z",
  products: [baseProduct, { ...baseProduct, productId: "ARE-E01", tier: "EXCLUSIVE",
    geometryStatus: "GEOMETRY_UNRECORDED", canvasWidth: null, canvasHeight: null,
    advertisingArea: null, coverageBasisPoints: null,
    slots: baseProduct.slots.map(slot => ({ slotId: slot.slotId, x: null, y: null, width: null, height: null })) }],
  pricing: "INDIVIDUALLY_QUOTED_NO_PUBLIC_PRICE", availability: "REQUIRES_REVIEW",
  booking: "NOT_AVAILABLE_FROM_THIS_CATALOG", creatorIdentities: false, modelCalls: 0, notice: "Format catalog only",
};
class Node {
  constructor() { this.children = []; this.attributes = {}; this.listeners = {}; this.value = ""; this.disabled = false; this.text = ""; }
  set textContent(value) { this.text = String(value); this.children = []; }
  get textContent() { return this.text + this.children.map(child => child.textContent).join(" "); }
  append(...nodes) { this.children.push(...nodes); }
  replaceChildren(...nodes) { this.text = ""; this.children = nodes; }
  setAttribute(name, value) { this.attributes[name] = String(value); }
  addEventListener(name, listener) { this.listeners[name] = listener; }
  fire(name) { return this.listeners[name]?.(); }
}
const response = (body = catalog, status = 200, type = "application/json") => ({
  ok: status >= 200 && status < 300, headers: { get: () => type },
  text: async () => typeof body === "string" ? body : JSON.stringify(body),
});
const flush = async () => { for (let i = 0; i < 4; i++) await new Promise(resolve => setImmediate(resolve)); };
function mount(fetchImpl = async () => response(), { corporate = true, dependency = true } = {}) {
  const ids = ["public-placement-catalog", "catalog-status", "catalog-products", "catalog-search", "catalog-tier", "catalog-sort", "catalog-refresh", "catalog-observed"];
  const nodes = Object.fromEntries(ids.map(id => [id, new Node()]));
  nodes["catalog-tier"].value = "all";
  nodes["catalog-sort"].value = "reference";
  const requests = [];
  const context = vm.createContext({
    document: { querySelector: selector => nodes[selector.slice(1)] ?? null,
      createElement: () => new Node(), createElementNS: () => new Node() },
    AbortController, setTimeout, clearTimeout, Date,
    addEventListener: () => {},
    fetch: async (url, options) => { requests.push({ url, options }); return fetchImpl(url, options); },
    alphaLaunchHref: href => navigation.href(href,
      corporate ? "https://alphacreativecontent.com" : "https://app.alphacreativecontent.com",
      "https://app.alphacreativecontent.com", corporate),
  });
  context.window = context;
  if (dependency) vm.runInContext(validator, context);
  vm.runInContext(ui, context);
  return { nodes, requests, context };
}
test("real entry renders sourced geometry, no invented availability, and credential-free official-host GET", async () => {
  const { nodes, requests } = mount();
  await flush();
  assert.equal(requests[0].url, "https://app.alphacreativecontent.com/api/public/advertising-real-estate/catalog");
  assert.equal(requests[0].options.method, "GET");
  assert.equal(requests[0].options.credentials, "omit");
  assert.equal(requests[0].options.redirect, "error");
  assert.ok(!("body" in requests[0].options));
  assert.match(nodes["catalog-status"].textContent, /Showing 2 of 2 catalog formats/);
  assert.match(nodes["catalog-products"].textContent, /1920 × 1080.*27\.78%/);
  assert.match(nodes["catalog-products"].textContent, /not yet open for sale/);
  assert.match(nodes["catalog-products"].textContent, /Exact geometry is not verified/);
  assert.doesNotMatch(nodes["catalog-products"].textContent, /available now|in stock|\$|revenue/i);
  const verifiedCard = nodes["catalog-products"].children.find(card => card.textContent.includes("ARE-P01"));
  const svg = verifiedCard.children.find(child => child.attributes.role === "img");
  assert.equal(svg.attributes.viewBox, "0 0 1920 1080");
  assert.deepEqual(svg.children.map(rect => rect.attributes), [
    { x: "0", y: "0", width: "320", height: "1080" },
    { x: "320", y: "900", width: "1280", height: "180" },
  ]);
  assert.equal(nodes["public-placement-catalog"].attributes["aria-busy"], "false");
});
test("search, tier and sorting are local, including empty matches", async () => {
  const { nodes, requests } = mount();
  await flush();
  nodes["catalog-search"].value = "ARE-P01";
  nodes["catalog-search"].fire("input");
  assert.match(nodes["catalog-status"].textContent, /Showing 1 of 2/);
  nodes["catalog-tier"].value = "EXCLUSIVE";
  nodes["catalog-tier"].fire("change");
  assert.match(nodes["catalog-products"].textContent, /No catalog formats match/);
  nodes["catalog-search"].value = "";
  nodes["catalog-tier"].value = "all";
  nodes["catalog-sort"].value = "tier";
  nodes["catalog-sort"].fire("change");
  assert.match(nodes["catalog-products"].children[0].textContent, /ARE-E01/);
  assert.equal(requests.length, 1, "filters must not send visitor input");
});
test("app origin uses its existing same-origin endpoint", async () => {
  const { requests } = mount(undefined, { corporate: false });
  await flush();
  assert.equal(requests[0].url, "/api/public/advertising-real-estate/catalog");
});
test("failed refresh removes stale formats and leaves an explicit retry control", async () => {
  let calls = 0;
  const { nodes } = mount(async () => ++calls === 1 ? response() : response({}, 503));
  await flush();
  assert.equal(nodes["catalog-products"].children.length, 2);
  await nodes["catalog-refresh"].fire("click");
  assert.equal(nodes["catalog-products"].children.length, 0);
  assert.match(nodes["catalog-status"].textContent, /could not be verified/);
  assert.equal(nodes["catalog-search"].disabled, true);
  assert.equal(nodes["catalog-refresh"].disabled, false);
});
test("invalid projection, wrong content type, empty products and oversized body fail closed", async () => {
  for (const result of [
    response({ ...catalog, pricing: "FROM_99_USD" }),
    response({ ...catalog, products: [] }),
    response({ ...catalog, products: [{ ...baseProduct, price: 99 }] }),
    response({ ...catalog, products: [{ ...baseProduct, coverageBasisPoints: 2779 }] }),
    response(catalog, 200, "text/html"),
    response("x".repeat(20001)),
  ]) {
    const { nodes } = mount(async () => result);
    await flush();
    assert.equal(nodes["catalog-products"].children.length, 0);
    assert.match(nodes["catalog-status"].textContent, /could not be verified/);
  }
});
test("overlapping refreshes cannot render a late older response", async () => {
  const resolvers = [];
  const { nodes } = mount(() => new Promise(resolve => resolvers.push(resolve)));
  const latest = nodes["catalog-refresh"].fire("click");
  await flush();
  resolvers[1](response({ ...catalog, products: [baseProduct] }));
  await latest;
  resolvers[0](response());
  await flush();
  assert.match(nodes["catalog-status"].textContent, /Showing 1 of 1/);
});
test("missing shared validation never performs a request", async () => {
  const { nodes, requests } = mount(undefined, { dependency: false });
  await flush();
  assert.equal(requests.length, 0);
  assert.match(nodes["catalog-status"].textContent, /could not be verified/);
});
test("page, build and exact gate wire the genuine client without changing business routes", () => {
  const page = read("frontend/public/services.html");
  assert.ok(page.indexOf('src="/wedding-planner.js"') < page.indexOf('src="/public-catalog.js"'));
  for (const id of ["public-placement-catalog", "catalog-search", "catalog-tier", "catalog-sort", "catalog-refresh"]) assert.ok(page.includes(`id="${id}"`), id);
  assert.match(read("scripts/build-vercel-portal.mjs"), /copyFile\(resolve\(source, 'public-catalog\.js'\)/);
  assert.match(read("Bliss.Api/Runtime/PublicAdvertiserRegistrationGate.cs"), /"\/public-catalog\.js"/);
  assert.match(read("frontend/public/alpha-brand-system.css"), /prefers-reduced-motion:\s*reduce/);
  assert.doesNotMatch(ui, /innerHTML|localStorage|sessionStorage|method:\s*["']POST/);
});
