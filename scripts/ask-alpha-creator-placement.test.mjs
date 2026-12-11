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
// Guided placement dispatch precedes guided creator topics and excludes Starter questions.
// Consented explanatory questions bypass both guided branches; authoritative facts remain local.
const dispatch=js.indexOf("} else if (isAskAlphaCreatorPlacementQuestion(cleaned) && !/\\$149|starter/i.test(cleaned) && !askAlphaCanExplainWithAi(cleaned)) {");
const creatorDispatch=js.indexOf("} else if (askAlphaCreatorTopic(cleaned) && !askAlphaCanExplainWithAi(cleaned)) {");
assert.ok(dispatch>0&&creatorDispatch>dispatch);
const routing=vm.createContext({askAlphaLive:true,askAlphaAiConsent:{checked:true},askAlphaSessionId:"fixture",askAlphaCreatorTopic:ctx.askAlphaCreatorTopic});
vm.runInContext(slice("function askAlphaCommercialIntent(","async function askAlphaCatalogAnswer(")+slice("function isAskAlphaAuthoritativeQuestion(","async function sendAskAlpha("),routing);
assert.equal(routing.askAlphaCanExplainWithAi(yes[0]),true);
assert.equal(routing.askAlphaCanExplainWithAi("What is the price for a creator placement?"),false);
assert.equal(routing.askAlphaCanExplainWithAi("Can I book a creator now?"),false);
routing.askAlphaAiConsent.checked=false;
assert.equal(routing.askAlphaCanExplainWithAi(yes[0]),false);
routing.askAlphaAiConsent.checked=true;
routing.askAlphaLive=false;
assert.equal(routing.askAlphaCanExplainWithAi(yes[0]),false);
console.log("ASK_ALPHA_CREATOR_PLACEMENT_PASS");
