import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { webcrypto } from "node:crypto";
import vm from "node:vm";

const source = readFileSync(new URL("../frontend/public/wedding-planner.js", import.meta.url), "utf8");
function node() {
  return { children: [], listeners: {}, value: "", disabled: false, hidden: true, checked: false, dataset: {},
    textContent: "", setAttribute() {}, append(...items) { this.children.push(...items); },
    addEventListener(name, fn) { (this.listeners[name] ??= []).push(fn); },
    fire(name) { for (const fn of this.listeners[name] ?? []) fn(); } };
}
function widget({ enabled = true, consent = true, provider = null } = {}) {
  const selectors = ["#ask-alpha", "#ask-alpha-input", "#ask-alpha-send", "#ask-alpha-thread",
    "#ask-alpha-ai-consent-panel", "#ask-alpha-ai-consent", "#ask-alpha-marketing-consent", "#ask-alpha-ai-status"];
  const nodes = Object.fromEntries(selectors.map(key => [key, node()]));
  nodes["#ask-alpha"].dataset.askAlphaAi = String(enabled);
  nodes["#ask-alpha-ai-consent"].checked = consent;
  const calls = [];
  const context = vm.createContext({ window: { crypto: webcrypto }, crypto: webcrypto,
    location: { pathname: "/index.html" }, URL, AbortController, AbortSignal, setTimeout, clearTimeout,
    document: { querySelector: key => nodes[key] ?? null, querySelectorAll: () => [], createElement: node },
    fetch: async (url, options) => {
      if (String(url).includes("/functions/v1/alpha-public-intake")) {
        calls.push(JSON.parse(options.body));
        return provider ? provider() : new Response(JSON.stringify({ status: "ANSWERED",
          answer: "Synthetic explanatory answer.", receipt_id: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa" }), { status: 200 });
      }
      return new Response("Catalog intentionally unavailable in this routing fixture", { status: 503 });
    }
  });
  vm.runInContext(source, context);
  return { calls, nodes, send: question => context.sendAskAlpha(question) };
}

test("ordinary consented creative, creator, placement and service questions use AI", async () => {
  for (const question of ["Explain advertising creative services", "How do creators join Alpha?",
    "Explain advertising real estate", "What placements can I use?", "Explain campaign planning and coordination",
    "¿Cómo me registro como creador?", "Cum mă înscriu ca creator?"]) {
    const { calls, nodes, send } = widget();
    await send(question);
    assert.equal(calls.length, 1, question);
    assert.equal(calls[0].message, question);
    assert.equal(calls[0].marketing_opt_in, false);
    assert.match(nodes["#ask-alpha-ai-status"].textContent, /AI request recorded/);
  }
});

test("AI emphasis renders as plain text without changing visitor text or receipt history", async () => {
  const answer = "ALPHA evaluates **brand and creator fit**.\n**Human\nreview** is required. Keep *literal* text and unmatched ** markers.";
  const { calls, nodes, send } = widget({provider: () =>
    new Response(JSON.stringify({status:"ANSWERED",answer,
      receipt_id:"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"}),{status:200})});
  await send("Explain **brand fit**");
  const bubbles = nodes["#ask-alpha-thread"].children;
  assert.equal(bubbles[0].children[1].textContent,"Explain **brand fit**");
  assert.equal(bubbles[1].children[1].textContent,
    "ALPHA evaluates brand and creator fit.\nHuman\nreview is required. Keep *literal* text and unmatched ** markers.");
  assert.match(nodes["#ask-alpha-ai-status"].textContent,/AI request recorded/);
  await send("Explain creators");
  assert.equal(calls[1].history[1].content,answer);
  assert.equal(calls.length,2);
});

test("AI reply rendering keeps HTML inert and preserves ordinary plain text", async () => {
  for (const answer of ["Already plain text.", "**<img src=x onerror=alert(1)>**"]) {
    const { nodes, send } = widget({provider: () =>
      new Response(JSON.stringify({status:"ANSWERED",answer,
        receipt_id:"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"}),{status:200})});
    await send("Explain creators");
    const text = nodes["#ask-alpha-thread"].children[1].children[1];
    assert.equal(text.textContent,answer.replaceAll("**",""));
    assert.equal(text.children.length,0);
  }
});

test("prices, own-account/order facts, human help and refunds stay authoritative", async () => {
  for (const question of ["What is the Starter Package?", "How do I request a customized proposal?", "What is the Starter Package price?", "What is my creator account status?",
    "Where is the creator login?", "As a creator, how much can I earn?", "What placements are available?",
    "Where is my order?", "Refund my Starter package", "Can I talk to a human?", "What is my account status?",
    "How is my chat history used?", "How do I change AI consent?", "estado de mi cuenta de creador"]) {
    const { calls, send } = widget();
    await send(question);
    assert.equal(calls.length, 0, question);
  }
});

test("source-off and no-consent modes remain local for explanatory questions", async () => {
  for (const options of [{ enabled: false }, { consent: false }]) {
    const { calls, send } = widget(options);
    await send("Explain advertising creative services");
    assert.equal(calls.length, 0);
  }
});

test("withheld and busy replies show truthful fallback without automatic retries", async () => {
  for (const [body,expected] of [
    [{error:"AI_ANSWER_WITHHELD"}, /accuracy and safety checks/],
    [{error:"AI_PROVIDER_BUSY",retry_after_seconds:5,provider_request_sent:false}, /No AI provider request was sent/],
    [{error:"AI_PROVIDER_BUSY",retry_after_seconds:2,provider_request_sent:true}, /previous request may have been processed/],
    [{error:"AI_PROVIDER_BUSY",retry_after_seconds:2}, /previous request may have been processed/]
  ]) {
    const { calls, nodes, send } = widget({provider: () =>
      new Response(JSON.stringify(body),{status:503})});
    await send("Explain advertising creative services");
    assert.equal(calls.length,1);
    assert.match(nodes["#ask-alpha-ai-status"].textContent,expected);
    assert.equal(nodes["#ask-alpha-send"].disabled,false);
    await send("Explain creators");
    assert.equal(calls.length,2);
    assert.equal(calls[1].history.some(h => h.role==="assistant" && h.content.includes("accuracy and safety")),false);
  }
});

test("more than 12 turns per session and 100 turns total remain usable, with bounded history", async () => {
  const { calls, nodes, send } = widget();
  for (let i = 0; i < 101; i++) await send("Explain advertising creative services");
  assert.equal(calls.length, 101);
  assert.ok(calls.every(c => c.history.length <= 4));
  assert.equal(nodes["#ask-alpha-input"].disabled, false);
  assert.equal(nodes["#ask-alpha-send"].disabled, false);
});

test("pending sends do not overlap; withdrawing consent suppresses late AI output", async () => {
  let resolve;
  const { calls, nodes, send } = widget({ provider: () => new Promise(r => { resolve = r; }) });
  const pending = send("Explain advertising creative services");
  await send("Explain creators");
  assert.equal(calls.length, 1);
  nodes["#ask-alpha-ai-consent"].checked = false;
  nodes["#ask-alpha-ai-consent"].fire("change");
  resolve(new Response(JSON.stringify({ status: "ANSWERED", answer: "LATE_REPLY",
    receipt_id: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa" }), { status: 200 }));
  await pending;
  assert.match(nodes["#ask-alpha-ai-status"].textContent, /AI consent changed/);
  assert.equal(nodes["#ask-alpha-send"].disabled, false);
});
