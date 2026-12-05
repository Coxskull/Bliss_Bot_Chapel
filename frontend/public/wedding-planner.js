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
  starter: Object.freeze({label:"Request Starter Package proposal",href:"/join-advertiser.html?service=starter"}),
  planning: Object.freeze({label:"Request planning proposal",href:"/join-advertiser.html?service=planning"}),
  catalog: Object.freeze({label:"Read the current service catalog",href:"/services.html"}),
  illustration: Object.freeze({label:"Submit illustration request for review",href:"/join-advertiser.html?service=illustration"}),
  creator: Object.freeze({label:"Open creator inquiry form",href:"/join-creator.html"}),
  contact: Object.freeze({label:"View contact options",href:"/contact.html"}),
  privacy: Object.freeze({label:"Read the Privacy Notice",href:"/alpha-privacy.html"}),
  privacyRequest: Object.freeze({label:"Open privacy request form",href:"/privacy-request.html"}),
  // Authorized order status lives only in the signed-in advertiser dashboard; Ask Alpha never reads or states it.
  orderStatus: Object.freeze({label:"Open my campaigns and order status",href:"/advertiser-dashboard.html#draft-panel"}),
  advertiserSignIn: Object.freeze({label:"Sign in to the advertiser account",href:"/advertiser-login.html"}),
  creatorAccount: Object.freeze({label:"How creator account registration works",href:"/creator-account.html"}),
  creatorSignIn: Object.freeze({label:"Sign in to the creator dashboard",href:"/creator-login.html"})
});
// Starter proposal links that also suggest one allowlisted campaign market (same set the intake form accepts).
// Only the market suggestion is carried: never contact data, consent, budget, order or payment.
const askAlphaStarterMarketActions = Object.freeze(Object.fromEntries([
  ["MANILA","Manila"],["KUALA_LUMPUR","Kuala Lumpur"],["MEDELLIN","Medellín"],["SANTO_DOMINGO","Santo Domingo"],
  ["BUCHAREST","Bucharest"],["MADRID","Madrid"],["LISBON","Lisbon"],["VILNIUS","Vilnius"]
].map(([code,name])=>[code,Object.freeze({label:"Request Starter Package proposal for "+name,href:"/join-advertiser.html?service=starter&market="+code})])));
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
// Order, payment and delivery status questions are answered locally and never sent to an AI provider:
// the only authorized status is the signed-in customer's own dashboard readback.
function isAskAlphaOrderStatusQuestion(question) {
  // Unambiguous advertiser order, payment or delivery nouns only; account/review status belongs elsewhere.
  return /\b(?:my|our)\s+(?:order|payment|purchase|invoice|receipt|delivery|ad|ads|advert|video|package|artwork)s?\b|\b(?:order|payment|delivery)\s+status\b|status of (?:my|our) (?:order|payment|delivery|purchase)|did (?:my|our|the) payment|have you received (?:my|our) payment|when will (?:i|we) (?:get|receive) (?:my|our|the) (?:ad|ads|video|package|artwork|order|delivery)|track (?:my|our) (?:order|delivery)|estado de mi (?:pedido|pago)|mi pedido|starea comenzii|comanda mea|plata mea/i.test(question);
}
function askAlphaOrderStatusAnswer() {
  const signedIn = location.pathname === "/advertiser-dashboard.html";
  return {
    answer: (signedIn
      ? "Your authorized order status is in Your campaign drafts on this dashboard: open the campaign's service offer and use Refresh order progress. It shows acceptance, payment instructions, whether Stripe's payment notification was received, reconciliation and your private deliverables."
      : "Order, payment and delivery status is shown only to the signed-in customer in the advertiser dashboard, under Your campaign drafts.")
      + " Ask Alpha cannot see, change or confirm any order or payment. Pay only through the secure link shown for your own order, and never twice. For a delivery problem, refund or dispute, use the Contact page for human support.",
    actions: signedIn ? [askAlphaActions.orderStatus,askAlphaActions.contact] : [askAlphaActions.advertiserSignIn,askAlphaActions.orderStatus,askAlphaActions.contact]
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
// Commercial facts come from the existing published service catalog, not model inference.
function askAlphaCommercialIntent(question) {
  const q=question.toLowerCase();
  // Preserve the existing privacy and support workflows, even if a price is mentioned.
  if (/privacy|personal data|refund|dispute|complaint|cancel|charged|failed delivery|support|password|payment details|my order|my payment/.test(q)) return null;
  if (/starter package|digital advertising starter|\$149\b|149\s*usd\b|starter\s+(?:price|cost|offer|service)|paquete starter|pachetul starter/.test(q)) return "starter";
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
    if (!starter?.dataset.packageVersion || !/^[1-9]\d{0,8}$/.test(starter.dataset.amountCents||"") ||
      !/^[a-z]{3}$/.test(starter.dataset.currency||"") || !body(starter) || !body(planning) || !body(custom))
      throw Error("Catalog metadata unavailable");
    const price=new Intl.NumberFormat("en-US",{style:"currency",currency:starter.dataset.currency.toUpperCase()}).format(Number(starter.dataset.amountCents)/100);
    // No hard-coded replacement amount, order authority or direct checkout URL.
    const answer=intent==="planning"
      ? "Published planning-only service: "+Array.from(planning.querySelectorAll("li")).map(body).join(" ")+" Individually scoped and quoted; finished media and creator booking are separate. "+body(custom)
      : intent==="starter" ? body(starter)
      : "Published Starter proposal price: "+price+" "+starter.dataset.currency.toUpperCase()+". "+body(starter)+" "+body(custom);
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
  if (has("starter package","149 usd","digital advertising starter")) return "Read the current published service catalog for the Starter scope and proposed price, or request a written proposal. No public checkout or creator booking is included.";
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
  if (who === "guide" || who === "ai") for (const action of actions) {
    if (!Object.values(askAlphaActions).includes(action) && !Object.values(askAlphaStarterMarketActions).includes(action)) continue;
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
  } else if (isAskAlphaOrderStatusQuestion(cleaned) && !/refund|dispute|complaint|cancel|charged twice|reembolso|rambursare/i.test(cleaned)) {
    const result=askAlphaOrderStatusAnswer();
    appendAskAlphaMessage("guide",result.answer,result.actions);
    if(askAlphaAiStatus) askAlphaAiStatus.textContent="Answered locally. No AI provider call, order lookup or payment action was made.";
  } else if (isAskAlphaCreatorPlacementQuestion(cleaned) && !/\$149|starter/i.test(cleaned)) {
    const result=askAlphaCreatorPlacementAnswer(askAlphaLanguage(cleaned));
    appendAskAlphaMessage("guide",result.answer,result.actions);
    if(askAlphaAiStatus) askAlphaAiStatus.textContent="Answered locally. No AI provider call, inventory lookup, booking or payment action was made.";
  } else if (askAlphaCreatorTopic(cleaned)) {
    const result=askAlphaCreatorAnswer(askAlphaCreatorTopic(cleaned),askAlphaLanguage(cleaned));
    appendAskAlphaMessage("guide",result.answer,result.actions);
    if(askAlphaAiStatus) askAlphaAiStatus.textContent="Answered locally from published creator pages. No AI provider call, account change or booking was made.";
  } else if (askAlphaCommercialIntent(cleaned)) {
    // Known commercial questions always use the catalog, including in live AI mode.
    askAlphaPending=true;
    askAlphaSend.disabled=true;
    askAlphaInput.disabled=true;
    try {
      const result=await askAlphaCatalogAnswer(askAlphaCommercialIntent(cleaned),cleaned);
      appendAskAlphaMessage("guide",result.answer,result.actions);
      if(askAlphaAiStatus) askAlphaAiStatus.textContent="Published catalog lookup only. No AI provider call, inquiry, booking or payment was made.";
    } finally {
      askAlphaPending=false;
      askAlphaSend.disabled=askAlphaTurns>=12;
      askAlphaInput.disabled=askAlphaTurns>=12;
    }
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
