import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// Ask Alpha order-status questions are answered locally, route only to the authorized dashboard,
// never reach the AI provider and never state an order or payment status.
const js=readFileSync("frontend/public/wedding-planner.js","utf8");
const slice=(from,to)=>{const a=js.indexOf(from),b=js.indexOf(to,a);assert.ok(a>=0&&b>a,from);return js.slice(a,b);};
const actions=slice("const askAlphaActions = Object.freeze({","// Explicit visual creation intent");
const fns=slice("function isAskAlphaOrderStatusQuestion(","// Commercial facts come from the existing published service catalog");
for(const path of ["/advertiser-dashboard.html","/index.html"]){
  const ctx=vm.createContext({location:{pathname:path}});
  vm.runInContext(actions.replace("const askAlphaActions","var askAlphaActions")+fns,ctx);
  for(const q of ["Where is my order?","What is my payment status?","Did my payment go through?","When will I receive my video?","estado de mi pedido","comanda mea"])
    assert.equal(ctx.isAskAlphaOrderStatusQuestion(q),true,q);
  for(const q of ["How much is the Starter Package?","I am a creator","What is Alpha?"])
    assert.equal(ctx.isAskAlphaOrderStatusQuestion(q),false,q);
  const r=ctx.askAlphaOrderStatusAnswer();
  assert.match(r.answer,/cannot see, change or confirm any order or payment/);
  assert.doesNotMatch(r.answer,/\b(?:paid|confirmed|delivered)\b(?! or)/i);
  assert.ok(r.actions.every(a=>Object.values(ctx.askAlphaActions).includes(a)));
  assert.ok(r.actions.some(a=>a.href==="/advertiser-dashboard.html#draft-panel"));
  if(path==="/index.html")assert.ok(r.actions.some(a=>a.href==="/advertiser-login.html"));
}
// Routed before the live AI and catalog branches.
const send=js.slice(js.indexOf("async function sendAskAlpha("));
assert.ok(send.indexOf("isAskAlphaOrderStatusQuestion(cleaned)")<send.indexOf("askAlphaCommercialIntent(cleaned)"));
assert.ok(send.indexOf("isAskAlphaOrderStatusQuestion(cleaned)")<send.indexOf("askAlphaLive"));
console.log("ASK_ALPHA_ORDER_STATUS_PASS: local answer, dashboard routing, no provider call, no status claims");
