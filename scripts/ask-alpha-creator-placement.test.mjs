import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// Ask Alpha: advertisers asking to advertise with creators get the matched-placement journey (quoted per placement,
// offer in the dashboard, exact acceptance, hold, payment arranged separately). Creator-side questions keep their route.
const js=readFileSync("frontend/public/wedding-planner.js","utf8");
const slice=(from,to)=>{const a=js.indexOf(from),b=js.indexOf(to,a);assert.ok(a>=0&&b>a,from);return js.slice(a,b);};
const ctx=vm.createContext({});
vm.runInContext(slice("const askAlphaActions = Object.freeze({","// Explicit visual creation intent").replace("const askAlphaActions","var askAlphaActions")
  +slice("function askAlphaLanguage(","// Commercial facts come from the existing published service catalog")
    .replace("const askAlphaCreatorAnswers","var askAlphaCreatorAnswers").replace("const askAlphaCreatorPlacementAnswers","var askAlphaCreatorPlacementAnswers"),ctx);
const yes=["How can I advertise my business with a creator?","I want to sponsor a YouTuber in Manila","Can I hire an influencer for my brand?",
  "¿Cómo puedo anunciar mi negocio con un creador?","Vreau publicitate cu un influencer pentru afacerea mea","book a podcaster for our product"];
const no=["How do creators get paid?","I am a creator, how do I advertise my channel slots?","Can creators work with brands?",
  "refund for my creator sponsorship","How do I join as a creator?","What is the Starter Package price?","creator sign in"];
for(const q of yes)assert.equal(ctx.isAskAlphaCreatorPlacementQuestion(q),true,q);
for(const q of no)assert.equal(ctx.isAskAlphaCreatorPlacementQuestion(q),false,q);
for(const [lang,q] of [["en",yes[0]],["es",yes[3]],["ro","Cum pot face publicitate cu un creator?"]]){
  assert.equal(ctx.askAlphaLanguage(q),lang,q);
  const r=ctx.askAlphaCreatorPlacementAnswer(lang);
  assert.equal(r.actions.length,2);assert.equal(r.actions[0],ctx.askAlphaActions.advertiser);assert.equal(r.actions[1],ctx.askAlphaActions.advertiserSignIn);
  // No invented number, availability or booking claim.
  assert.doesNotMatch(r.answer,/\d|\$|€/);
}
assert.match(ctx.askAlphaCreatorPlacementAnswer("en").answer,/no fixed public price/);
assert.match(ctx.askAlphaCreatorPlacementAnswer("en").answer,/Nothing is booked or charged until then/);
// Dispatch order: placement route precedes creator topics, and never takes Starter questions.
const dispatch=js.indexOf("} else if (isAskAlphaCreatorPlacementQuestion(cleaned) && !/\\$149|starter/i.test(cleaned)) {");
assert.ok(dispatch>0&&dispatch<js.indexOf("} else if (askAlphaCreatorTopic(cleaned)) {"));
console.log("ASK_ALPHA_CREATOR_PLACEMENT_PASS");
