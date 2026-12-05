import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// Ask Alpha creator assistance: local, localized answers from published creator pages; allowlisted actions;
// no earnings/placement/verification promises; no collisions with order, privacy, refund or buyer intents.
const js=readFileSync("frontend/public/wedding-planner.js","utf8");
const slice=(from,to)=>{const a=js.indexOf(from),b=js.indexOf(to,a);assert.ok(a>=0&&b>a,from);return js.slice(a,b);};
const ctx=vm.createContext({});
vm.runInContext(slice("const askAlphaActions = Object.freeze({","// Explicit visual creation intent").replace("const askAlphaActions","var askAlphaActions")
  +slice("function isAskAlphaOrderStatusQuestion(","function askAlphaOrderStatusAnswer()")
  +slice("function askAlphaLanguage(","// Commercial facts come from the existing published service catalog").replace("const askAlphaCreatorAnswers","var askAlphaCreatorAnswers")
  +slice("function askAlphaCommercialIntent(","function askAlphaGuideActions("),ctx);
const cases=[
  ["How do I join as a creator?","join","en"],["As a podcaster, how much can I earn?","earnings","en"],
  ["What is my creator account status?","review","en"],["Where is the creator login?","signin","en"],
  ["What ad slots go on a streamer's channel?","placements","en"],
  ["¿Cómo me registro como creador?","join","es"],["¿Cuánto gano como creador?","earnings","es"],
  ["Cum mă înscriu ca creator?","join","ro"],["Cât câștig ca creator?","earnings","ro"]];
for(const [q,topic,lang] of cases){
  assert.equal(ctx.askAlphaCreatorTopic(q),topic,q);assert.equal(ctx.askAlphaLanguage(q),lang,q);
  const r=ctx.askAlphaCreatorAnswer(topic,lang);
  assert.equal(r.answer,ctx.askAlphaCreatorAnswers[lang][topic]);
  assert.ok(r.actions.length>0&&r.actions.every(a=>Object.values(ctx.askAlphaActions).includes(a)),q);
}
// Intent collisions: buyer pricing, privacy, refund/dispute and plain advertiser questions are not creator help.
for(const q of ["How much does it cost to advertise with a creator?","Can I hire a streamer for my brand?","As a creator, how do I delete my data?",
  "I want a refund as a creator","Creator privacy notice","How much is the Starter Package?","Where is my order?","I run a hotel","Is this accurate?"])
  assert.equal(ctx.askAlphaCreatorTopic(q),null,q);
assert.equal(ctx.askAlphaCommercialIntent("How much does it cost to advertise with a creator?"),"pricing");
// Account/review status is not an advertiser order; advertiser order status stays unambiguous.
assert.equal(ctx.isAskAlphaOrderStatusQuestion("What is my creator account status?"),false);
assert.equal(ctx.isAskAlphaOrderStatusQuestion("status of my creator account"),false);
assert.equal(ctx.isAskAlphaOrderStatusQuestion("What is my order status?"),true);
assert.equal(ctx.isAskAlphaOrderStatusQuestion("When will I receive my video?"),true);
// No promises in any language.
for(const lang of ["en","es","ro"])for(const [topic,text] of Object.entries(ctx.askAlphaCreatorAnswers[lang]))
  assert.doesNotMatch(text,/you will earn|guaranteed to|is approved|will be verified|ganarás|vei câștiga/i,lang+" "+topic);
// Published-page claims the answers rely on.
const account=readFileSync("frontend/public/creator-account.html","utf8"),inquiry=readFileSync("frontend/public/join-creator.html","utf8");
assert.match(account,/manual review/);assert.match(account,/password goes directly to Supabase Auth/);
assert.match(inquiry,/not a verified account or a guarantee of paid brand work/);
// Routing order: advertiser order status first, then creator help, both before the catalog and live AI branches.
const send=js.slice(js.indexOf("async function sendAskAlpha("));
assert.ok(send.indexOf("isAskAlphaOrderStatusQuestion(cleaned)")<send.indexOf("askAlphaCreatorTopic(cleaned)"));
assert.ok(send.indexOf("askAlphaCreatorTopic(cleaned)")<send.indexOf("askAlphaCommercialIntent(cleaned)"));
assert.ok(send.indexOf("askAlphaCreatorTopic(cleaned)")<send.indexOf("askAlphaLive"));
console.log("ASK_ALPHA_CREATOR_PASS: localized EN/ES/RO answers, intent collisions, allowlisted actions, no promises, no provider call");
