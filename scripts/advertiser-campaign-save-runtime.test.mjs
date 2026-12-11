import test from "node:test";
import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";

const source = readFileSync(new URL("../frontend/public/advertiser-campaign-drafts.js", import.meta.url), "utf8");
const key = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const response = (body, ok = true) => ({ok, json: async () => body});
const settle = async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); };

async function fixture() {
  const handlers = {}, posts = [], events = {};
  let resolvePost, rejectPost, readbackOk = true, generated = 0;
  const node = () => ({
    hidden: false, disabled: false, value: "", textContent: "", dataset: {},
    appendChild() {}, replaceChildren() {}, setAttribute() {},
    querySelectorAll: () => [],
    addEventListener(type, fn) { this[type] = fn; }
  });
  const ids = ["draft-panel", "draft-form", "draft-list", "draft-status", "draft-save",
    "draft-name", "draft-brief", "draft-tools", "draft-search", "draft-refresh",
    "draft-count", "draft-readback", "profile-panel"];
  const nodes = Object.fromEntries(ids.map(id => [id, node()]));
  nodes["draft-form"].reset = () => { nodes["draft-name"].value = ""; nodes["draft-brief"].value = ""; };
  vm.runInNewContext(source, {
    document: {
      getElementById: id => nodes[id],
      createElement: node,
      addEventListener: (type, fn) => { events[type] = fn; }
    },
    location: {hash: ""},
    URL: {revokeObjectURL() {}},
    crypto: {randomUUID: () => generated++ === 0 ? key : "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"},
    fetch: async (url, options = {}) => {
      assert.equal(options.credentials, "same-origin");
      assert.equal(options.cache, "no-store");
      if (options.method === "POST") {
        assert.equal(url, "/api/advertisers/my-campaign-drafts");
        assert.equal(options.headers["X-CSRF-TOKEN"], "fixture-csrf");
        posts.push(JSON.parse(options.body));
        return new Promise((resolve, reject) => { resolvePost = resolve; rejectPost = reject; });
      }
      if (url === "/api/auth/session") return response({isAuthenticated: true, csrfToken: "fixture-csrf"});
      assert.equal(url, "/api/advertisers/my-campaign-drafts");
      return response([], readbackOk);
    }
  });
  await settle();
  assert.equal(nodes["draft-save"].disabled, false);
  handlers.submit = () => nodes["draft-form"].submit({preventDefault() {}});
  return {nodes, posts, events, submit: handlers.submit,
    accept: () => resolvePost(response({campaignId: posts.at(-1).requestKey, status: "DRAFT"})),
    interrupt: () => rejectPost(Error("fixture transport interruption")),
    failReadback: () => { readbackOk = false; }};
}

function fill(h, name = "First draft", brief = "First brief") {
  h.nodes["draft-name"].value = name;
  h.nodes["draft-brief"].value = brief;
}

test("confirmed unchanged draft clears the form and reads back own drafts", async () => {
  const h = await fixture(); fill(h);
  const pending = h.submit(); h.accept(); await pending;
  assert.equal(h.nodes["draft-name"].value, "");
  assert.equal(h.nodes["draft-brief"].value, "");
  assert.match(h.nodes["draft-status"].textContent, /Draft saved/);
  assert.equal(h.nodes["draft-save"].disabled, false);
});

for (const field of ["draft-name", "draft-brief"]) {
  test(`confirmation preserves newer edits to ${field}`, async () => {
    const h = await fixture(); fill(h);
    const pending = h.submit();
    h.nodes[field].value = "Newer work";
    h.accept(); await pending;
    assert.equal(h.nodes[field].value, "Newer work");
    assert.match(h.nodes["draft-status"].textContent, /newer edits.*not saved/i);
    assert.equal(h.posts.length, 1);
    assert.equal(h.posts[0].name, "First draft");
    assert.equal(h.posts[0].brief, "First brief");
    const next = h.submit(); h.accept(); await next;
    assert.notEqual(h.posts[1].requestKey, h.posts[0].requestKey);
    assert.equal(h.posts[1][field === "draft-name" ? "name" : "brief"], "Newer work");
    assert.equal(h.nodes[field].value, "");
  });
}

test("unchanged transport retry reuses the request key and payload", async () => {
  const h = await fixture(); fill(h);
  let pending = h.submit(); h.interrupt(); await pending;
  assert.match(h.nodes["draft-status"].textContent, /Retry the unchanged draft/);
  pending = h.submit(); h.accept(); await pending;
  assert.deepEqual(h.posts[1], h.posts[0]);
});

test("overlapping submit does not create a second request", async () => {
  const h = await fixture(); fill(h);
  const pending = h.submit(); await h.submit();
  assert.equal(h.posts.length, 1);
  h.accept(); await pending;
});

test("cleared account suppresses a late save receipt", async () => {
  const h = await fixture(); fill(h);
  const pending = h.submit(); h.events["alpha-profile-cleared"]();
  h.accept(); await pending;
  assert.equal(h.nodes["draft-panel"].hidden, true);
  assert.equal(h.nodes["draft-status"].textContent, "");
  assert.equal(h.nodes["draft-save"].disabled, true);
});

test("failed readback keeps saving paused after a confirmed write", async () => {
  const h = await fixture(); fill(h); h.failReadback();
  const pending = h.submit(); h.accept(); await pending;
  assert.equal(h.nodes["draft-save"].disabled, true);
  assert.match(h.nodes["draft-readback"].textContent, /Saving is paused/);
});
