"use strict";
// Concise notices keep operational boundaries visible and preserve all text.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.resolve(__dirname, "../frontend/operations/notice.js"), "utf8");
function node(tag) {
  return { tag, className: "", dataset: {}, children: [], _text: "",
    set textContent(v) { this._text = String(v); this.children = []; },
    get textContent() { return this._text + this.children.map(c => c.textContent).join(""); },
    append(...nodes) { this.children.push(...nodes); } };
}
function load(withDocument = true) {
  const ctx = { window: {} };
  if (withDocument) ctx.document = { createElement: node, createTextNode: t => ({ textContent: t }) };
  vm.runInNewContext(source, ctx);
  return ctx;
}
const long = "One evidence id is one package. Upload stays NOT_CONNECTED until a shared drive is configured. Retrieval stays NOT_RUN "
  + "until that drive exists. Nothing is sent. Delivery remains NOT_SENT and no payment, outreach or release is started here.";

test("late boundaries remain visible, including delivery, payment, outreach and release", () => {
  const ctx = load(); const el = node("p");
  ctx.setNotice(el, long);
  assert.equal(el._text, long);
  assert.equal(el.children.length, 0);
  assert.equal(ctx.window.setNotice, ctx.setNotice);
});

test("only optional trailing guidance folds; dotted versions and decimal text are retained", () => {
  const ctx = load(); const el = node("p");
  const head = "The dashboard shows the latest v1.2 report with 3.5 example points. Read the overview to understand the display. Never start payment here.";
  const tail = " The chart uses a monthly view with a detailed category legend. The table groups rows by month and includes an example.";
  ctx.setNotice(el, head + tail);
  assert.equal(el._text, head + " ");
  const more = el.children[0];
  assert.equal(more.tag, "details"); assert.equal(more.className, "note-more");
  assert.equal(more.children[0].textContent, "More");
  assert.equal(more.children[1].textContent, tail);
  assert.equal(el.dataset.fullNotice, head + tail);
  assert.equal(el._text.trimEnd() + more.children[1].textContent, head + tail);
  ctx.setNotice(el, "Short notice.");
  assert.equal(el.children.length, 0);
  assert.equal(el.dataset.fullNotice, undefined);
});

test("short notices, two-sentence notices, empty values and no-DOM contexts stay plain text", () => {
  const ctx = load();
  for (const text of ["Green does not send.", "A first sentence here. A second one there.", "", undefined, null]) {
    const el = node("p"); ctx.setNotice(el, text);
    assert.equal(el.children.length, 0); assert.equal(el._text, String(text ?? ""));
  }
  const bare = load(false); const el = node("p"); bare.setNotice(el, long);
  assert.equal(el.children.length, 0); assert.equal(el._text, long);
  assert.doesNotThrow(() => ctx.setNotice(null, long));
});

test("every boundary notice writer uses setNotice with a plain-text fallback", () => {
  const dir = path.resolve(__dirname, "../frontend/operations");
  const html = fs.readFileSync(path.join(dir, "index.html"), "utf8");
  assert.ok(html.indexOf("/operations/notice.js") < html.indexOf("/operations/app.js"), "notice.js loads before the view scripts");
  for (const f of ["creative", "fuel", "hosted", "ledger", "metrics", "models", "routes", "week", "discovery", "handoff",
    "learning", "measure", "rotation", "tempo", "academy"]) {
    const js = fs.readFileSync(path.join(dir, f + ".js"), "utf8");
    assert.doesNotMatch(js, /\$\("#[a-z-]+-notice"\)\.textContent =/, f);
    assert.match(js, /typeof setNotice === "function" \? setNotice : \(el, t\) => \{ el\.textContent = t; \}/, f);
  }
});
