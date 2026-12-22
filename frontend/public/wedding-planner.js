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

// Existing guide is preserved. AI is enabled ONLY by an explicit website
// release flag, explicit per-visitor processing consent, and a separately
// enabled server-side Supabase receipt gateway. Never touch CRM here.
const askAlphaInput = document.querySelector("#ask-alpha-input");
const askAlphaSend = document.querySelector("#ask-alpha-send");
const askAlphaThread = document.querySelector("#ask-alpha-thread");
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
  starter: Object.freeze({label:"Request a customized proposal",href:"/join-advertiser.html?service=custom"}),
  planning: Object.freeze({label:"Request planning proposal",href:"/join-advertiser.html?service=planning"}),
  catalog: Object.freeze({label:"Read the current service catalog",href:"/services.html"}),
  illustration: Object.freeze({label:"Submit illustration request for review",href:"/join-advertiser.html?service=illustration"}),
  creator: Object.freeze({label:"Open creator inquiry form",href:"/join-creator.html"}),
  contact: Object.freeze({label:"View contact options",href:"/contact.html"}),
  privacy: Object.freeze({label:"Read the Privacy Notice",href:"/alpha-privacy.html"}),
  privacyRequest: Object.freeze({label:"Open privacy request form",href:"/privacy-request.html"}),
  // Authorized order status lives only in the signed-in advertiser dashboard; Ask Alpha never reads or states it.
  orderStatus: Object.freeze({label:"Open my campaign drafts and existing orders",href:"/advertiser-dashboard.html#draft-panel"}),
  customQuotes: Object.freeze({label:"Open my customized quotations",href:"/advertiser-dashboard.html#custom-quotes"}),
  // Matched creator placement orders (offer, acceptance, hold) have their own dashboard panel.
  placementOffers: Object.freeze({label:"Open my creator placement offers",href:"/advertiser-dashboard.html#placement-offers"}),
  advertiserSignIn: Object.freeze({label:"Sign in to the advertiser account",href:"/advertiser-login.html"}),
  creatorAccount: Object.freeze({label:"How creator account registration works",href:"/creator-account.html"}),
  creatorSignIn: Object.freeze({label:"Sign in to the creator dashboard",href:"/creator-login.html"})
});
// Starter proposal links that also suggest one allowlisted campaign market (same set the intake form accepts).
// Only the market suggestion is carried: never contact data, consent, budget, order or payment.
const askAlphaStarterMarketActions = Object.freeze(Object.fromEntries([
  ["MANILA","Manila"],["KUALA_LUMPUR","Kuala Lumpur"],["MEDELLIN","Medellín"],["SANTO_DOMINGO","Santo Domingo"],
  ["BUCHAREST","Bucharest"],["MADRID","Madrid"],["LISBON","Lisbon"],["VILNIUS","Vilnius"]
].map(([code,name])=>[code,Object.freeze({label:"Request a customized proposal for "+name,href:"/join-advertiser.html?service=custom&market="+code})])));
// A market is suggested only when exactly one allowlisted city/country is named; ambiguity gets the generic link.
function askAlphaStarterMarket(question) {
  const q=String(question||"").toLowerCase().normalize("NFD").replace(/[\u0300-\u036f]/g,"");
  const patterns={MANILA:/\b(?:manila|philippines|pilipinas)\b/,KUALA_LUMPUR:/\b(?:kuala lumpur|malaysia)\b/,
    MEDELLIN:/\b(?:medellin|colombia)\b/,SANTO_DOMINGO:/\b(?:santo domingo|dominican republic|republica dominicana)\b/,
    BUCHAREST:/\b(?:bucharest|bucuresti|romania)\b/,MADRID:/\b(?:madrid|spain|espana)\b/,
    LISBON:/\b(?:lisbon|lisboa|portugal)\b/,VILNIUS:/\b(?:vilnius|lithuania|lietuva)\b/};
  const found=Object.keys(patterns).filter(code=>patterns[code].test(q));
  return found.length===1?found[0]:null;
}
function askAlphaStarterAction(question) {
  const market=askAlphaStarterMarket(question);
  return market?askAlphaStarterMarketActions[market]:askAlphaActions.starter;
}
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
// Refunds, cancellations, disputes, complaints, chargebacks and failed delivery (EN/ES/RO) take precedence over every
// other branch, including order, placement, catalog and latent-demand wording, and are never sent to an AI provider.
function isAskAlphaSupportQuestion(question) {
  return /refund|dispute|complaint|cancel|chargeback|charge ?back|charged (?:twice|two times|double)|double[- ]charged|failed delivery|not delivered|never (?:received|arrived)|reembols|devoluci[oó]n|disputa|reclamaci[oó]n|queja|cancelar|anular|cobro (?:doble|duplicado)|no (?:lleg[oó]|recib[ií])|rambursare|dispută|disputa|reclamați|reclamatie|plângere|plangere|anula|anulare|taxat de două ori|nu a sosit|nu am primit/i.test(String(question||""));
}
const askAlphaSupportAnswers = Object.freeze({
  en: "For a cancellation, refund, dispute, double charge or delivery problem, use the Contact page to request human support. Your accepted order and the applicable terms must be reviewed before any decision. Ask Alpha cannot approve refunds, cancel orders, change a placement or create a support case. Do not enter payment details here.",
  es: "Para una cancelación, reembolso, disputa, cobro duplicado o problema de entrega, use la página de Contacto para solicitar ayuda humana. Su pedido aceptado y los términos aplicables deben revisarse antes de cualquier decisión. Ask Alpha no puede aprobar reembolsos, cancelar pedidos, cambiar un espacio ni abrir un caso de soporte. No introduzca datos de pago aquí.",
  ro: "Pentru o anulare, rambursare, dispută, taxare dublă sau problemă de livrare, folosiți pagina de Contact pentru asistență umană. Comanda acceptată și termenii aplicabili trebuie analizați înainte de orice decizie. Ask Alpha nu poate aproba rambursări, anula comenzi, modifica o plasare sau deschide un caz de suport. Nu introduceți aici date de plată."
});
function askAlphaSupportAnswer(question = "") {
  return {answer: askAlphaSupportAnswers[askAlphaOrderLanguage(question)] || askAlphaSupportAnswers.en, actions: [askAlphaActions.contact]};
}
function isAskAlphaHumanHelpQuestion(question) {
  return /\b(?:human (?:help|support|representative)|customer (?:support|service)|(?:talk|speak|connect) (?:to|with) (?:a |an |your )?(?:human|person|representative)|contact (?:your|the) team)\b|hablar con (?:una? )?(?:persona|humano)|ayuda humana|vorbesc cu (?:un )?(?:om|reprezentant)|asistență umană/i.test(String(question || ""));
}
function askAlphaHumanHelpAnswer(question) {
  const answers = {
    en: "Use the Contact page to request human help. Ask Alpha cannot book a call, submit contact details, create a support case or promise a reply.",
    es: "Use la página de Contacto para solicitar ayuda humana. Ask Alpha no puede reservar una llamada, enviar datos de contacto, abrir un caso de soporte ni prometer una respuesta.",
    ro: "Folosiți pagina de Contact pentru asistență umană. Ask Alpha nu poate programa un apel, trimite date de contact, crea un caz de suport sau promite un răspuns."
  };
  return {answer: answers[askAlphaLanguage(question)] || answers.en, actions: [askAlphaActions.contact]};
}
function askAlphaPrivateCommercialAnswer(question) {
  const lang = askAlphaOrderLanguage(question);
  const text = {
    en: "Private quotation and financial facts belong only in your own signed-in advertiser dashboard. Review the server-confirmed service terms, amount, original currency, taxes and validity; give exact consent there only if acceptance is enabled. Individualized checkout and payment-instruction requests require separate authorization and enablement; this guide does not activate them. A payment return URL, pasted 'paid' text or a payment notification is not payment proof. Only staff-verified MATCHED reconciliation from the authorized service is settlement evidence. Manufacture, fulfillment and delivery status must also come from that service, not this chat. Ask Alpha cannot read, accept, pay, refund or confirm your order. Do not share private commercial or payment details here.",
    es: "Los datos privados de cotización y pago solo corresponden a su propio panel del anunciante con sesión iniciada. Revise los términos, importe, moneda original, impuestos y vigencia confirmados por el servidor; dé su consentimiento exacto allí solo si la aceptación está habilitada. El checkout individualizado y las solicitudes de instrucciones de pago requieren autorización y habilitación separadas. Una URL de retorno, texto 'pagado' o notificación de pago no prueban el pago. Solo la conciliación MATCHED verificada por el personal en el servicio autorizado es evidencia de liquidación. El estado de producción, cumplimiento y entrega también debe proceder de ese servicio. Ask Alpha no puede leer, aceptar, pagar, reembolsar ni confirmar su pedido. No comparta datos privados aquí.",
    ro: "Datele private despre ofertă și plată aparțin numai propriului panou de advertiser autentificat. Verificați termenii, suma, moneda originală, taxele și valabilitatea confirmate de server; acordați consimțământul exact acolo doar dacă acceptarea este activată. Checkout-ul individualizat și solicitările de instrucțiuni de plată necesită autorizare și activare separate. O adresă de revenire, textul 'plătit' sau o notificare nu dovedesc plata. Numai reconcilierea MATCHED verificată de personal în serviciul autorizat este dovadă de decontare. Starea producției, executării și livrării trebuie să provină tot din acel serviciu. Ask Alpha nu poate citi, accepta, plăti, rambursa sau confirma comanda. Nu comunicați date private aici."
  };
  return {answer: text[lang] || text.en, actions: [askAlphaActions.advertiserSignIn, askAlphaActions.customQuotes, askAlphaActions.orderStatus, askAlphaActions.contact]};
}
const askAlphaJourneyStages = Object.freeze({
  discovery: "Discovery: use the public advertiser inquiry to describe non-confidential objectives and market. Authorized staff review opportunities; an inquiry receipt is not an accepted order.",
  inventory: "Creator and inventory review: staff check creator suitability, market evidence and available placements. Public format examples are not live inventory or a reservation; a creator inquiry is not verification.",
  economics: "Economics: authorized staff review viability against the customer's objectives, market and budget. An approved account or public example does not establish a viable campaign or authorize a currency conversion.",
  costing: "Costing: staff must verify applicable production, creator placement, media, coordination and third-party costs, tax evidence and the disclosed ALPHA fee. The issued document defines which services are included. Missing evidence requires clarification, not an invented cost or margin.",
  quotation: "Quotation: review an individualized written proposal in your own signed-in dashboard. Only its server-confirmed scope, amount, original currency, taxes and validity are authoritative. New fixed-price offers are retired.",
  dashboard: "Customer dashboard: sign in to the advertiser workspace and verify your own approved business. Read the protected issued quotation there; account approval alone does not enable acceptance, checkout or fulfillment.",
  acceptance: "Acceptance: review the exact issued terms and give explicit consent in your own dashboard only when that action is enabled. Chat wording cannot accept an offer, hold inventory or authorize a charge.",
  checkout: "Individualized checkout: use only the secure link or payment instructions provided for your own accepted order when separately enabled. Request instructions through the authorized order workflow; never use a link pasted into chat or pay twice. No public checkout is offered here.",
  settlement: "Settlement: returning from checkout or sending a payment notification is not payment proof. Staff must verify MATCHED reconciliation in the authorized service; this guide cannot settle an order.",
  manufacture: "Manufacture: agreed creative scope, Brand DNA, original candidates and independent Academy review guide production. An internal draft or PASS is not customer acceptance, payment authority or permission to release artwork.",
  fulfillment: "Fulfillment: authorized staff must verify the order's fulfillment readiness and recorded progress. A quote, paid-looking message or Academy assessment alone cannot dispatch or publish deliverables.",
  delivery: "Delivery and Mission Control: customers use their own authorized order readback for private deliverables and delivery status. Staff use Mission Control for authorized operational evidence; a green status is not proof of customer delivery."
});
function askAlphaJourneyStage(question) {
  const q = String(question || "").toLowerCase();
  if (/commercial journey|end.to.end|from discovery|full (?:commercial|campaign) (?:process|workflow)|commercial workflow/.test(q)) return "all";
  if (/mission ?control|delivery workflow/.test(q)) return "delivery";
  if (/fulfill(?:ment|ment workflow)|dispatch workflow/.test(q)) return "fulfillment";
  if (/manufactur|production workflow|academy.*commercial|commercial.*academy/.test(q)) return "manufacture";
  if (/settlement workflow|reconciliation workflow/.test(q)) return "settlement";
  if (/checkout workflow/.test(q)) return "checkout";
  if (/acceptance workflow/.test(q)) return "acceptance";
  if (/quotation workflow/.test(q)) return "quotation";
  if (/customer dashboard workflow|advertiser dashboard workflow/.test(q)) return "dashboard";
  if (/costing|cost breakdown/.test(q)) return "costing";
  if (/economics/.test(q)) return "economics";
  if (/inventory review|creator suitability|creator and inventory/.test(q)) return "inventory";
  if (/opportunity discovery|discovery workflow/.test(q)) return "discovery";
  return null;
}
function askAlphaJourneyAnswer(question) {
  const stage = askAlphaJourneyStage(question);
  const overview = Object.values(askAlphaJourneyStages).join(" ");
  return {answer: (askAlphaJourneyStages[stage] || overview) + " Guidance only: protected workspaces require the appropriate signed-in role. No live quotation, checkout, payment, manufacture or delivery capability is confirmed by this chat.",
    actions: stage === "discovery" || stage === "inventory" || stage === "economics" || stage === "costing"
      ? [askAlphaActions.starter, askAlphaActions.catalog, askAlphaActions.creator]
      : [askAlphaActions.advertiserSignIn, askAlphaActions.customQuotes, askAlphaActions.orderStatus, askAlphaActions.contact]};
}
// Order, payment and delivery status questions are answered locally and never sent to an AI provider:
// the only authorized status is the signed-in customer's own dashboard readback. Ask Alpha routes to the exact
// panel (Starter orders vs matched creator placement orders) and never reads, changes or confirms an order.
function isAskAlphaOrderStatusQuestion(question) {
  if (/\b(?:as a|i am a|i'm a|como|ca)\s+(?:creator|creador|podcaster|streamer|youtuber|influencer)/i.test(question)) return false;
  if (/\b(?:my quotation|my quote|our quote|custom quote status|quotation status|mi cotizaci[oó]n|mi cotizacion|oferta mea personalizat[aă])\b/i.test(question)) return true;
  if (/\b(?:my|our) (?:starter|historical|accepted) (?:package|order|video|artwork)\b/i.test(question)) return true;
  // Unambiguous advertiser order, payment or delivery nouns only; account/review status belongs elsewhere.
  return /\b(?:my|our)\s+(?:order|payment|purchase|invoice|receipt|delivery|ad|ads|advert|video|package|artwork|placement|offer|booking|reservation)s?\b|\b(?:order|payment|delivery)\s+status\b|status of (?:my|our) (?:order|payment|delivery|purchase|placement|offer)|did (?:my|our|the) payment|have you received (?:my|our) payment|when will (?:i|we) (?:get|receive) (?:my|our|the) (?:ad|ads|video|package|artwork|order|delivery)|track (?:my|our) (?:order|delivery)|accepted (?:an? |the |my )?(?:offer|placement)|is (?:my|our) (?:placement|offer|slot) (?:held|reserved|booked|confirmed)|estado de mi (?:pedido|pago|oferta)|mi pedido|mi oferta|mi reserva|starea comenzii|comanda mea|plata mea|oferta mea|rezervarea mea|plasarea mea/i.test(question);
}
// PLACEMENT: a matched creator placement offer/acceptance/hold; STARTER: Starter package, campaign draft or its
// artwork/video; ANY: unclear, so both panels are offered.
function askAlphaOrderKind(question) {
  const q = String(question||"").toLowerCase();
  const placement = /placement|creator|podcast|stream|offer|\bhold\b|\bheld\b|reserv|booking|espacio|oferta|creador|plasar|rezerv|creator/.test(q);
  const starter = /starter|campaign draft|\bdraft|video|artwork|illustration|package|paquete|pachet|borrador|ciorn/.test(q);
  return placement && !starter ? "placement" : starter && !placement ? "starter" : "any";
}
// Same state vocabulary as the dashboard's Creator placement offers panel (advertiser-placement-offers.js).
const askAlphaPlacementStates = Object.freeze({
  en: "States there: \"Offer awaiting your decision\"; \"Accepted — placement held while ALPHA arranges payment\"; \"Accepted — placement not currently held; ALPHA will confirm availability\"; \"No longer available\".",
  es: "Estados allí: \"Oferta pendiente de su decisión\"; \"Aceptada — espacio retenido mientras ALPHA coordina el pago\"; \"Aceptada — espacio no retenido actualmente; ALPHA confirmará la disponibilidad\"; \"Ya no disponible\".",
  ro: "Stări acolo: \"Ofertă în așteptarea deciziei dvs.\"; \"Acceptată — plasare reținută cât timp ALPHA organizează plata\"; \"Acceptată — plasarea nu este reținută acum; ALPHA va confirma disponibilitatea\"; \"Nu mai este disponibilă\"."
});
const askAlphaOrderText = Object.freeze({
  en: {
    starter: "Existing accepted historical orders are under Your campaign drafts: open the campaign's existing order and use Refresh order progress. It shows recorded acceptance, payment instructions, payment notifications, reconciliation and your private deliverables. New fixed-price offers are retired; request a customized proposal.",
    placement: "Matched creator placement orders are under Creator placement offers on the same dashboard. Accepting there records your order for the exact terms shown; no payment is taken on that page, and the placement is not reserved until ALPHA confirms it.",
    both: "Your existing accepted orders are on the signed-in advertiser dashboard under Your campaign drafts, and matched creator placement orders under Creator placement offers. New commercial proposals are individualized; no fixed-price package is offered.",
    signedOut: "Order, payment and delivery status is shown only to the signed-in customer in the advertiser dashboard; sign in first if you are not signed in.",
    limits: "Ask Alpha cannot see, change or confirm any order or payment. Pay only through the secure link shown for your own order, and never twice. For a delivery problem, refund or dispute, use the Contact page for human support."
  },
  es: {
    starter: "Los pedidos históricos ya aceptados están en Sus borradores de campaña: abra el pedido existente y use Actualizar progreso del pedido. Muestra la aceptación registrada, las instrucciones de pago, las notificaciones de pago, la conciliación y sus entregables privados. Las nuevas ofertas de precio fijo están retiradas; solicite una propuesta personalizada.",
    placement: "Los pedidos de espacios con creadores están en Ofertas de espacios con creadores, en el mismo panel. Aceptar allí registra su pedido con los términos exactos mostrados; en esa página no se cobra nada y el espacio no queda reservado hasta que ALPHA lo confirme.",
    both: "Sus pedidos ya aceptados están en el panel del anunciante con sesión iniciada, en Sus borradores de campaña, y los de espacios con creadores en Ofertas de espacios con creadores. Las nuevas propuestas comerciales son personalizadas; no se ofrece un paquete de precio fijo.",
    signedOut: "El estado de pedidos, pagos y entregas solo se muestra al cliente con sesión iniciada en el panel del anunciante; inicie sesión primero si aún no lo ha hecho.",
    limits: "Ask Alpha no puede ver, cambiar ni confirmar ningún pedido o pago. Pague solo mediante el enlace seguro de su propio pedido, y nunca dos veces. Para un problema de entrega, reembolso o disputa, use la página de Contacto para recibir ayuda humana."
  },
  ro: {
    starter: "Comenzile istorice deja acceptate sunt la Ciornele campaniilor dvs.: deschideți comanda existentă și folosiți Actualizează progresul comenzii. Arată acceptarea înregistrată, instrucțiunile de plată, notificările de plată, reconcilierea și livrabilele private. Ofertele noi cu preț fix sunt retrase; solicitați o ofertă personalizată.",
    placement: "Comenzile pentru plasări cu creatori sunt la Oferte de plasare cu creatori, în același panou. Acceptarea acolo înregistrează comanda pentru termenii exacți afișați; pe acea pagină nu se încasează nimic, iar plasarea nu este rezervată până când ALPHA nu o confirmă.",
    both: "Comenzile dvs. deja acceptate sunt în panoul advertiserului autentificat, la Ciornele campaniilor dvs., iar cele pentru plasări cu creatori la Oferte de plasare cu creatori. Propunerile comerciale noi sunt personalizate; nu se oferă un pachet cu preț fix.",
    signedOut: "Starea comenzilor, plăților și livrărilor este afișată doar clientului autentificat, în panoul advertiserului; autentificați-vă mai întâi dacă nu sunteți autentificat.",
    limits: "Ask Alpha nu poate vedea, modifica sau confirma nicio comandă sau plată. Plătiți doar prin linkul securizat afișat pentru propria comandă și niciodată de două ori. Pentru o problemă de livrare, rambursare sau dispută, folosiți pagina de Contact pentru asistență umană."
  }
});
// Order phrases are often typed without accents ("mi pedido", "comanda mea"), so they decide the language first.
function askAlphaOrderLanguage(question) {
  const q = String(question||"").toLowerCase();
  if (/\b(?:comanda mea|plata mea|oferta mea|rezervarea mea|plasarea mea|starea comenzii|vreau|rambursare|anulare|anula|taxat|plângere|plangere|reclamați[ea]|reclamatie|nu am primit|nu a sosit)\b/.test(q)) return "ro";
  if (/\b(?:mi (?:pedido|pago|oferta|reserva|entrega|cotizaci[oó]n|cotizacion)|estado de mi|mis pedidos|quiero|reembolso|devoluci[oó]n|cancelar|anular|cobro|queja|reclamaci[oó]n|no (?:lleg[oó]|recib[ií]))\b/.test(q)) return "es";
  return askAlphaLanguage(q);
}
// Ask Alpha does not know whether the visitor is signed in (a page path is not authentication), so the guidance is
// conditional and the sign-in action is always offered; the dashboard itself enforces the session.
function askAlphaOrderStatusAnswer(question = "") {
  if (/\b(?:quotation|custom quote|customized quote|my quote|cotizaci[oó]n|cotizacion|oferta personalizat[aă])\b/i.test(question)) {
    return {
      answer: "Review customized quotations only in your signed-in advertiser dashboard. It shows the exact issued service terms, taxes, original currency, total and validity. Acceptance and payment remain unavailable until separately enabled. Ask Alpha cannot read, accept or confirm your quotation or payment. Do not share private commercial details in this public chat.",
      actions: [askAlphaActions.advertiserSignIn, askAlphaActions.customQuotes, askAlphaActions.contact]
    };
  }
  const language = askAlphaOrderLanguage(question), kind = askAlphaOrderKind(question);
  const t = askAlphaOrderText[language] || askAlphaOrderText.en;
  const where = kind === "placement" ? t.placement + " " + (askAlphaPlacementStates[language] || askAlphaPlacementStates.en)
    : kind === "starter" ? t.starter : t.both;
  const panels = kind === "placement" ? [askAlphaActions.placementOffers] : kind === "starter" ? [askAlphaActions.orderStatus]
    : [askAlphaActions.orderStatus, askAlphaActions.placementOffers];
  return {
    answer: t.signedOut + " " + where + " " + t.limits,
    actions: [askAlphaActions.advertiserSignIn, ...panels, askAlphaActions.contact]
  };
}
// Creator assistance from the published creator-account and inquiry pages only; answered locally, never by
// the AI provider, and never promising earnings, placements, verification or payouts. Answers are localized
// (EN/ES/RO); action link labels reuse the shared allowlisted English labels.
function askAlphaLanguage(question) {
  if (/[ăâîșşțţ]|\b(?:cum|cât|ca creator|contul|înscriu)\b/i.test(question)) return "ro";
  if (/[¿¡ñáéíóú]|\b(?:como|creador|cuanto|registro|gano)\b/i.test(question)) return "es";
  return "en";
}
// Advertiser asking to run ads with a creator (matched creator placement). Answered locally from how the
// matched-placement process works; no inventory, price, availability or booking is invented or looked up.
function isAskAlphaCreatorPlacementQuestion(question) {
  const q = String(question||"").toLowerCase();
  if (!/\b(?:creators?|podcasters?|streamers?|influencers?|youtubers?|channels?|creador(?:es)?|creatori|influencer)\b/.test(q)) return false;
  if (/privacy|personal data|delete my|refund|dispute|complaint|cancel|charged|chargeback|privacidad|reembolso|reclamaci|confidențialitate|rambursare|reclamație/.test(q)) return false;
  if (/\b(?:as a|i am a|i'm a|como|ca)\s+(?:creator|creador|podcaster|streamer|youtuber|influencer)/.test(q)) return false;
  return /advertis|sponsor|my (?:brand|business|product|company|shop|store)|our (?:brand|business|product|company)|\bhire\b|book (?:a|an)|anunci|publicidad|patrocin|publicitate|reclam|sponsoriz/.test(q);
}
const askAlphaCreatorPlacementAnswers = Object.freeze({
  en: "ALPHA matches advertisers with verified creators who have available ad placements. Each placement fee is quoted individually through ALPHA's Economics review for that creator, market and slot, so there is no fixed public price. You review and accept the exact terms before anything is booked, and payment is arranged with you separately. Nothing is booked or charged until then. Start with the advertiser inquiry form, or sign in to your advertiser account.",
  es: "ALPHA conecta anunciantes con creadores verificados que tienen espacios publicitarios disponibles. Cada tarifa se cotiza individualmente en la revisión económica de ALPHA para ese creador, mercado y espacio, por lo que no hay un precio público fijo. Usted revisa y acepta los términos exactos antes de cualquier reserva, y el pago se coordina con usted por separado. No se reserva ni se cobra nada antes. Empiece con el formulario de anunciante o inicie sesión en su cuenta.",
  ro: "ALPHA potrivește advertiserii cu creatori verificați care au spații publicitare disponibile. Fiecare tarif este ofertat individual prin analiza economică ALPHA pentru acel creator, piață și spațiu, deci nu există un preț public fix. Revizuiți și acceptați termenii exacți înainte de orice rezervare, iar plata se stabilește separat cu dvs. Nimic nu este rezervat sau încasat înainte. Începeți cu formularul pentru advertiseri sau autentificați-vă în cont."
});
function askAlphaCreatorPlacementAnswer(language) {
  return {answer: askAlphaCreatorPlacementAnswers[language] || askAlphaCreatorPlacementAnswers.en,
    actions: [askAlphaActions.advertiser, askAlphaActions.advertiserSignIn]};
}
function askAlphaCreatorTopic(question) {
  const q = question.toLowerCase();
  if (!/\b(?:creators?|podcasters?|streamers?|livestreamers?|influencers?|youtubers?|creador(?:es)?|creatoare|creatori|creator)\b/.test(q)) return null;
  // Existing privacy, refund, dispute and support routes win; so do advertiser buyer questions.
  if (/privacy|personal data|delete my|refund|dispute|complaint|cancel|charged|chargeback|privacidad|reembolso|reclamaci|confidențialitate|rambursare|reclamație/.test(q)) return null;
  if (/advertis|sponsor|\bbrands?\b|my business|our business|hire|book a creator|cost to|price|pricing|quote|budget|anunci|publicidad|publicitate|reclam/.test(q)
      && !/\b(?:as a|i am a|i'm a|como|ca)\s+(?:creator|creador|podcaster|streamer)/.test(q)) return null;
  if (/\b(?:earn|earns|earning|earnings|payout|payouts|paid|income|rates?)\b|how much (?:can|do|will) (?:i|creators?)|\bganar\b|\bgano\b|\bpago\b|câștig|plată|plătit/.test(q)) return "earnings";
  if (/sign ?in|log ?in|\blogin\b|dashboard|password|iniciar sesi[oó]n|contraseña|autentificare|parol/.test(q)) return "signin";
  if (/verif|review|approv|\bstatus\b|accepted|pending|aprob|revisi[oó]n|estado|stadiu|aprobat|în așteptare/.test(q)) return "review";
  if (/ad space|ad slot|\bslots?\b|inventory|placement|panel|overlay|[246]-space|advertising real estate|espacio publicitario|spațiu publicitar/.test(q)) return "placements";
  if (/join|register|sign ?up|apply|start|become|account|how do i|unir|registr|inscrib|înscri|\bcont\b|aplic/.test(q)) return "join";
  return null;
}
const askAlphaCreatorAnswers = Object.freeze({
  en: {
    join: "Creators start with the public creator interest form (an inquiry, not an account). Secure account registration is a separate consent-based step: create a verified sign-in, submit creator details with privacy and terms consent, then wait for manual review. Registration alone grants no marketplace, campaign or payout authority.",
    review: "New creator records stay unverified and pending manual review. Ask Alpha cannot see or change your review status, and a receipt confirms submission only. Signed-in creators can check their own dashboard.",
    signin: "Use the creator login page. Your password goes directly to the sign-in provider; ALPHA's application does not receive it. Ask Alpha cannot reset passwords or access accounts.",
    earnings: "ALPHA does not publish creator rates and does not guarantee paid brand work, placements or earnings. Any paid campaign needs a separately reviewed and agreed scope with the advertiser; payouts are not authorized by registration or by this chat.",
    placements: "ALPHA Advertising Real Estate places ads around a creator's broadcast while the creator stays visible: two-space concepts use bottom panels, four-space concepts add top panels, six-space concepts add full-height side panels. Real availability, geometry and pricing need separate review; nothing here books a placement."
  },
  es: {
    join: "Los creadores empiezan con el formulario público de interés (una consulta, no una cuenta). El registro seguro de la cuenta es un paso aparte con consentimiento: crea un acceso verificado, envía tus datos de creador con consentimiento de privacidad y términos, y espera la revisión manual. El registro por sí solo no otorga acceso al mercado, a campañas ni a pagos.",
    review: "Los nuevos registros de creadores quedan sin verificar y pendientes de revisión manual. Ask Alpha no puede ver ni cambiar tu estado de revisión; un recibo solo confirma el envío. Los creadores con sesión iniciada pueden consultar su propio panel.",
    signin: "Usa la página de inicio de sesión para creadores. Tu contraseña va directamente al proveedor de inicio de sesión; la aplicación de ALPHA no la recibe. Ask Alpha no puede restablecer contraseñas ni acceder a cuentas.",
    earnings: "ALPHA no publica tarifas para creadores y no garantiza trabajos pagados con marcas, ubicaciones ni ingresos. Toda campaña pagada requiere un alcance revisado y acordado por separado con el anunciante; ni el registro ni este chat autorizan pagos.",
    placements: "ALPHA Advertising Real Estate coloca anuncios alrededor de la transmisión del creador, que sigue visible: los conceptos de dos espacios usan paneles inferiores, los de cuatro añaden paneles superiores y los de seis añaden paneles laterales de altura completa. La disponibilidad, la geometría y el precio reales requieren revisión aparte; nada aquí reserva una ubicación."
  },
  ro: {
    join: "Creatorii încep cu formularul public de interes (o solicitare, nu un cont). Înregistrarea securizată a contului este un pas separat, cu consimțământ: creezi o autentificare verificată, trimiți detaliile de creator cu acordul pentru confidențialitate și termeni, apoi aștepți verificarea manuală. Înregistrarea singură nu acordă acces la piață, campanii sau plăți.",
    review: "Înregistrările noi de creatori rămân neverificate și în așteptarea verificării manuale. Ask Alpha nu poate vedea sau schimba stadiul verificării; o confirmare atestă doar trimiterea. Creatorii autentificați își pot verifica propriul panou.",
    signin: "Folosește pagina de autentificare pentru creatori. Parola ta merge direct la furnizorul de autentificare; aplicația ALPHA nu o primește. Ask Alpha nu poate reseta parole și nu poate accesa conturi.",
    earnings: "ALPHA nu publică tarife pentru creatori și nu garantează colaborări plătite cu branduri, plasări sau câștiguri. Orice campanie plătită necesită un scop revizuit și convenit separat cu advertiserul; nici înregistrarea, nici acest chat nu autorizează plăți.",
    placements: "ALPHA Advertising Real Estate plasează reclame în jurul transmisiunii creatorului, care rămâne vizibil: conceptele cu două spații folosesc panouri jos, cele cu patru adaugă panouri sus, iar cele cu șase adaugă panouri laterale pe toată înălțimea. Disponibilitatea, geometria și prețul reale necesită o verificare separată; nimic de aici nu rezervă o plasare."
  }
});
function askAlphaCreatorAnswer(topic, language = "en") {
  const actions = {
    join: [askAlphaActions.creator,askAlphaActions.creatorAccount],
    review: [askAlphaActions.creatorSignIn,askAlphaActions.contact],
    signin: [askAlphaActions.creatorSignIn,askAlphaActions.creatorAccount],
    earnings: [askAlphaActions.creator,askAlphaActions.creatorAccount],
    placements: [askAlphaActions.creator,askAlphaActions.catalog]
  }[topic];
  return {answer:(askAlphaCreatorAnswers[language]??askAlphaCreatorAnswers.en)[topic],actions};
}
// The authenticated dashboard and the Bliss API live on the application origin (Railway). The public portal
// (Vercel) names it in <meta name="alpha-application-origin">; without it, the page is on that origin already.
function askAlphaApplicationOrigin() {
  const value = document.querySelector('meta[name="alpha-application-origin"]')?.getAttribute("content") || "";
  try { const u = new URL(value); return u.protocol === "https:" && u.origin === value.replace(/\/$/, "") ? u.origin : ""; }
  catch { return ""; }
}
function askAlphaHref(href) {
  if (typeof window.alphaLaunchHref === "function") return window.alphaLaunchHref(href);
  return /^\/(?:advertiser-dashboard\.html|api\/)/.test(href) ? askAlphaApplicationOrigin() + href : href;
}
// AGM-019 Task 8: Advertising Real Estate questions are answered from the live read-only catalog projection
// (exact products, configuration and owner-approved geometry status). Never a price, availability or booking.
function isAskAlphaRealEstateQuestion(question) {
  const q = String(question||"").toLowerCase();
  if (/\b(?:as a|i am a|i'm a|como|ca)\s+(?:creator|creador|podcaster|streamer|youtuber|influencer)/.test(q)) return false;
  return /advertising real estate|\b[246][- ]space\b|ad (?:placement|space) (?:formats?|layouts?|options?|products?|sizes?)|placement (?:formats?|layouts?|options?|products?|sizes?|dimensions|geometry)|(?:which|what) (?:ad )?(?:placements|layouts|formats|ad spaces) (?:do you|are|can)|premium (?:placement|split)|entry placement|formatos? de (?:anuncio|espacio)|espacios publicitarios|formate(?:le)? de (?:reclam|plasare)|spații(?:le)? publicitare/.test(q);
}
const askAlphaCatalogText = Object.freeze({
  en: {intro:"Current Advertising Real Estate catalog (live read):", areas:"ad areas", upTo:"up to {n} advertisers", verified:"exact geometry verified", ofFrame:"of a", frame:"frame; the creator stays visible",
    unrecorded:"geometry not yet recorded", forSale:"open for sale", notForSale:"listed for review, not yet open for sale",
    terms:"Each placement is priced individually through ALPHA's Economics review and confirmed with you; there is no public price. Availability requires review. Nothing here books, reserves or prices a placement.",
    unavailable:"I could not verify the current Advertising Real Estate catalog. I will not guess products, sizes, availability or prices; please use the advertiser inquiry form."},
  es: {intro:"Catálogo actual de Advertising Real Estate (lectura en vivo):", areas:"áreas publicitarias", upTo:"hasta {n} anunciantes", verified:"geometría exacta verificada", ofFrame:"de un cuadro de", frame:"; el creador sigue visible",
    unrecorded:"geometría aún no registrada", forSale:"a la venta", notForSale:"listado para revisión, aún no a la venta",
    terms:"Cada espacio se cotiza individualmente en la revisión económica de ALPHA y se confirma con usted; no hay precio público. La disponibilidad requiere revisión. Nada aquí reserva ni cotiza un espacio.",
    unavailable:"No pude verificar el catálogo actual de Advertising Real Estate. No adivinaré productos, tamaños, disponibilidad ni precios; use el formulario para anunciantes."},
  ro: {intro:"Catalogul actual Advertising Real Estate (citire în timp real):", areas:"zone publicitare", upTo:"până la {n} advertiseri", verified:"geometrie exactă verificată", ofFrame:"dintr-un cadru de", frame:"; creatorul rămâne vizibil",
    unrecorded:"geometrie încă neînregistrată", forSale:"disponibil la vânzare", notForSale:"listat pentru verificare, încă nu este la vânzare",
    terms:"Fiecare plasare este ofertată individual prin analiza economică ALPHA și confirmată cu dvs.; nu există preț public. Disponibilitatea necesită verificare. Nimic de aici nu rezervă sau ofertează o plasare.",
    unavailable:"Nu am putut verifica catalogul actual Advertising Real Estate. Nu voi ghici produse, dimensiuni, disponibilitate sau prețuri; folosiți formularul pentru advertiseri."}
});
const askAlphaTierNames = Object.freeze({PREMIUM:{en:"Premium",es:"Premium",ro:"Premium"},ENTRY:{en:"Entry",es:"Básico",ro:"Standard"},EXCLUSIVE:{en:"Exclusive",es:"Exclusivo",ro:"Exclusiv"}});
function askAlphaCatalogLines(data, language) {
  const t = askAlphaCatalogText[language] || askAlphaCatalogText.en;
  const tier = p => (askAlphaTierNames[p.tier] || {})[language] || (askAlphaTierNames[p.tier] || {}).en;
  return data.products.map(p => p.productId + " " + tier(p) + " (" + p.slots.length + " " + t.areas
    + (p.maximumAdvertisers > 1 ? ", " + t.upTo.replace("{n}", String(p.maximumAdvertisers)) : "") + "): "
    + (p.geometryStatus === "GEOMETRY_VERIFIED"
      ? t.verified + ", " + (p.coverageBasisPoints / 100).toFixed(2) + "% " + t.ofFrame + " " + p.canvasWidth + "×" + p.canvasHeight + " " + t.frame
      : t.unrecorded)
    + "; " + (p.offeredForSale ? t.forSale : t.notForSale) + ".").join(" ");
}
// Envelope consistency only (the server owns the geometry rules): constants, unique products and slots, lifecycle vs
// offeredForSale, and for a verified product positive canvas, in-canvas positive rectangles, and area and coverage that
// add up; an unverified product carries no rectangles or coverage. Anything else is "cannot verify".
function askAlphaValidCatalog(d) {
  const pos = v => Number.isInteger(v) && v > 0, nat = v => Number.isInteger(v) && v >= 0;
  const keys = (o, k) => o && typeof o === "object" && !Array.isArray(o) && Object.keys(o).sort().join(",") === [...k].sort().join(",");
  if (!keys(d, ["schema","status","observedAtUtc","products","pricing","availability","booking","creatorIdentities","modelCalls","notice"])
    || d.schema !== "alpha.advertising-real-estate-catalog/v1" || d.status !== "OK" || d.pricing !== "INDIVIDUALLY_QUOTED_NO_PUBLIC_PRICE"
    || d.availability !== "REQUIRES_REVIEW" || d.booking !== "NOT_AVAILABLE_FROM_THIS_CATALOG" || d.creatorIdentities !== false || d.modelCalls !== 0
    || !Array.isArray(d.products) || d.products.length < 1 || d.products.length > 20
    || new Set(d.products.map(p => p && p.productId)).size !== d.products.length) return false;
  const productKeys = ["productId","version","tier","exclusivity","maximumAdvertisers","lifecycle","offeredForSale","description","geometryStatus",
    "canvasWidth","canvasHeight","advertisingArea","coverageBasisPoints","slots"];
  return d.products.every(p => {
    if (!keys(p, productKeys) || !/^ARE-[A-Z]\d{2}$/.test(p.productId) || !askAlphaTierNames[p.tier] || !pos(p.maximumAdvertisers) || p.maximumAdvertisers > 10
      || !["DRAFT","ACTIVE","NEEDS_REVIEW"].includes(p.lifecycle) || p.offeredForSale !== (p.lifecycle === "ACTIVE")
      || !Array.isArray(p.slots) || p.slots.length < 1 || p.slots.length > 8
      || !p.slots.every(s => keys(s, ["slotId","x","y","width","height"]) && /^[A-Z_]{1,32}$/.test(s.slotId))
      || new Set(p.slots.map(s => s.slotId)).size !== p.slots.length) return false;
    if (p.geometryStatus !== "GEOMETRY_VERIFIED")
      return (p.geometryStatus === "GEOMETRY_UNRECORDED" || p.geometryStatus === "GEOMETRY_INVALID")
        && p.coverageBasisPoints === null && p.advertisingArea === null && p.slots.every(s => [s.x,s.y,s.width,s.height].every(v => v === null));
    // Bounded dimensions keep every product of two values an exact safe integer.
    const dim = v => pos(v) && v <= 20000;
    if (!dim(p.canvasWidth) || !dim(p.canvasHeight) || !pos(p.advertisingArea) || !nat(p.coverageBasisPoints) || p.coverageBasisPoints > 10000
      || !p.slots.every(s => nat(s.x) && nat(s.y) && dim(s.width) && dim(s.height) && s.x + s.width <= p.canvasWidth && s.y + s.height <= p.canvasHeight)) return false;
    // Same consistency the server's geometry verification guarantees: no two areas overlap.
    for (let i = 0; i < p.slots.length; i++) for (let j = i + 1; j < p.slots.length; j++) {
      const a = p.slots[i], b = p.slots[j];
      if (a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height) return false;
    }
    const area = p.slots.reduce((sum, s) => sum + s.width * s.height, 0), canvas = p.canvasWidth * p.canvasHeight;
    // Exact: the server rounds area*10000/canvas half away from zero (equal to Math.round for these positive values).
    return area === p.advertisingArea && area <= canvas && Math.round(area * 10000 / canvas) === p.coverageBasisPoints;
  });
}
async function askAlphaRealEstateAnswer(question = "") {
  const language = askAlphaLanguage(question);
  const t = askAlphaCatalogText[language] || askAlphaCatalogText.en;
  const actions = [askAlphaActions.advertiser, askAlphaActions.catalog];
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 5000);
  try {
    // Public credential-free GET; the visitor's words are never sent.
    const response = await fetch(askAlphaHref("/api/public/advertising-real-estate/catalog"),
      {method:"GET",cache:"no-store",credentials:"omit",redirect:"error",signal:controller.signal});
    if (!response.ok || !/application\/json/i.test(response.headers.get("content-type")||"")) throw Error("Catalog unavailable");
    const text = await response.text();
    if (text.length > 20000) throw Error("Catalog response too large");
    const data = JSON.parse(text);
    if (!askAlphaValidCatalog(data)) throw Error("Catalog contract invalid");
    return {answer: t.intro + " " + askAlphaCatalogLines(data, language) + " " + t.terms, actions};
  } catch {
    return {answer: t.unavailable, actions};
  } finally { clearTimeout(timer); }
}
// #09 latent demand: what happens when no suitable creator inventory exists yet. Describes the actual authorized
// process (retained verified demand, automatic re-check, human review) without promising a match, timing or price.
function isAskAlphaLatentDemandQuestion(question) {
  const q = String(question||"").toLowerCase();
  return /\bno (?:suitable |matching |available )?(?:creators?|placements?|inventory|ad spaces?)\b(?: (?:available|in|for|yet))?|(?:nobody|no one|none) (?:is )?available|not available in my (?:market|city|country)|what if (?:there (?:is|are) no|you have no) (?:creators?|placements?|match)|no (?:match|matches) (?:yet|for)|(?:keep|save|hold) my request|wait(?:ing)? (?:list|for a (?:creator|match))|no hay (?:creadores|espacios)|ning[uú]n creador|nu (?:sunt|există|exista) creatori|niciun creator/.test(q);
}
const askAlphaLatentDemandAnswers = Object.freeze({
  en: "When no suitable verified creator placement is available yet, an advertiser request that ALPHA has reviewed and recorded as verified demand is kept on record rather than discarded. ALPHA's matching re-checks retained requests automatically when compatible verified creator inventory becomes available. Any resulting match is reviewed by a person before an offer is prepared, and you decide on the exact terms. ALPHA cannot promise that a match will appear, when, or at what price. Start with the advertiser inquiry form.",
  es: "Cuando todavía no hay un espacio adecuado con un creador verificado, la solicitud de un anunciante que ALPHA ha revisado y registrado como demanda verificada se conserva en lugar de descartarse. El sistema de emparejamiento de ALPHA vuelve a revisar automáticamente las solicitudes conservadas cuando aparece inventario compatible de creadores verificados. Toda coincidencia resultante la revisa una persona antes de preparar una oferta, y usted decide sobre los términos exactos. ALPHA no puede prometer que habrá una coincidencia, cuándo ni a qué precio. Empiece con el formulario para anunciantes.",
  ro: "Când încă nu există o plasare potrivită la un creator verificat, solicitarea unui advertiser pe care ALPHA a analizat-o și a înregistrat-o drept cerere verificată este păstrată, nu eliminată. Sistemul de potrivire ALPHA reverifică automat solicitările păstrate atunci când apare inventar compatibil de la creatori verificați. Orice potrivire rezultată este verificată de o persoană înainte de pregătirea unei oferte, iar dvs. decideți asupra termenilor exacți. ALPHA nu poate promite că va apărea o potrivire, când sau la ce preț. Începeți cu formularul pentru advertiseri."
});
function askAlphaLatentDemandAnswer(language) {
  return {answer: askAlphaLatentDemandAnswers[language] || askAlphaLatentDemandAnswers.en,
    actions: [askAlphaActions.advertiser, askAlphaActions.advertiserSignIn]};
}
// Commercial facts come from the existing published service catalog, not model inference.
function askAlphaCommercialIntent(question) {
  const q=question.toLowerCase();
  // Preserve the existing privacy and support workflows, even if a price is mentioned.
  if (/privacy|personal data|refund|dispute|complaint|cancel|charged|failed delivery|support|password|payment details|my order|my payment/.test(q)) return null;
  if (/customized (?:advertising )?proposal|starter package|digital advertising starter|\$149\b|149\s*usd\b|starter\s+(?:price|cost|offer|service)|paquete starter|pachetul starter/.test(q)) return "starter";
  if (/campaign planning|planning and coordination|planning & coordination|planificaci[oó]n de campa[nñ]a|planificarea campaniei/.test(q)) return "planning";
  if (/\b(?:price|pricing|cost|quote|budget|fee|payment|checkout|buy|purchase|order)\b|precio|preț|pretul|cumpăr|comprar/.test(q)
      && /\b(?:ad|ads|advertising|campaign|service|package|creator|alpha|quote|pricing)\b|publicidad|publicitate|pachet|paquete/.test(q)) return "pricing";
  return null;
}
async function askAlphaCatalogAnswer(intent,question="") {
  const starterAction=askAlphaStarterAction(question);
  // Public same-origin GET only: the visitor message/history is never transmitted.
  const controller=new AbortController();
  const timer=setTimeout(()=>controller.abort(),5000);
  try {
    const response=await fetch("/services.html",{method:"GET",cache:"no-store",credentials:"omit",redirect:"error",signal:controller.signal});
    if (!response.ok || !/text\/html/i.test(response.headers.get("content-type")||"")) throw Error("Catalog unavailable");
    const source=await response.text();
    if(source.length>100000) throw Error("Catalog response too large");
    const page=new DOMParser().parseFromString(source,"text/html");
    const starter=page.querySelector("#ask-alpha-starter-catalog");
    const planning=page.querySelector("#ask-alpha-planning-catalog");
    const custom=page.querySelector("#ask-alpha-custom-pricing");
    const body=node=>node?.textContent?.replace(/\s+/g," ").trim()||"";
    if (starter?.dataset.pricingPolicy !== "country-native-custom" || !body(starter) || !body(planning) || !body(custom))
      throw Error("Catalog metadata unavailable");
    // No hard-coded replacement amount, order authority or direct checkout URL.
    const answer=intent==="planning"
      ? "Published planning-only service: "+Array.from(planning.querySelectorAll("li")).map(body).join(" ")+" Individually scoped and quoted; finished media and creator booking are separate. "+body(custom)
      : intent==="starter" ? body(starter)
      : body(starter)+" "+body(custom);
    return {answer,actions:intent==="planning"?[askAlphaActions.planning,askAlphaActions.catalog]:[starterAction,askAlphaActions.catalog,askAlphaActions.advertiser]};
  } catch {
    return {answer:"I could not verify the current published catalog. Please use the service catalog or request a written proposal; I will not guess the current price or availability.",actions:[askAlphaActions.catalog,intent==="planning"?askAlphaActions.planning:starterAction]};
  } finally {clearTimeout(timer);}
}
function askAlphaGuideActions(question) {
  const q = question.toLowerCase();
  if (/privacy|personal data|store|save|data|record|transcript|privacidad|datos personales|confidențialitate|date personale/.test(q))
    return [askAlphaActions.privacy,askAlphaActions.privacyRequest];
  if (/refund|dispute|complaint|cancel|failed delivery|charged twice|support|reembolso|reclamaci[oó]n|rambursare|reclamație|suport/.test(q))
    return [askAlphaActions.contact];
  if (/human|person|representative|contact|call|email|meeting/.test(q))
    return [askAlphaActions.contact,askAlphaActions.advertiser,askAlphaActions.creator];
  if (/price|pricing|cost|quote|budget|fee|payment/.test(q)) return [askAlphaActions.advertiser];
  if (/creator|podcast|streamer|influenc|channel|earn|monetiz|creador|creatoare|creatori/.test(q)) return [askAlphaActions.creator];
  if (/advertis|sponsor|brand|campaign|restaurant|product|business|ad placement|publicidad|anunciante|campaña|publicitate|reclamă|campanie/.test(q)) return [askAlphaActions.advertiser];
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
  if (has("starter package","149 usd","digital advertising starter")) return "The legacy fixed-price package is retired for new orders. Request a customized proposal with your country, currency, customer budget and objectives. Missing market evidence requires more information, not a guessed price. Existing accepted contracts and support are unchanged. No public checkout or creator booking is included.";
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
  text.textContent = who === "ai" ? body.replace(/\*\*(.+?)\*\*/gs, "$1") : body;
  bubble.append(heading, text);
  if (who === "guide" || who === "ai") for (const action of actions) {
    if (!Object.values(askAlphaActions).includes(action) && !Object.values(askAlphaStarterMarketActions).includes(action)) continue;
    const link = document.createElement("a");
    link.className = "ask-alpha-action";
    link.href = askAlphaHref(action.href);
    link.textContent = action.label;
    bubble.append(link);
  }
  askAlphaThread.append(bubble);
  askAlphaThread.scrollTop = askAlphaThread.scrollHeight;
}

function isAskAlphaAuthoritativeQuestion(question) {
  return isAskAlphaPrivateCommercialQuestion(question) || ["starter", "pricing"].includes(askAlphaCommercialIntent(question)) || ["review", "signin", "earnings"].includes(askAlphaCreatorTopic(question))
    || /privacy|personal data|chat (?:message|history|data)|password|passcode|\b(?:retention|consent|price|pricing|cost|quote|pay|payment|buy|purchase|checkout|earnings|earn|income|availability|available|inventory|book|booking|reserve|reserved|status|login|sign in|account|exact|dimensions|coverage)\b|precio|preț|pretul|pago|plata|ganar|câștig|mi cuenta|contul meu/i.test(question);
}
// A forged return URL or a pasted financial instruction is not an authenticated service readback.
function isAskAlphaPrivateCommercialQuestion(question) {
  return /\b(?:quotation|custom(?:ized)? quote|my quote|our quote|checkout|payment|paid|invoice|receipt|settlement|reconciliation|matched|bank transfer|acceptance|delivered|fulfilled|accept (?:my|the|this) (?:quote|offer)|terms and consent)\b|(?:payment_status|session_id|redirect_status|return_url)\s*=|cotizaci[oó]n|cotizacion|\bpago\b|\bpagado\b|\bplata\b|\bplătit\b|\bplatit\b|oferta personalizat[aă]/i.test(String(question || ""));
}
function askAlphaCanExplainWithAi(question) {
  return askAlphaLive && askAlphaAiConsent?.checked && Boolean(askAlphaSessionId)
    && !isAskAlphaAuthoritativeQuestion(question);
}
async function sendAskAlpha(question) {
  const cleaned = String(question || "").trim().slice(0,400);
  if (!cleaned || askAlphaPending) return;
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
  if (isAskAlphaSupportQuestion(cleaned)) {
    const result=askAlphaSupportAnswer(cleaned);
    appendAskAlphaMessage("guide",result.answer,result.actions);
    if(askAlphaAiStatus) askAlphaAiStatus.textContent="Answered locally. No AI provider call, order lookup, refund or cancellation action was made.";
  } else if (isAskAlphaHumanHelpQuestion(cleaned)) {
    const result = askAlphaHumanHelpAnswer(cleaned);
    appendAskAlphaMessage("guide", result.answer, result.actions);
    if (askAlphaAiStatus) askAlphaAiStatus.textContent = "Answered locally. No AI provider call or support case was made.";
  } else if (/privacy|personal data|chat (?:history|data)|privacidad|datos personales|confidențialitate|date personale/i.test(cleaned)) {
    appendAskAlphaMessage("guide", askAlphaAnswer("privacy"), [askAlphaActions.privacy, askAlphaActions.privacyRequest]);
    if (askAlphaAiStatus) askAlphaAiStatus.textContent = "Answered locally. No AI provider call or private lookup was made.";
  } else if (isAskAlphaPrivateCommercialQuestion(cleaned)) {
    const result = askAlphaPrivateCommercialAnswer(cleaned);
    if (isAskAlphaOrderStatusQuestion(cleaned) && !/quotation|quote|cotizaci[oó]n|cotizacion|oferta personalizat[aă]/i.test(cleaned)) {
      const order = askAlphaOrderStatusAnswer(cleaned);
      result.answer = order.answer + " " + result.answer;
      result.actions = order.actions;
    }
    if (askAlphaJourneyStage(cleaned)) result.answer = askAlphaJourneyAnswer(cleaned).answer + " " + result.answer;
    appendAskAlphaMessage("guide", result.answer, result.actions);
    if (askAlphaAiStatus) askAlphaAiStatus.textContent = "Answered locally. No AI provider call, private lookup, acceptance or payment action was made.";
  } else if (isAskAlphaOrderStatusQuestion(cleaned) && !/refund|dispute|complaint|cancel|charged twice|reembolso|rambursare/i.test(cleaned)) {
    const result=askAlphaOrderStatusAnswer(cleaned);
    appendAskAlphaMessage("guide",result.answer,result.actions);
    if(askAlphaAiStatus) askAlphaAiStatus.textContent="Answered locally. No AI provider call, order lookup or payment action was made.";
  } else if (isAskAlphaIllustrationRequest(cleaned)) {
    const imagePanel=document.querySelector("#ask-alpha-illustration");
    const instant=imagePanel?.dataset.imageEnabled==="true"&&Boolean(askAlphaSessionId);
    appendAskAlphaMessage("guide",instant?"I can generate an illustration directly here. Review your description, choose the style and format, consent to image processing and press Generate illustration.":"I can prepare an illustration request for creative review. No image has been generated or paid API request made.",instant?[]:[askAlphaActions.illustration]);
    openAskAlphaIllustration(cleaned);
    if(askAlphaAiStatus)askAlphaAiStatus.textContent=instant?"Illustration generator ready for your consent and request.":"Illustration brief mode — no AI provider request sent.";
  } else if (askAlphaJourneyStage(cleaned)) {
    const result = askAlphaJourneyAnswer(cleaned);
    appendAskAlphaMessage("guide", result.answer, result.actions);
    if (askAlphaAiStatus) askAlphaAiStatus.textContent = "Local journey guidance only. No private lookup, provider request or commercial action was made.";
  } else if (isAskAlphaLatentDemandQuestion(cleaned) && !askAlphaCanExplainWithAi(cleaned)) {
    const result=askAlphaLatentDemandAnswer(askAlphaLanguage(cleaned));
    appendAskAlphaMessage("guide",result.answer,result.actions);
    if(askAlphaAiStatus) askAlphaAiStatus.textContent="Answered locally. No AI provider call, matching, booking or payment action was made.";
  } else if (isAskAlphaRealEstateQuestion(cleaned) && !askAlphaCanExplainWithAi(cleaned)) {
    askAlphaPending=true;
    askAlphaSend.disabled=true;
    askAlphaInput.disabled=true;
    try {
      const result=await askAlphaRealEstateAnswer(cleaned);
      appendAskAlphaMessage("guide",result.answer,result.actions);
      if(askAlphaAiStatus) askAlphaAiStatus.textContent="Published catalog read only. No AI provider call, inventory reservation, booking or payment was made.";
    } finally {
      askAlphaPending=false;
      askAlphaSend.disabled=false;
      askAlphaInput.disabled=false;
    }
  } else if (isAskAlphaCreatorPlacementQuestion(cleaned) && !/\$149|starter/i.test(cleaned) && !askAlphaCanExplainWithAi(cleaned)) {
    const result=askAlphaCreatorPlacementAnswer(askAlphaLanguage(cleaned));
    appendAskAlphaMessage("guide",result.answer,result.actions);
    if(askAlphaAiStatus) askAlphaAiStatus.textContent="Answered locally. No AI provider call, inventory lookup, booking or payment action was made.";
  } else if (askAlphaCreatorTopic(cleaned) && !askAlphaCanExplainWithAi(cleaned)) {
    const result=askAlphaCreatorAnswer(askAlphaCreatorTopic(cleaned),askAlphaLanguage(cleaned));
    appendAskAlphaMessage("guide",result.answer,result.actions);
    if(askAlphaAiStatus) askAlphaAiStatus.textContent="Answered locally from published creator pages. No AI provider call, account change or booking was made.";
  } else if (askAlphaCommercialIntent(cleaned) && !askAlphaCanExplainWithAi(cleaned)) {
    // Prices and binding scope stay authoritative; optional explanations use server-owned facts.
    askAlphaPending=true;
    askAlphaSend.disabled=true;
    askAlphaInput.disabled=true;
    try {
      const result=await askAlphaCatalogAnswer(askAlphaCommercialIntent(cleaned),cleaned);
      appendAskAlphaMessage("guide",result.answer,result.actions);
      if(askAlphaAiStatus) askAlphaAiStatus.textContent="Published catalog lookup only. No AI provider call, inquiry, booking or payment was made.";
    } finally {
      askAlphaPending=false;
      askAlphaSend.disabled=false;
      askAlphaInput.disabled=false;
    }
  } else if (!askAlphaLive || !askAlphaAiConsent?.checked || !askAlphaSessionId || isAskAlphaAuthoritativeQuestion(cleaned)) {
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
        // Route from the visitor intent, never from provider-generated URLs or commands.
        appendAskAlphaMessage("ai",result.answer,askAlphaGuideActions(cleaned));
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
        if (askAlphaAiStatus) {
          const inProgress = response.status === 429 && result?.error === "AI_REQUEST_IN_PROGRESS";
          const busy = response.status === 503 && result?.error === "AI_PROVIDER_BUSY"
            && Number.isInteger(result.retry_after_seconds) && result.retry_after_seconds >= 1 && result.retry_after_seconds <= 60;
          const withheld = response.status === 503 && result?.error === "AI_ANSWER_WITHHELD";
          askAlphaAiStatus.textContent = held
            ? "Live AI is temporarily unavailable. No AI provider request was sent. Guided help remains available."
            : inProgress ? "Another AI request is still in progress. No new provider request was made; guided help remains available."
            : busy && result.provider_request_sent === false ? "Ask Alpha AI is busy. Suggested retry delay: " + result.retry_after_seconds
              + " seconds. No AI provider request was sent; guided help remains available."
            : busy ? "The AI provider is busy. Suggested retry delay: " + result.retry_after_seconds
              + " seconds. The previous request may have been processed; no automatic retry was made."
            : withheld ? "The AI reply did not pass ALPHA's accuracy and safety checks, so guided help is shown instead. No automatic retry was made."
            : "AI answer or receipt not confirmed. Guided help remains available; no automatic retry was made.";
        }
      }
    } catch {
      appendAskAlphaMessage("guide",askAlphaAnswer(cleaned),askAlphaGuideActions(cleaned));
      if (askAlphaAiStatus) askAlphaAiStatus.textContent =
        "Unable to verify the AI receipt. The original request may have been processed; no automatic retry was made.";
    } finally {
      askAlphaPending = false;
      askAlphaSend.disabled = false;
      askAlphaInput.disabled = false;
    }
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

// Keep the inline guide usable when progressive enhancement is unavailable.
(function askAlphaWidget(root) {
  const doc = root?.document;
  const widget = doc?.querySelector?.("[data-ask-alpha-widget]");
  const launcher = widget?.querySelector(".ask-alpha-launcher");
  const dialog = widget?.querySelector(".ask-alpha-dialog");
  if (!widget || !launcher || !dialog || widget.dataset.widgetReady === "true") return;
  widget.dataset.widgetReady = "true";
  const mode = widget.querySelector("#ask-alpha-mode");
  if (mode) mode.textContent = widget.dataset.askAlphaAi === "true"
    ? "Guided help · optional AI only with your consent" : "Guided answers · No live AI";
  const title = widget.querySelector("#ask-alpha-title");
  const input = widget.querySelector("#ask-alpha-input");
  const wide = () => !root.matchMedia || root.matchMedia("(min-width: 601px)").matches;
  const setOpen = (open, clearDraft = false) => {
    if (!open && clearDraft && input && !input.disabled) input.value = "";
    dialog.hidden = !open;
    widget.classList.toggle("is-open", open);
    launcher.setAttribute("aria-expanded", String(open));
    launcher.setAttribute("aria-label", open ? "Minimize Ask Alpha" : "Open Ask Alpha guided help");
    doc.documentElement.classList.toggle("ask-alpha-sheet-open", open);
    // The narrow-screen sheet covers the page, so it behaves as a modal; the desktop panel stays non-modal.
    if (open && !wide()) dialog.setAttribute("aria-modal", "true");
    else dialog.removeAttribute("aria-modal");
    if (open) (wide() && input && !input.disabled ? input : title || dialog).focus();
    else launcher.focus();
  };
  widget.classList.add("is-floating");
  doc.documentElement.classList.add("has-ask-alpha-widget");
  dialog.hidden = true;
  launcher.hidden = false;
  launcher.addEventListener("click", () => setOpen(dialog.hidden));
  widget.querySelectorAll("[data-ask-alpha-dismiss]").forEach(button => button.addEventListener("click", () =>
    setOpen(false, button.dataset.askAlphaDismiss === "close")));
  dialog.addEventListener("keydown", event => {
    if (event.key === "Escape") {
      event.preventDefault();
      setOpen(false);
      return;
    }
    if (event.key !== "Tab" || dialog.getAttribute("aria-modal") !== "true") return;
    const focusable = [...dialog.querySelectorAll('a[href], button:not([disabled]), input:not([disabled]), textarea:not([disabled]), select:not([disabled]), [tabindex]:not([tabindex="-1"])')]
      .filter(el => !el.closest("[hidden]"));
    if (!focusable.length) return;
    const first = focusable[0], last = focusable[focusable.length - 1];
    if (event.shiftKey && (doc.activeElement === first || doc.activeElement === dialog || doc.activeElement === title)) { event.preventDefault(); last.focus(); }
    else if (!event.shiftKey && doc.activeElement === last) { event.preventDefault(); first.focus(); }
  });  doc.querySelectorAll('a[href="#ask-alpha"]').forEach(link => link.addEventListener("click", event => {
    event.preventDefault();
    setOpen(true);
  }));
  if (root.location?.hash === "#ask-alpha") setOpen(true);
})(typeof window === "undefined" ? null : window);

// Scroll reveal is progressive: content is hidden only after support is confirmed, and never under reduced motion.
(function agxReveal(root) {
  const doc = root?.document;
  const items = doc?.querySelectorAll?.(".agx-reveal");
  if (!items?.length) return;
  const reduced = root.matchMedia?.("(prefers-reduced-motion: reduce)").matches;
  if (reduced || typeof root.IntersectionObserver !== "function") return;
  const observer = new root.IntersectionObserver(entries => {
    for (const entry of entries) if (entry.isIntersecting) {
      entry.target.classList.add("is-visible");
      observer.unobserve(entry.target);
    }
  }, { rootMargin: "0px 0px -8% 0px", threshold: 0.08 });
  items.forEach(item => observer.observe(item));
  doc.documentElement.classList.add("agx-js");
})(typeof window === "undefined" ? null : window);

// Subtle pointer parallax on the hero artwork; skipped for touch, coarse pointers and reduced motion.
(function agxParallax(root) {
  const doc = root?.document;
  const visual = doc?.querySelector?.(".agx-visual");
  if (!visual || !root.matchMedia?.("(pointer: fine)").matches || root.matchMedia("(prefers-reduced-motion: reduce)").matches) return;
  let frame = 0;
  visual.closest(".agx-hero")?.addEventListener("pointermove", event => {
    if (frame) return;
    frame = root.requestAnimationFrame(() => {
      frame = 0;
      const box = visual.getBoundingClientRect();
      const x = (event.clientX - (box.left + box.width / 2)) / box.width;
      const y = (event.clientY - (box.top + box.height / 2)) / box.height;
      visual.style.setProperty("--agx-px", (Math.max(-1, Math.min(1, x)) * 8).toFixed(1) + "px");
      visual.style.setProperty("--agx-py", (Math.max(-1, Math.min(1, y)) * 8).toFixed(1) + "px");
    });
  });
})(typeof window === "undefined" ? null : window);
