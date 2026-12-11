import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
const read=p=>readFileSync(new URL("../"+p,import.meta.url),"utf8");
const page=read("frontend/public/global-media.html");
const script=read("frontend/public/wedding-planner.js");
const build=read("scripts/build-vercel-portal.mjs");
const policy=read("frontend/public/alpha-privacy.html");
const header='https://bkutbglzivfdnoerigyb.supabase.co/functions/v1/alpha-public-intake';

for(const clause of [
  'data-ask-alpha-ai="false"',
  'id="ask-alpha-ai-consent-panel" hidden',
  'id="ask-alpha-ai-consent" type="checkbox"',
  'id="ask-alpha-marketing-consent" type="checkbox"',
  'id="ask-alpha-ai-status"'
]) assert.ok(page.includes(clause),"Public AI disclosure/consent source missing: "+clause);
assert.ok(!page.includes('id="ask-alpha-ai-consent" type="checkbox" checked'));
assert.ok(!page.includes('id="ask-alpha-marketing-consent" type="checkbox" checked'));
assert.ok(policy.includes('id="ask-alpha-ai"')&&policy.includes("AGM-ASK-ALPHA-AI-2026-11-08"));
for(const clause of [
  "askAlphaAiConsent?.checked",
  "askAlphaPending",
  "request_key:crypto.randomUUID()",
  'action:"ask_alpha"',
  'ai_processing_consent:true',
  'notice_version:"AGM-ASK-ALPHA-AI-2026-11-08"',
  "askAlphaHistory.slice(-4)",
  'credentials:"omit"',
  'result?.status === "ANSWERED"',
  "result.receipt_id",
  "askAlphaLive"
]) assert.ok(script.includes(clause),"Hosted browser contract missing: "+clause);
assert.ok(script.includes(header));
assert.ok(build.includes("process.env.ALPHA_ASK_ALPHA_FRONTEND_ENABLED === 'true'"));
assert.ok(build.includes("Ask Alpha AI consent/release controls missing"));
for(const sensitive of ["OPENAI_API_KEY","SUPABASE_SERVICE_ROLE_KEY","ALPHA_ASK_ALPHA_HASH_SECRET","localStorage","sessionStorage"])
 assert.ok(!script.includes(sensitive),"Secret or persistent chat state leaked to browser: "+sensitive);
console.log("TASK20_HOSTED_BROWSER_CONSENT_CONTRACT_PASS: default-off; separate opt-in; existing Edge endpoint; no browser secrets");

assert.ok(script.includes('response.status === 503 && result?.error === "AI_TEMPORARILY_UNAVAILABLE"'),"Operational hold must use the specific trusted status and code");
assert.ok(script.includes('appendAskAlphaMessage("guide",askAlphaAnswer(cleaned),askAlphaGuideActions(cleaned))'),"Local guidance must answer the actual question");
assert.ok(!script.includes('(result?.error || response.status)'),"Untrusted server errors must not be displayed directly");
assert.ok(script.includes("No AI provider request was sent. Guided help remains available."),"Known no-provider hold must be distinguished from an uncertain failure");

for(const href of ["/join-advertiser.html","/join-creator.html","/contact.html","/alpha-privacy.html","/privacy-request.html"]) {
 assert.ok(script.includes('href:"'+href+'"'),"Fixed guide action missing: "+href);
 assert.ok(read("frontend/public"+href).length>0,"Public destination missing: "+href);
}
assert.ok(script.includes('if (who === "guide" || who === "ai") for (const action of actions)'));
assert.ok(script.includes('appendAskAlphaMessage("ai",result.answer,askAlphaGuideActions(cleaned))'),"Verified AI answers must use the existing first-party inquiry actions derived from the visitor question");
assert.ok(script.includes('return [askAlphaActions.contact];'),"Support-only handoff must not direct users into sales");
assert.ok(!script.includes('askAlphaGuideActions(result.answer)'),"Provider text must not choose destinations");
assert.ok(script.includes("Object.values(askAlphaActions).includes(action)"));
assert.ok(!script.includes("when the commercial intake opens"));
assert.ok(!script.includes("once intake is available"));
assert.ok(script.includes("If you explicitly opt in to live AI"));
assert.ok(read("frontend/public/global-media.css").includes(".ask-alpha-action:focus-visible"));

// Consent withdrawal resets only future AI context; no claim that an in-flight provider request is canceled.
for (const clause of [
  'askAlphaAiConsent?.addEventListener("change"',
  'askAlphaConsentEpoch++',
  'askAlphaHistory.length = 0',
  'const consentEpoch = askAlphaConsentEpoch',
  'consentEpoch !== askAlphaConsentEpoch || !askAlphaAiConsent?.checked',
  'The original request may have been processed; no automatic retry was made.'
]) assert.ok(script.includes(clause),"AI consent withdrawal contract missing: "+clause);
assert.ok(script.indexOf('consentEpoch !== askAlphaConsentEpoch') < script.indexOf('appendAskAlphaMessage("ai",result.answer,askAlphaGuideActions(cleaned))'),"Late response must be checked before displaying AI output");

// Guided mode must not claim live AI; order support outranks generic pricing.
assert.ok(script.includes('live ? "Ask AI" : "Ask Alpha"'));
assert.ok(script.includes('askAlphaAiConsent.addEventListener("change", syncAskAlphaMode)'));
assert.ok(script.indexOf('if (has("refund", "dispute", "complaint"') < script.indexOf('if (has("price", "pricing"'));
assert.ok(script.includes("Ask Alpha cannot approve refunds, cancel orders or create a support case."));

assert.ok(page.includes('id="ask-alpha-illustration" data-image-enabled="false" hidden'));
assert.ok(page.includes('id="illustration-subject"'));
assert.ok(page.includes('id="illustration-style"'));
assert.ok(page.includes('id="illustration-format"'));
assert.ok(script.indexOf("if (isAskAlphaIllustrationRequest(cleaned))") < script.indexOf('action:"ask_alpha"'));
assert.ok(script.includes("Illustration brief mode — no AI provider request sent."));
assert.ok(script.includes('href:"/join-advertiser.html?service=illustration"'));
assert.ok(read("frontend/public/alpha-intake.js").includes('requestedService === "illustration"'));
console.log("ASK_ALPHA_ILLUSTRATION_REQUEST_CONTRACT_PASS: local brief, explicit inquiry, no image dispatch");

assert.ok(page.includes('id="illustration-consent" type="checkbox"'));
assert.ok(!page.includes('id="illustration-consent" type="checkbox" checked'));
assert.ok(build.includes('ALPHA_ASK_ALPHA_IMAGE_FRONTEND_ENABLED'));
assert.ok(script.includes('action:"ask_alpha_illustration"'));
assert.ok(script.includes('data.status!=="ILLUSTRATED"'));
assert.ok(policy.includes('AGM-ASK-ALPHA-ILLUSTRATION-2026-12-02'));

const connectionProbe=read("supabase/functions/alpha-public-intake/index.ts");
assert.ok(page.includes('id="illustration-connection-check"'));
assert.ok(script.includes("image_processing_consent:false"));
assert.ok(script.includes("?lane=illustration-connection"));
assert.ok(script.includes('response.status===403&&result.error==="ILLUSTRATION_CONSENT_REQUIRED"'));
assert.ok(connectionProbe.indexOf("if (connectionProbe) {")<connectionProbe.indexOf('if (payload.action === "ask_alpha" ||'));
assert.ok(connectionProbe.includes('payload.image_processing_consent !== false'));
assert.ok(connectionProbe.includes("ASK_ALPHA_IMAGE_CONNECTION_ORIGIN_ACCEPTED"));
assert.ok(connectionProbe.includes("ASK_ALPHA_IMAGE_CONNECTION_ORIGIN_REJECTED"));

assert.ok(page.includes('id="illustration-prepare"'));
assert.ok(script.includes('field("illustration-prepare").hidden=true'));
assert.ok(script.includes("No separate inquiry is required."));
assert.ok(script.includes("Generating your illustration now"));
assert.ok(script.includes("Rendering your illustration preview"));
assert.ok(script.includes("Your illustration draft is ready"));
assert.ok(script.includes("ILLUSTRATION_RECONCILIATION_REQUIRED"));

for(const [html,origin] of [[page,""],[read("frontend/public/index.html"),"https://alphacreativecontent.com"]]){
 const next=html.slice(html.indexOf('id="illustration-commercial-next"'),html.indexOf('</section>',html.indexOf('id="illustration-commercial-next"')));
 for(const service of ["custom","planning","illustration"])assert.ok(next.includes('href="'+origin+'/join-advertiser.html?service='+service+'"'),
  "inquiry CTA reaches the corporate intake, not an app-origin submission");
 assert.ok(next.includes("Request a customized proposal"));
 assert.ok(!next.includes("$149 USD"));
 assert.ok(next.includes("No image, chat prompt, payment or order is submitted"));
 assert.ok(!next.includes("checkout.stripe.com"));
}
