import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// Ask Alpha creator assistance: local answers from published creator pages, allowlisted actions,
// no earnings/placement/verification promises, routed before the catalog and live AI branches.
const js=readFileSync("frontend/public/wedding-planner.js","utf8");
const slice=(from,to)=>{const a=js.indexOf(from),b=js.indexOf(to,a);assert.ok(a>=0&&b>a,from);return js.slice(a,b);};
const ctx=vm.createContext({});
vm.runInContext(slice("const askAlphaActions = Object.freeze({","// Explicit visual creation intent").replace("const askAlphaActions","var askAlphaActions")
  +slice("function askAlphaCreatorTopic(","// Commercial facts come from the existing published service catalog"),ctx);
const cases={"How do I join as a creator?":"join","As a podcaster, how much can I earn?":"earnings","My creator account is pending review":"review",
  "Where is the creator login?":"signin","What ad slots go on a streamer's channel?":"placements","¿Cómo me registro como creador?":"join"};
for(const [q,t] of Object.entries(cases))assert.equal(ctx.askAlphaCreatorTopic(q),t,q);
for(const q of ["How much is the Starter Package?","Where is my order?","I run a hotel"])assert.equal(ctx.askAlphaCreatorTopic(q),null,q);
for(const t of new Set(Object.values(cases))){
  const r=ctx.askAlphaCreatorAnswer(t);
  assert.ok(r.actions.length>0&&r.actions.every(a=>Object.values(ctx.askAlphaActions).includes(a)),t);
  assert.doesNotMatch(r.answer,/\bguaranteed\b(?!.*not)|you will earn|approved|is verified/i,t);
}
assert.match(ctx.askAlphaCreatorAnswer("earnings").answer,/does not guarantee/);
const send=js.slice(js.indexOf("async function sendAskAlpha("));
assert.ok(send.indexOf("askAlphaCreatorTopic(cleaned)")<send.indexOf("askAlphaCommercialIntent(cleaned)"));
assert.ok(send.indexOf("askAlphaCreatorTopic(cleaned)")<send.indexOf("askAlphaLive"));
assert.ok(send.indexOf("isAskAlphaOrderStatusQuestion(cleaned)")<send.indexOf("askAlphaCreatorTopic(cleaned)"));
console.log("ASK_ALPHA_CREATOR_PASS: local creator answers, allowlisted actions, no promises, no provider call");
