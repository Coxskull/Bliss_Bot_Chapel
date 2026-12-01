// Build one local operator dashboard from the existing Creative Desk HTML.
// node scripts/alpha346-build-commercial-desk.mjs CREATIVE_DESK.html NEW_DASHBOARD.html
import {readFile,writeFile} from "node:fs/promises";
import {estimateQuote,customerDraft,summarizeQuotePortfolio} from "./alpha346-quote-costing.mjs";
import {replayOrder} from "./alpha346-order-ledger.mjs";
import {deliverables} from "./alpha346-manual-proposal-gate.mjs";
import {assessProspectReviews} from "./alpha346-prospect-assessment.mjs";

function desk(){
 const $=id=>document.getElementById(id);
 let triageEpoch=0,triageReport=null;
 const triageFile=$("triageFile"),triageResult=$("triageResult"),triageExport=$("triageExport");
 const clearTriage=()=>{triageEpoch++;triageReport=null;triageResult.replaceChildren();triageExport.disabled=true;};
 triageFile.addEventListener("change",clearTriage);
 $("triageRun").addEventListener("click",async()=>{
  clearTriage();const epoch=triageEpoch,file=triageFile.files?.[0];
  try{
   if(!file||file.size<1||file.size>262144)throw Error("Select one private review JSON under 256 KiB.");
   const input=JSON.parse(await file.text());if(epoch!==triageEpoch||triageFile.files?.[0]!==file)return;
   const snapshot=input?.schema==="alpha-prospect-commercial-triage/v1"?{schema:"alpha-prospect-review-snapshot/v1",reviews:input.rows}:input;
   const result=assessProspectReviews(snapshot);
   const summary=document.createElement("p");
   summary.textContent=result.reviewCount+" reviewed | "+result.heldCount+" evidence holds | "+result.priorityReviewCount+" priority reviews | "+result.additionalReviewCount+" additional identity reviews. No qualified or outreach-authorized prospects inferred.";
   triageResult.append(summary);
   const list=document.createElement("ul");
   for(const row of result.rows){const item=document.createElement("li");item.textContent=row.countryCode+" · "+row.discovery_id+" · "+row.triage+(row.blockers.length?" · "+row.blockers.join(", "):"");list.append(item);}
   triageResult.append(list);triageReport=result;triageExport.disabled=false;
  }catch{if(epoch===triageEpoch)triageResult.textContent="Private review input invalid. No assessment retained.";}
 });
 triageExport.addEventListener("click",()=>{if(triageReport)save(JSON.stringify(triageReport,null,2),"PRIVATE-prospect-triage.json");});
 window.addEventListener("pagehide",clearTriage);

 let quote=null,raw=null,editEpoch=0;
 let paymentDraft=null,eventEpoch=0;
 const heldQuotes=new Set();
 let portfolioEpoch=0,portfolio=null;
 const portfolioFiles=$("portfolioFiles"),portfolioResult=$("portfolioResult"),portfolioExport=$("portfolioExport");
 const clearPortfolio=()=>{portfolioEpoch++;portfolio=null;portfolioResult.replaceChildren();portfolioExport.disabled=true;};
 portfolioFiles.addEventListener("change",clearPortfolio);
 $("portfolioRun").addEventListener("click",async()=>{
  clearPortfolio();const epoch=portfolioEpoch,files=Array.from(portfolioFiles.files||[]);
  try{
   if(!files.length||files.length>1000||files.some(f=>f.size<1||f.size>100000)||files.reduce((sum,f)=>sum+f.size,0)>10000000)throw Error("Select private estimate exports totaling no more than 10 MB.");
   const inputs=[];
   for(const file of files){const envelope=JSON.parse(await file.text());if(epoch!==portfolioEpoch)return;if(!envelope||!Object.hasOwn(envelope,"input"))throw Error("Select private estimate exports from this desk.");inputs.push(envelope.input);}
   const report=summarizeQuotePortfolio(inputs);if(epoch!==portfolioEpoch)return;
   const heading=document.createElement("p");heading.textContent=report.quoteCount+" draft quotations; currencies kept separate. No revenue or payment verified.";portfolioResult.append(heading);
   for(const row of report.currencies){const item=document.createElement("p"),money=n=>(n/100).toFixed(2)+" "+row.currency;item.textContent=row.currency+" — "+row.quoteCount+" quotes | Service "+money(row.subtotal)+" | Tax "+money(row.tax)+" | Total "+money(row.total)+" | Estimated costs "+money(row.costTotal)+" | Contribution "+money(row.contribution)+" | Margin "+(row.marginBps/100).toFixed(2)+"% | Loss-making drafts "+row.negativeContributionCount;portfolioResult.append(item);}
   portfolio=report;portfolioExport.disabled=false;
  }catch(err){if(epoch===portfolioEpoch){portfolioResult.textContent=err.message;}}
 });
 portfolioExport.addEventListener("click",()=>{if(portfolio)save(JSON.stringify(portfolio,null,2),"PRIVATE-draft-quote-portfolio.json");});
 window.addEventListener("pagehide",clearPortfolio);
 function clearPaymentDraft(){paymentDraft=null;$("paymentDraft").textContent="";$("copyPaymentDraft").disabled=true;}
 function save(data,name,type="application/json"){
  const u=URL.createObjectURL(new Blob([data],{type})),a=document.createElement("a");
  a.href=u;a.download=name;a.click();setTimeout(()=>URL.revokeObjectURL(u),60000);
 }
 function invalidate(){editEpoch++;quote=null;raw=null;clearPaymentDraft();for(const id of ["private","proposal","report"])$(id).disabled=true;$("summary").textContent="Calculate a new estimate."; $("orderStatus").textContent="No current order report.";}
 $("quote").addEventListener("input",invalidate);
 const currencyField=$("quote").elements.namedItem("currency");
 currencyField.addEventListener("change",()=>{invalidate();for(const key of ["service","tax","labor","creative","thirdParty","processor","other"])$("quote").elements.namedItem(key).value="";$("summary").textContent="Currency changed. Enter all amounts again in the selected currency. No conversion has been performed.";});
 $("resumeQuote").addEventListener("change",async()=>{
  const input=$("resumeQuote"),file=input.files[0];
  if(!file)return;
  invalidate();const epoch=editEpoch;
  $("events").value="";
  try{
   if(file.size>100000)throw Error("Select a private estimate JSON under 100 KB.");
   const envelope=JSON.parse(await file.text());
   if(epoch!==editEpoch||input.files[0]!==file)return;
   if(!envelope||typeof envelope!=="object"||Array.isArray(envelope)||!Object.hasOwn(envelope,"input"))throw Error("Select a private estimate exported by this desk.");
   // Recalculate from inputs; never trust the imported estimate or order/payment state.
   const restored=estimateQuote(envelope.input),fields=$("quote").elements;
   const usd=c=>(c/100).toFixed(2);
   const values={quoteId:restored.quoteId,customer:restored.customer,market:restored.market,scope:restored.scope,schedule:restored.schedule,revisions:String(restored.revisions),packageKind:restored.packageKind,fulfillmentVersion:restored.fulfillmentVersion,currency:restored.currency,service:usd(restored.subtotal),tax:usd(restored.tax),...restored.policies};
   for(const category of ["labor","creative","thirdParty","processor","other"])values[category]=usd(restored.costs[category+"Cents"]);
   for(const [key,value] of Object.entries(values))fields.namedItem(key).value=value;
   // Imported tax/policy data can be stale. Require fresh tax entry and explicit recalculation.
   fields.namedItem("tax").value="";
   $("summary").textContent="Private quote inputs restored. Reverify tax and policy versions, then calculate a new draft. No acceptance, payment or delivery evidence restored.";
   fields.namedItem("tax").focus();
  }catch{if(epoch===editEpoch&&input.files[0]===file)$("summary").textContent="Private estimate could not be restored. Re-enter verified quote inputs.";}
  finally{if(input.files[0]===file)input.value="";}
 });
 $("planningPreset").addEventListener("click",()=>{
  const form=$("quote"),fields=form.elements;
  // Fill proposed commercial inputs only. Do not invent a customer, market,
  // policy version, tax clearance or order evidence. Never send or charge.
  invalidate();
  const preset={packageKind:"planning",fulfillmentVersion:"legacy",currency:"USD",scope:"Five planning deliverables only: discovery brief, channel suitability plan, creative direction, coordination schedule and final planning summary. No finished artwork, creator booking or paid placements.",schedule:"Proposed 3 business days after written acceptance and complete inputs; subject to operator confirmation.",revisions:"1",service:"149.00",tax:"",labor:"60.00",creative:"0.00",thirdParty:"0.00",processor:"5.00",other:"5.00",termsVersion:"PENDING",refundVersion:"PENDING",privacyVersion:"PENDING",supportContact:"PENDING"};
  for(const [key,value] of Object.entries(preset))fields.namedItem(key).value=value;
  for(const key of ["quoteId","customer","market"])fields.namedItem(key).value="";
  $("events").value="";
  $("summary").textContent="Planning pilot loaded: estimated cost $70; $149 total only if tax is verified as zero. Enter actual quote ID, customer and market; enter the verified tax amount explicitly (0 only if verified), and confirm policy and support before review. No payment authorization.";
  fields.namedItem("quoteId").focus();
 });
 $("starterPreset").addEventListener("click",()=>{
  const fields=$("quote").elements;invalidate();
  const preset={packageKind:"starter",fulfillmentVersion:"starter-2026-12-01",currency:"USD",scope:"Two static or carousel creatives, one short social or vertical video, three advertising copy sets in one primary language. One revision. No advertising media expenditure or ongoing advertising management.",schedule:"Estimated 48–72 hours after confirmed payment and complete brief and usable materials.",revisions:"1",service:"149.00",tax:"",labor:"",creative:"",thirdParty:"",processor:"",other:"",termsVersion:"PENDING",refundVersion:"PENDING",privacyVersion:"PENDING",supportContact:"PENDING"};
  for(const [key,value] of Object.entries(preset))fields.namedItem(key).value=value;
  for(const key of ["quoteId","customer","market"])fields.namedItem(key).value="";
  $("events").value="";
  $("summary").textContent="Current Starter Package loaded. Enter actual costs, customer, market, tax and policy versions. No payment or delivery authorized.";
  fields.namedItem("quoteId").focus();
 });
 $("quote").addEventListener("submit",e=>{
  e.preventDefault();invalidate();
  try{
   const f=new FormData(e.currentTarget),val=k=>String(f.get(k)??"");
   const cents=k=>{const s=val(k);if(!/^\d{1,7}(?:\.\d{1,2})?$/.test(s))throw Error("Invalid amount in selected currency: "+k);return Math.round(Number(s)*100)};
   raw={packageKind:val("packageKind"),fulfillmentVersion:val("packageKind")==="starter"?val("fulfillmentVersion"):"legacy",quoteId:val("quoteId"),currency:val("currency"),internationalPlanningOnly:val("currency")!=="USD",customer:val("customer"),market:val("market"),scope:val("scope"),schedule:val("schedule"),revisions:Number(val("revisions")),serviceCents:cents("service"),taxCents:cents("tax"),costs:Object.fromEntries(["labor","creative","thirdParty","processor","other"].map(k=>[k+"Cents",cents(k)])),policies:Object.fromEntries(["termsVersion","refundVersion","privacyVersion","supportContact"].map(k=>[k,val(k)]))};
   quote=estimateQuote(raw);
   const usd=c=>(c/100).toFixed(2)+" "+quote.currency;
   $("summary").textContent="Customer total "+usd(quote.total)+" | Estimated costs "+usd(quote.costTotal)+" | Estimated contribution "+usd(quote.contribution)+" | Margin "+(quote.marginBps/100).toFixed(2)+"%";
   for(const id of ["private","proposal"])$(id).disabled=false;
   $("report").disabled=quote.currency!=="USD";
   if(quote.currency!=="USD")$("orderStatus").textContent="Native-currency planning draft only. Payment and order evidence replay are USD-only; no FX conversion or checkout authorized.";
  }catch(err){invalidate();$("summary").textContent=err.message;}
 });
 $("private").addEventListener("click",()=>{if(quote)save(JSON.stringify({input:raw,estimate:quote},null,2),"PRIVATE-"+quote.quoteId+".json");});
 $("proposal").addEventListener("click",()=>{if(quote)save(customerDraft(quote),quote.quoteId+"-DRAFT.md","text/markdown");});
 $("events").addEventListener("change",()=>{eventEpoch++;clearPaymentDraft();$("orderStatus").textContent="Order evidence changed. Recalculate report.";});
 $("report").addEventListener("click",async()=>{
  const current=quote,epoch=++eventEpoch;clearPaymentDraft();if(!current||current.currency!=="USD")return;
  try{const file=$("events").files[0];if(!file||file.size>1000000)throw Error("Select a private events JSON array under 1 MB");
   const events=JSON.parse(await file.text());if(current!==quote||epoch!==eventEpoch||$("events").files[0]!==file)return;
   const report=replayOrder(current,events,deliverables);
   const assignments=Object.values(report.assignments),complete=assignments.filter(a=>a.status==="COMPLETE_REPORTED").length;
   $("orderStatus").textContent=report.status+" | "+report.events+" events | "+complete+"/"+assignments.length+" deliverables reported complete"+(["starter-2026-11-30","starter-2026-12-01"].includes(report.fulfillmentVersion)?" | Revisions "+report.revisionRoundsUsed+"/1 | Customer approval "+(report.customerApproval?"reported":"not recorded"):"")+(report.intakeStatus?" | Intake "+report.intakeStatus+(report.deliveryTarget?" | 48h target "+report.deliveryTarget.target48hAt+" | 72h target "+report.deliveryTarget.target72hAt:"")+(report.initialDeliveryWithinTarget===null?"":" | Initial delivery "+(report.initialDeliveryWithinTarget?"within target":"late")):"")+" | Operator-reported, not independently verified.";
   save(JSON.stringify(report,null,2),"PRIVATE-"+current.quoteId+"-order.json");
   if(report.status==="AWAITING_PAYMENT"&&!heldQuotes.has(current.quoteId)&&current.packageKind==="starter"&&current.subtotal===14900&&current.total===14900){
    const url=new URL("https://buy.stripe.com/14A00j8fN6El79Q8Df0Jq00");
    url.searchParams.set("client_reference_id",current.quoteId);
    paymentDraft=url.href;
    $("paymentDraft").textContent="Private payment-link draft — verify actual merchant, product, agreed scope and tax before sharing: "+paymentDraft;
    $("copyPaymentDraft").disabled=false;
   }
  }catch(err){if(current===quote&&epoch===eventEpoch)$("orderStatus").textContent=err.message;}
 });
 $("recordException").addEventListener("click",async()=>{
  const current=quote,epoch=++eventEpoch,file=$("events").files[0];
  clearPaymentDraft();
  if(!current||current.currency!=="USD"){$("orderStatus").textContent="Order exception recording requires an existing USD order estimate.";return;}
  try{
   if(!file||file.size>1000000)throw Error("Select the current private order event history under 1 MB.");
   const reason=$("exceptionReason").value,operator=$("exceptionOperator").value.trim(),caseReference=$("exceptionCase").value.trim(),evidenceRef=$("exceptionEvidence").value.trim();
   if(!$("exceptionConfirm").checked)throw Error("Confirm this is a genuine reported case for the current quote.");
   const events=JSON.parse(await file.text());
   if(current!==quote||epoch!==eventEpoch||$("events").files[0]!==file)return;
   const prior=replayOrder(current,events,deliverables);
   if(prior.status==="EXCEPTION_REVIEW_REQUIRED"||heldQuotes.has(current.quoteId))throw Error("This order already has a recorded or locally prepared hold.");
   const event={type:"EXCEPTION_RECORDED",quoteId:current.quoteId,id:crypto.randomUUID(),at:new Date().toISOString().replace(/\.\d{3}Z$/,"Z"),operator,evidenceRef,reason,caseReference};
   const updated=[...events,event],report=replayOrder(current,updated,deliverables);
   if(report.status!=="EXCEPTION_REVIEW_REQUIRED")throw Error("Exception hold not recorded.");
   heldQuotes.add(current.quoteId);
   $("orderStatus").textContent="EXCEPTION_REVIEW_REQUIRED — "+reason+". Save the updated private event file, replace the old local history, and refer the case for authorized review. No refund or cancellation executed.";
   $("exceptionConfirm").checked=false;
   save(JSON.stringify(updated,null,2),"PRIVATE-"+current.quoteId+"-held-events.json");
  }catch(err){if(current===quote&&epoch===eventEpoch)$("orderStatus").textContent=err.message;}
 });
 $("copyPaymentDraft").addEventListener("click",()=>{if(paymentDraft&&quote&&!heldQuotes.has(quote.quoteId))save(paymentDraft+"\n","PRIVATE-"+quote.quoteId+"-checkout-link-DRAFT.txt","text/plain");});
}
const args=process.argv.slice(2);
if(args.length!==2)throw Error("Usage: node scripts/alpha346-build-commercial-desk.mjs CREATIVE_DESK.html NEW_DASHBOARD.html");
const creative=await readFile(args[0],"utf8");
if(creative.length>1000000||!creative.includes("<title>ALPHA Creative Desk</title>"))throw Error("Use the HTML generated by ALPHA Creative Desk.");
const attr=s=>s.replace(/[&"<>]/g,c=>({"&":"&amp;",'"':"&quot;","<":"&lt;",">":"&gt;"}[c]));
const field=(name,label,value,type="text")=>'<label>'+label+'<input required name="'+name+'" type="'+type+'" value="'+attr(value)+'"></label>';
const fields=[["quoteId","Quote ID",""],["customer","Customer business",""],["market","Market",""],["scope","Scope (asset count, formats, rights, review)",""],["schedule","Proposed schedule",""],["revisions","Included revisions","1","number"],["service","Service in selected currency before tax","149.00"],["tax","Tax in selected currency (enter 0 only if verified)",""],["labor","Labor estimate (selected currency)","0.00"],["creative","Creative estimate (selected currency)","0.00"],["thirdParty","Third-party estimate (selected currency)","0.00"],["processor","Processing estimate (selected currency)","0.00"],["other","Other estimate (selected currency)","0.00"],["termsVersion","Terms version","PENDING"],["refundVersion","Refund policy version","PENDING"],["privacyVersion","Privacy version","PENDING"],["supportContact","Support contact","PENDING"]].map(a=>field(...a)).join("");
const html=`<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src blob: data:; frame-src 'self' about:; connect-src 'none'; form-action 'none'; base-uri 'none'"><title>ALPHA Commercial Desk</title><style>body{font:16px system-ui;background:#f6f5fa;color:#201b32;margin:0}main{max-width:1160px;margin:auto;padding:24px}section{background:white;border:1px solid #ddd9e8;border-radius:12px;padding:20px;margin:18px 0}form{display:grid;grid-template-columns:repeat(auto-fit,minmax(240px,1fr));gap:12px}label{display:grid;gap:5px}input,button{font:inherit;padding:9px;border:1px solid #aaa;border-radius:6px;min-width:0}button{background:#292553;color:white;cursor:pointer;margin:5px}button:disabled{opacity:.45}iframe{width:100%;height:950px;border:0}p{line-height:1.5}</style></head><body><main><h1>ALPHA Commercial Desk</h1><p>Private offline operator workflow: draft creative production, quote preparation and order evidence tracking. No payments, messages or publication are executed. Do not share private exports.</p><section><h2>Prospect review and commercial assessment</h2><p>Import a private review snapshot or existing triage JSON. Recalculate from the underlying review fields; imported totals and authority claims are not trusted. This is local assessment only, not live verification, qualification, outreach, payment or publication.</p><label>Private review JSON<input id="triageFile" type="file" accept=".json,application/json"></label><button id="triageRun" type="button">Assess review evidence</button><div id="triageResult" role="status"></div><button id="triageExport" type="button" disabled>Download private assessment</button></section><section><h2>1. Creative production</h2><iframe title="ALPHA Creative Desk" sandbox="allow-scripts allow-downloads allow-forms" srcdoc="${attr(creative)}"></iframe></section><section><h2>2. Quotation and estimated costs</h2><label>Resume private estimate (local JSON only)<input id="resumeQuote" type="file" accept=".json,application/json"></label><p>Restores draft inputs only; verify tax and policies again. No customer acceptance or payment status is imported.</p><form id="quote"><label>Service package<select name="packageKind"><option value="planning">Campaign Planning &amp; Coordination</option><option value="starter">Digital Advertising Starter Package — $149</option></select></label><label>Starter fulfillment version<select name="fulfillmentVersion"><option value="starter-2026-12-01">Current: 2 static, 1 video, 3 copy sets; approved intake and delivery target</option><option value="starter-2026-11-30">Prior Starter records only (no intake tracking)</option><option value="legacy">Legacy: previously issued scope only</option></select></label><label>Quote currency (no conversion)<select name="currency"><option>USD</option><option>PHP</option><option>MYR</option><option>IDR</option><option>COP</option><option>DOP</option><option>PAB</option><option>THB</option></select></label>${fields}<button id="starterPreset" type="button">Load current $149 Starter Package</button><button id="planningPreset" type="button">Load planning pilot estimates</button><button type="submit">Calculate draft quote</button></form><p role="status" id="summary">Calculate an estimate.</p><button id="private" disabled>Download private estimate</button><button id="proposal" disabled>Download customer draft</button></section><section><h2>3. International estimate portfolio</h2><p>Import existing private estimate exports to calculate draft totals, costs and contribution separately for each currency. No FX or verified revenue.</p><label>Private estimate JSON files<input id="portfolioFiles" type="file" accept=".json,application/json" multiple></label><button type="button" id="portfolioRun">Calculate portfolio</button><div id="portfolioResult" role="status"></div><button type="button" id="portfolioExport" disabled>Download private portfolio report</button></section><section><h2>4. Fulfillment evidence</h2><p>Import the private order event JSON array for the current quotation. Evidence is operator-reported, not a verified payment or accounting record. For the current Starter Package, record six completed outputs, the delivery reference, at most one revision round, and customer approval of the latest delivery before closing.</p><label>Order events JSON<input id="events" type="file" accept=".json,application/json"></label><button id="report" disabled>Validate and export private order report</button><p id="orderStatus" role="status">No current order report.</p><details><summary>Record a cancellation, refund request, dispute or delivery complaint</summary><p>Private local evidence only. Select the current quote and its existing order events above. This prepares an updated held event file; it does not change any hosted order, send a message or authorize a refund.</p><label>Reported exception<select id="exceptionReason"><option value="CANCELLATION_REQUEST">Cancellation request</option><option value="REFUND_REQUEST">Refund request</option><option value="PAYMENT_DISPUTE">Payment dispute</option><option value="DELIVERY_COMPLAINT">Delivery complaint</option></select></label><label>Operator ID<input id="exceptionOperator" maxlength="128"></label><label>Private support case reference<input id="exceptionCase" maxlength="128"></label><label>Private evidence reference<input id="exceptionEvidence" maxlength="128"></label><label><span><input type="checkbox" id="exceptionConfirm"> Confirm genuine reported case for current quote</span></label><button id="recordException" type="button">Prepare and download held event history</button></details><p id="paymentDraft" role="status" style="overflow-wrap:anywhere"></p><button id="copyPaymentDraft" disabled>Download private payment-link draft</button><p>For the intake-gated Starter version, import an order event of type INTAKE_APPROVED after acceptance with completeBrief, usableAssets, rightsConfirmed and languageConfirmed all true and a private briefReference, in addition to the existing event ID, quote ID, UTC timestamp, operator and evidence reference. The 48–72-hour target starts at the later of reported payment and intake approval. Do not include customer assets or personal data in event references.</p><p>International non-USD estimates are planning drafts only; the existing order and payment workflow remains USD-only. For a reviewed Starter Package $149 total order awaiting payment only. Planning quotes cannot generate this Stripe link. The link contains the non-secret quote reference; this is not verified payment or permission to send a link.</p></section></main><script>const deliverables=${JSON.stringify(deliverables)};\n${estimateQuote.toString()}\n${customerDraft.toString()}\n${summarizeQuotePortfolio.toString()}\n${replayOrder.toString()}\n${assessProspectReviews.toString()}\n(${desk.toString()})();</script></body></html>`;
await writeFile(args[1],html,{flag:"wx",mode:0o600});
console.log("Offline commercial desk built.");
