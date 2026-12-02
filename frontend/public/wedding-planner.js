const menu = document.querySelector(".menu-button");
const nav = document.querySelector(".site-header nav");

menu?.addEventListener("click", () => {
  const open = nav?.classList.toggle("open") ?? false;
  menu.setAttribute("aria-expanded", String(open));
});

document.querySelectorAll(".site-header nav a").forEach(link => {
  link.addEventListener("click", () => {
    nav?.classList.remove("open");
    menu?.setAttribute("aria-expanded", "false");
  });
});

// Existing guide is preserved. AI is enabled ONLY by an explicit Vercel
// release flag, explicit per-visitor processing consent, and a separately
// enabled server-side Supabase budget/receipt gateway. Never touch CRM here.
const askAlphaInput = document.querySelector("#ask-alpha-input");
const askAlphaSend = document.querySelector("#ask-alpha-send");
const askAlphaThread = document.querySelector("#ask-alpha-thread");
let askAlphaTurns = 0;
const askAlphaLive = document.querySelector("#ask-alpha")?.dataset.askAlphaAi === "true";
const askAlphaAiPanel = document.querySelector("#ask-alpha-ai-consent-panel");
const askAlphaAiConsent = document.querySelector("#ask-alpha-ai-consent");
const askAlphaMarketingConsent = document.querySelector("#ask-alpha-marketing-consent");
const askAlphaAiStatus = document.querySelector("#ask-alpha-ai-status");
const askAlphaSessionId = window.crypto?.randomUUID?.() ?? null;
const askAlphaHistory = [];
let askAlphaConsentEpoch = 0;
askAlphaAiConsent?.addEventListener("change", () => {
  if (!askAlphaAiConsent.checked) {
    askAlphaConsentEpoch++;
    askAlphaHistory.length = 0;
    if (askAlphaAiStatus) askAlphaAiStatus.textContent =
      "AI processing consent withdrawn. Future questions use guided help unless you consent again. A request already sent may still be processed.";
  }
});
let askAlphaPending = false;
if (askAlphaLive && askAlphaAiPanel && askAlphaAiConsent) {
  askAlphaAiPanel.hidden = false;
  const syncAskAlphaMode = () => {
    if (!askAlphaSend) return;
    const live = askAlphaAiConsent.checked && Boolean(askAlphaSessionId);
    askAlphaSend.textContent = live ? "Ask AI" : "Ask Alpha";
    askAlphaSend.setAttribute("aria-label", live ? "Send question to Ask Alpha AI" : "Get guided help from Ask Alpha");
  };
  askAlphaAiConsent.addEventListener("change", syncAskAlphaMode);
  syncAskAlphaMode();
}


const askAlphaActions = Object.freeze({
  advertiser: Object.freeze({label:"Open advertiser inquiry form",href:"/join-advertiser.html"}),
  illustration: Object.freeze({label:"Submit illustration request for review",href:"/join-advertiser.html?service=illustration"}),
  creator: Object.freeze({label:"Open creator inquiry form",href:"/join-creator.html"}),
  contact: Object.freeze({label:"View contact options",href:"/contact.html"}),
  privacy: Object.freeze({label:"Read the Privacy Notice",href:"/alpha-privacy.html"}),
  privacyRequest: Object.freeze({label:"Open privacy request form",href:"/privacy-request.html"})
});
// Explicit visual creation intent is handled locally before the paid text lane.
function isAskAlphaIllustrationRequest(question) {
  const q=String(question||"").toLowerCase();
  return /\b(?:illustrat(?:e|ion|ions)|draw|sketch)\b/.test(q) ||
    /\b(?:create|make|generate|design|request|produce|render)\b.{0,110}\b(?:image|artwork|poster|logo|banner|infographic|graphic|picture|drawing|visual|illustration)s?\b/.test(q) ||
    /\b(?:gumawa|gumuhit|ilustrasyon|larawan|ilustraci[oó]n|dibuja|desenha|ilustra[cç][aã]o)\b/.test(q);
}
function openAskAlphaIllustration(question) {
  const panel=document.querySelector("#ask-alpha-illustration");
  if(!panel)return;
  const subject=panel.querySelector("#illustration-subject");
  if(question){subject.value=question==="I would like to request an illustration"?"":question.slice(0,1200);if(/\b(?:live[ -]?stream|podcast|broadcast|ad(?:vertising)? placement in (?:a )?stream|ad(?:vertisement)?s?\b.{0,70}\bstream)\b/i.test(question))panel.querySelector("#illustration-format").value="Stream advertising placement";subject.dispatchEvent(new Event("input",{bubbles:true}));}
  panel.hidden=false;subject.focus();
}
function wireAskAlphaIllustration() {
  const panel=document.querySelector("#ask-alpha-illustration");
  if(!panel)return;
  const form=panel.querySelector("form"),output=panel.querySelector("#illustration-brief"),copy=panel.querySelector("#illustration-copy"),status=panel.querySelector("#illustration-status");
  const field=id=>panel.querySelector("#"+id);
  form.addEventListener("submit",event=>{
    event.preventDefault();
    const subject=field("illustration-subject").value.trim();
    if(!subject||subject.includes("@")||/(?:\+?\d[ -]?){8,}/.test(subject)||/\b(?:password|passcode|otp|cvv|cvc|secret(?: key)?|api[- ]?key)\s*[:=]\s*\S{2,}/i.test(subject)){
      status.textContent="Use a non-confidential visual description without contact or payment details.";return;
    }
    const style=field("illustration-style").value,format=field("illustration-format").value;
    output.value="ILLUSTRATION REQUEST\nSubject: "+subject+"\nStyle: "+style+"\nFormat: "+format+"\nPurpose: request a creative proposal; no generation or payment authorized.";
    output.hidden=false;copy.hidden=false;
    status.textContent="Local brief prepared. Copy it into the illustration inquiry message and submit that form to receive a request receipt. No image has been generated.";
  });
  copy.addEventListener("click",async()=>{
    try{await navigator.clipboard.writeText(output.value);status.textContent="Brief copied. Paste into the illustration inquiry message before submitting.";}
    catch{output.focus();output.select();status.textContent="Select and copy the brief manually.";}
  });
  const generate=field("illustration-generate"),consent=field("illustration-consent"),live=field("illustration-live"),preview=field("illustration-image"),save=field("illustration-save");
  let imageUrl=null,generating=false,epoch=0;
  function clearImage(){if(imageUrl)URL.revokeObjectURL(imageUrl);imageUrl=null;preview.removeAttribute("src");preview.hidden=true;save.removeAttribute("href");save.hidden=true;}
  function sync(){generate.disabled=generating||!consent.checked||!askAlphaSessionId;}
  if(panel.dataset.imageEnabled==="true"&&askAlphaSessionId){live.hidden=false;field("illustration-prepare").hidden=true;field("illustration-intro").textContent="Describe your image, choose a style and format, then consent and generate a draft directly here. No separate inquiry is required.";sync();}
  consent.addEventListener("change",()=>{if(!consent.checked){epoch++;clearImage();}sync();});
  // This probe deliberately withholds image consent. It cannot reserve money or
  // call OpenAI, but uses the exact same browser request path as generation.
  const connection=field("illustration-connection-check");
  const connectionStatus=field("illustration-connection-status");
  if(connection&&connectionStatus)connection.addEventListener("click",async()=>{
    if(generating||connection.disabled)return;
    connection.disabled=true;
    connectionStatus.textContent="Checking the image connection without generating an image…";
    try{
      const response=await fetch("https://bkutbglzivfdnoerigyb.supabase.co/functions/v1/alpha-public-intake?lane=illustration-connection",{method:"POST",mode:"cors",credentials:"omit",cache:"no-store",headers:{"Content-Type":"application/json"},signal:AbortSignal.timeout(12000),
        body:JSON.stringify({action:"ask_alpha_illustration",notice_version:"AGM-ASK-ALPHA-ILLUSTRATION-2026-12-02",image_processing_consent:false})});
      const result=await response.json();
      connectionStatus.textContent=response.status===403&&result.error==="ILLUSTRATION_CONSENT_REQUIRED"
        ?"Connection confirmed. Consent protection is working. No image or charge was created."
        :"Connection not confirmed (HTTP "+response.status+"). No generation was authorized.";
    }catch{connectionStatus.textContent="Browser connection blocked or unavailable. No image was authorized.";}
    finally{connection.disabled=false;}
  });
  generate.addEventListener("click",async()=>{
    if(generating||!consent.checked||panel.dataset.imageEnabled!=="true"||!form.reportValidity())return;
    const subject=field("illustration-subject").value.trim();
    if(!subject||subject.includes("@")||/(?:\+?\d[ -]?){8,}/.test(subject)||/\b(?:password|passcode|otp|cvv|cvc|secret(?: key)?|api[- ]?key)\s*[:=]\s*\S{2,}/i.test(subject)){status.textContent="Use a non-confidential visual description.";return;}
    const current=++epoch;generating=true;sync();clearImage();generate.textContent="Generating…";panel.setAttribute("aria-busy","true");status.textContent="Generating your illustration now…";
    try{
      const res=await fetch("https://bkutbglzivfdnoerigyb.supabase.co/functions/v1/alpha-public-intake",{method:"POST",mode:"cors",credentials:"omit",cache:"no-store",headers:{"Content-Type":"application/json"},signal:AbortSignal.timeout(65000),
        body:JSON.stringify({action:"ask_alpha_illustration",notice_version:"AGM-ASK-ALPHA-ILLUSTRATION-2026-12-02",image_processing_consent:true,session_id:askAlphaSessionId,request_key:crypto.randomUUID(),subject,style:field("illustration-style").value,format:field("illustration-format").value})});
      const data=await res.json();
      if(current!==epoch||!consent.checked){status.textContent="Consent or brief changed; result not displayed. The request may already have been processed.";return;}
      if(!res.ok){
        const messages={
          ILLUSTRATION_CONSENT_REQUIRED:"Image-processing consent was not confirmed. No image was requested.",
          INVALID_ILLUSTRATION_BRIEF:"Please review your illustration brief. No image was requested.",
          ILLUSTRATION_NOT_ENABLED:"Image generation is temporarily disabled. Your brief remains available.",
          ILLUSTRATION_NOT_CONFIGURED:"The image service configuration needs operator attention. No image was requested.",
          ILLUSTRATION_INGRESS_UNVERIFIED:"The image service could not verify the network boundary. No image was requested.",
          ILLUSTRATION_BUDGET_OR_METERING_HOLD:"Image generation is temporarily unavailable. No new image was requested.",
          ILLUSTRATION_PROVIDER_LIMIT:"OpenAI has reached its project or account usage limit. No image was produced. Please contact ALPHA support.",
          ILLUSTRATION_AUTH_REJECTED:"OpenAI rejected image-service authentication. ALPHA needs to correct the API credential before generation can resume.",
          ILLUSTRATION_RECONCILIATION_REQUIRED:"Image generation is temporarily paused while ALPHA verifies an earlier provider transaction. Your brief is safe. Do not retry yet.",
          ILLUSTRATION_RECEIPT_UNVERIFIED:"The provider response could not be confirmed. ALPHA must verify the transaction before another image request.",
          ILLUSTRATION_METERING_UNAVAILABLE:"Image generation is temporarily unavailable. No confirmed image can be displayed.",
          ILLUSTRATION_ALREADY_RESERVED:"This request has already been recorded. No duplicate image was requested."
        };
        if(Object.hasOwn(messages,data?.error)){status.textContent=messages[data.error];return;}
      }
      if(!res.ok||data.status!=="ILLUSTRATED"||data.media_type!=="image/png"||!/^[0-9a-f-]{36}$/i.test(data.receipt_id||"")||typeof data.image_base64!=="string"||data.image_base64.length>8*1024*1024||!/^iVBORw0KGgo[A-Za-z0-9+/]*={0,2}$/.test(data.image_base64))throw Error("Illustration or usage receipt not confirmed.");
      status.textContent="Rendering your illustration preview…";
      const bytes=Uint8Array.from(atob(data.image_base64),c=>c.charCodeAt(0)),blob=new Blob([bytes],{type:"image/png"});
      const bitmap=await createImageBitmap(blob);try{if(bitmap.width!==data.width||bitmap.height!==data.height)throw Error("Image dimensions could not be verified.");}finally{bitmap.close();}
      if(current!==epoch||!consent.checked)return;
      imageUrl=URL.createObjectURL(blob);preview.src=imageUrl;preview.hidden=false;save.href=imageUrl;save.download="ask-alpha-illustration.png";save.hidden=false;
      status.textContent="Your illustration draft is ready. Receipt "+data.receipt_id+". Download your PNG and review before commercial use.";
    }catch{status.textContent="Image request or receipt not confirmed. No automatic retry was made; the brief remains available.";}
    finally{generating=false;generate.textContent="Generate illustration";panel.removeAttribute("aria-busy");sync();}
  });
  window.addEventListener("pagehide",clearImage);
  form.addEventListener("input",()=>{epoch++;clearImage();output.value="";output.hidden=true;copy.hidden=true;status.textContent="";});
}
function askAlphaGuideActions(question) {
  const q = question.toLowerCase();
  if (/privacy|personal|store|save|data|record|transcript/.test(q))
    return [askAlphaActions.privacy,askAlphaActions.privacyRequest];
  if (/human|person|representative|contact|call|email|support|meeting|refund|dispute|complaint|cancel|failed delivery|charged twice/.test(q))
    return [askAlphaActions.contact,askAlphaActions.advertiser,askAlphaActions.creator];
  if (/price|pricing|cost|quote|budget|fee|payment/.test(q)) return [askAlphaActions.advertiser];
  if (/creator|podcast|streamer|influenc|channel|earn|monetiz/.test(q)) return [askAlphaActions.creator];
  if (/advertis|sponsor|brand|campaign|restaurant|product|business|ad placement/.test(q)) return [askAlphaActions.advertiser];
  return [askAlphaActions.advertiser,askAlphaActions.creator];
}

function askAlphaAnswer(question) {
  const q = question.toLowerCase();
  const has = (...terms) => terms.some(term => q.includes(term));
  if (question.includes("@") || /(?:\+?\d[ -]?){8,}/.test(question)) {
    return "Please do not enter email addresses or phone numbers here. This informational guide does not collect leads or send messages. Use the appropriate public inquiry form for human review.";
  }
  if (has("privacy", "personal", "store", "save", "data", "record", "transcript")) {
    return "Guided answers are generated locally in this tab. If you explicitly opt in to live AI, your question and limited conversation context may be sent for AI processing under the separate Privacy Notice. This chat does not authorize commercial actions. Do not enter private business or personal details.";
  }
  if (has("refund", "dispute", "complaint", "cancel", "failed delivery", "charged twice")) {
    return "For a cancellation, refund, dispute or delivery complaint, use the Contact page to request human support. Your accepted order and applicable terms must be reviewed before a decision. Ask Alpha cannot approve refunds, cancel orders or create a support case. Do not enter payment details here.";
  }
  if (has("starter package","149 usd","digital advertising starter")) return "The proposed Digital Advertising Starter Package is $149 USD: two static or carousel creatives, one short social advertising video and three ad copy sets, one language and one revision. Target delivery is 48–72 hours after confirmed payment and an approved brief. A written order and capacity review are required; no public checkout or creator booking is included.";
  if (has("fishing fleet")) return "Fishing Fleet supports controlled market research and prospect evaluation for advertising planning. Research access and authorization are separate; this chat does not run scraping or outreach.";
  if (has("wedding planner")) return "The Wedding Planner helps define your brand story, visual direction, audience and campaign goals before commissioning creative work.";
  if (has("creative academy","bliss bot")) return "Bliss Bot Chapel supports brand–creator fit and Creative Academy supports original creative briefs, revisions and human review. Finished production requires an agreed scope and availability.";
  if (has("advertising real estate","ad placement","stream advertising","livestream advertising","podcast advertising","2-space","4-space","6-space")) return "ALPHA Advertising Real Estate integrates ads around a creator's online video broadcast. Two-space concepts use bottom panels; four-space concepts use top and bottom panels; six-space concepts add full-height side panels. The creator remains visible. Ask for an illustration to preview a fictional layout. Availability, exact geometry, pricing and real placements require separate review.";
  if (has("campaign planning","planning and coordination","planning & coordination")) return "Campaign Planning & Coordination covers discovery, creator suitability, creative direction, coordination schedule and final planning summary. This is planning-only; finished media, creator booking and publication require separate agreements.";
  if (has("price", "pricing", "cost", "quote", "budget", "fee", "payment")) {
    return "Start with your total campaign budget. Creator and media costs, creative scope and Alpha's disclosed fee must fit an accepted human-reviewed quote. A smaller scope or alternative inventory may be considered. Ask Alpha cannot invent prices or collect payment; use the advertiser inquiry form.";
  }
  if (has("human", "person", "representative", "contact", "call", "email", "support", "meeting")) {
    return "A human representative will be required for a custom proposal or binding agreement. This guide cannot book a call, submit your contact details, or promise a reply. Use the existing Contact page or relevant public inquiry form for human review.";
  }
  if (has("creator", "podcaster", "streamer", "influencer", "channel", "earn", "monetiz")) {
    return "Alpha aims to connect suitable podcasters, livestreamers and content creators with advertisers. A creator's audience, content, availability and eligibility need review before any proposed campaign. Earnings or placements are not guaranteed.";
  }
  if (has("advertis", "sponsor", "brand", "campaign", "restaurant", "product", "business", "ad placement")) {
    return "Alpha helps brands explore relevant creator and podcast advertising placements. The process is discovery, fit review, creative planning and a separately approved campaign proposal. This page does not place or launch ads.";
  }
  if (has("result", "guarantee", "performance", "reach", "sales", "conversion")) {
    return "Campaign outcomes depend on the creator, audience and execution. Alpha does not guarantee sales, reach, conversions or a return on investment. Reported results must be supported by real measurement evidence.";
  }
  if (has("where", "city", "country", "philippine", "manila", "market", "location")) {
    return "Alpha researches opportunities across multiple markets. Availability, creator eligibility and campaign coverage are not confirmed by this guide. A specific market can be reviewed during a human-led proposal.";
  }
  if (has("what", "how", "work", "alpha", "help", "hello", "hi", "start", "join")) {
    return "Ask Alpha is the information guide for Alpha Global Media's advertiser–creator marketplace. We help explain partnerships, possible ad formats and human-reviewed next steps. You can ask about creators, advertiser campaigns, pricing or privacy.";
  }
  return "I can help with general questions about Alpha advertising, creator partnerships, pricing, campaign expectations and human assistance. For an individualized answer, use the existing public inquiry form for human review.";
}

function appendAskAlphaMessage(who, body, actions = []) {
  const bubble = document.createElement("p");
  bubble.className = "ask-alpha-bubble " + (who === "visitor" ? "ask-alpha-visitor" : "ask-alpha-guide");
  const heading = document.createElement("strong");
  heading.textContent = who === "visitor" ? "You" :
    who === "ai" ? "Ask Alpha · AI response (informational)" : "Ask Alpha · guided answer";
  const text = document.createElement("span");
  text.textContent = body;
  bubble.append(heading, text);
  if (who === "guide") for (const action of actions) {
    if (!Object.values(askAlphaActions).includes(action)) continue;
    const link = document.createElement("a");
    link.className = "ask-alpha-action";
    link.href = action.href;
    link.textContent = action.label;
    bubble.append(link);
  }
  askAlphaThread.append(bubble);
  askAlphaThread.scrollTop = askAlphaThread.scrollHeight;
}

async function sendAskAlpha(question) {
  const cleaned = String(question || "").trim().slice(0,400);
  if (!cleaned || (askAlphaTurns >= 12 && !isAskAlphaIllustrationRequest(cleaned)) || askAlphaPending) return;
  // Never send contact data into an informal chat: public forms handle it.
  if (cleaned.includes("@") || /(?:\+?\d[ -]?){8,}/.test(cleaned) ||
      /\b(?:password|passcode|one[- ]?time(?: code| password)?|otp|cvv|cvc|pin|secret(?: key)?|api[- ]?key)\s*[:=]\s*\S{2,}/i.test(cleaned)) {
    appendAskAlphaMessage("guide",
      "Please avoid personal contact or payment details in chat. Use the appropriate public inquiry form.");
    askAlphaInput.value = "";
    return;
  }
  appendAskAlphaMessage("visitor",cleaned);
  askAlphaInput.value = "";
  if (!isAskAlphaIllustrationRequest(cleaned)) askAlphaTurns++;
  if (isAskAlphaIllustrationRequest(cleaned)) {
    const imagePanel=document.querySelector("#ask-alpha-illustration");
    const instant=imagePanel?.dataset.imageEnabled==="true"&&Boolean(askAlphaSessionId);
    appendAskAlphaMessage("guide",instant?"I can generate an illustration directly here. Review your description, choose the style and format, consent to image processing and press Generate illustration.":"I can prepare an illustration request for creative review. No image has been generated or paid API request made.",instant?[]:[askAlphaActions.illustration]);
    openAskAlphaIllustration(cleaned);
    if(askAlphaAiStatus)askAlphaAiStatus.textContent=instant?"Illustration generator ready for your consent and request.":"Illustration brief mode — no AI provider request sent.";
  } else if (!askAlphaLive || !askAlphaAiConsent?.checked || !askAlphaSessionId) {
    appendAskAlphaMessage("guide",askAlphaAnswer(cleaned),askAlphaGuideActions(cleaned));
    if (askAlphaLive && askAlphaAiStatus) {
      askAlphaAiStatus.textContent = "No AI request made. You can use guided help without agreeing to AI processing.";
    }
  } else {
    askAlphaPending = true;
    const consentEpoch = askAlphaConsentEpoch;
    askAlphaSend.disabled = true;
    askAlphaInput.disabled = true;
    const q = cleaned.toLowerCase();
    const audience = /support|refund|dispute|complaint|problem|privacy/.test(q) ? "support" :
      /creator|podcast|livestream|influenc|register/.test(q) ? "creator" :
      /advertis|brand|campaign|sponsor|proposal/.test(q) ? "advertiser" : "general";
    try {
      // Reuse the exact established public-intake Supabase function, not an
      // additional backend. No API key, authorization, or user PII stored here.
      const response = await fetch(
        "https://bkutbglzivfdnoerigyb.supabase.co/functions/v1/alpha-public-intake",{
          method:"POST",mode:"cors",credentials:"omit",cache:"no-store",
          headers:{"Content-Type":"application/json"},
          body:JSON.stringify({
            action:"ask_alpha",notice_version:"AGM-ASK-ALPHA-AI-2026-11-08",
            ai_processing_consent:true,
            marketing_opt_in:askAlphaMarketingConsent?.checked === true,
            session_id:askAlphaSessionId,request_key:crypto.randomUUID(),
            audience,message:cleaned,history:askAlphaHistory.slice(-4)
          }),signal:AbortSignal.timeout(20000)
        }
      );
      const result = await response.json();
      if (consentEpoch !== askAlphaConsentEpoch || !askAlphaAiConsent?.checked) {
        appendAskAlphaMessage("guide",askAlphaAnswer(cleaned),askAlphaGuideActions(cleaned));
        if (askAlphaAiStatus) askAlphaAiStatus.textContent =
          "AI consent changed while the request was pending. Its answer is not displayed or retained in chat history; the prior request may still have been processed.";
      } else if (response.ok && result?.status === "ANSWERED" &&
          typeof result.answer === "string" &&
          /^[0-9a-f-]{36}$/i.test(result.receipt_id || "")) {
        appendAskAlphaMessage("ai",result.answer);
        askAlphaHistory.push({role:"user",content:cleaned},
          {role:"assistant",content:result.answer.slice(0,400)});
        while (askAlphaHistory.length > 4) askAlphaHistory.shift();
        if (askAlphaAiStatus) askAlphaAiStatus.textContent =
          "AI request recorded: " + result.receipt_id + ". Not an official support case or approved proposal.";
      } else {
        // A known operational hold is not a visitor fault or a confirmed AI reply.
        // Use the existing local guide, never retry automatically or expose raw server errors.
        const held = response.status === 503 && result?.error === "AI_TEMPORARILY_UNAVAILABLE";
        appendAskAlphaMessage("guide",askAlphaAnswer(cleaned),askAlphaGuideActions(cleaned));
        if (askAlphaAiStatus) askAlphaAiStatus.textContent = held
          ? "Live AI is temporarily unavailable. No AI provider request was sent. Guided help remains available."
          : "AI answer or receipt not confirmed. Guided help remains available; no automatic retry was made.";
      }
    } catch {
      appendAskAlphaMessage("guide",askAlphaAnswer(cleaned),askAlphaGuideActions(cleaned));
      if (askAlphaAiStatus) askAlphaAiStatus.textContent =
        "Unable to verify the AI receipt. The original request may have been processed; no automatic retry was made.";
    } finally {
      askAlphaPending = false;
      askAlphaSend.disabled = askAlphaTurns >= 12;
      askAlphaInput.disabled = askAlphaTurns >= 12;
    }
  }
  if (askAlphaTurns >= 12) {
    askAlphaInput.disabled = true;
    askAlphaSend.disabled = true;
    appendAskAlphaMessage("guide",
      "This tab reached its 12-question limit. A new session requires a page reload.");
  }
}

wireAskAlphaIllustration();
if (askAlphaInput && askAlphaSend && askAlphaThread) {
  askAlphaSend.addEventListener("click", () => sendAskAlpha(askAlphaInput.value));
  askAlphaInput.addEventListener("keydown", event => {
    if (event.key === "Enter") {
      event.preventDefault();
      sendAskAlpha(askAlphaInput.value);
    }
  });
  document.querySelectorAll("[data-ask-alpha-prompt]").forEach(button => {
    button.addEventListener("click", () => sendAskAlpha(button.dataset.askAlphaPrompt || ""));
  });
}
