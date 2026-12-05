import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// Ask Alpha Starter links suggest one allowlisted market only when exactly one is named,
// and every market link must be one the intake form actually prefills.
const js=readFileSync("frontend/public/wedding-planner.js","utf8");
const intake=readFileSync("frontend/public/alpha-intake.js","utf8");
const slice=(from,to)=>{const a=js.indexOf(from),b=js.indexOf(to,a);assert.ok(a>=0&&b>a,from);return js.slice(a,b);};
const ctx=vm.createContext({});
vm.runInContext(slice("const askAlphaActions = Object.freeze({","// Explicit visual creation intent")
  .replace("const askAlphaActions","var askAlphaActions").replace("const askAlphaStarterMarketActions","var askAlphaStarterMarketActions")
  +slice("function askAlphaCommercialIntent(","async function askAlphaCatalogAnswer("),ctx);
const cases=[
  ["How much is the Starter Package for my cafe in Manila?","MANILA"],
  ["Starter package price, I'm in the Philippines","MANILA"],
  ["¿Cuánto cuesta el paquete starter en Medellín?","MEDELLIN"],
  ["Cât costă pachetul starter în București?","BUCHAREST"],
  ["starter package for a shop in Kuala Lumpur","KUALA_LUMPUR"],
  ["Starter package República Dominicana","SANTO_DOMINGO"],
  ["starter package Lisboa","LISBON"],["starter package Vilnius","VILNIUS"],["starter package Madrid","MADRID"],
  ["How much is the Starter Package?",null],
  ["Starter package for Manila and Madrid",null],
  ["Starter package in Jakarta",null],
  ["Starter package for my romanian-style bakery",null]];
for(const [q,market] of cases){
  assert.equal(ctx.askAlphaStarterMarket(q),market,q);
  const action=ctx.askAlphaStarterAction(q);
  if(market){assert.equal(action,ctx.askAlphaStarterMarketActions[market]);assert.equal(action.href,"/join-advertiser.html?service=starter&market="+market);}
  else assert.equal(action,ctx.askAlphaActions.starter,q);
}
// Every suggested market must be one the intake form accepts for prefill; links carry nothing else.
const prefill=intake.match(/const defaults = \{([^}]+)\}/);assert.ok(prefill);
for(const [code,action] of Object.entries(ctx.askAlphaStarterMarketActions)){
  assert.match(prefill[1],new RegExp("\\b"+code+":"),code);
  assert.ok(Object.isFrozen(action));
  assert.deepEqual([...new URL(action.href,"https://x.test").searchParams.keys()],["service","market"]);
}
// Market wording never changes intent routing; refunds/privacy stay out of the catalog lane.
assert.equal(ctx.askAlphaCommercialIntent("Starter package in Manila"),"starter");
assert.equal(ctx.askAlphaCommercialIntent("refund for my Manila starter package"),null);
// Render allowlist accepts the market actions.
assert.match(js,/Object\.values\(askAlphaStarterMarketActions\)\.includes\(action\)/);
console.log("ask-alpha-starter-market: ok");
