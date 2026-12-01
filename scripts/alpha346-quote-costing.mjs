// ALPHA-346 operator-run proposal preparation and private estimated cost worksheet.
// Node 20+: node scripts/alpha346-quote-costing.mjs INPUT.json NEW_OUTPUT_DIRECTORY
// Does not send a proposal, collect payment, approve terms or start fulfillment.
import {readFile,mkdir,writeFile} from "node:fs/promises";
import {join} from "node:path";
import {pathToFileURL} from "node:url";
import assert from "node:assert/strict";
import {deliverables} from "./alpha346-manual-proposal-gate.mjs";
export function estimateQuote(input) {
  if(!input||typeof input!=="object"||Array.isArray(input))throw Error("Expected quote input");
  const text=(v,name,max=200)=>{if(typeof v!=="string"||!v.trim()||v.trim().length>max||/[\u0000-\u001f\u007f]/.test(v))throw Error("Invalid "+name);return v.trim();};
  const money=(v,name)=>{if(!Number.isSafeInteger(v)||v<0||v>100000000)throw Error("Invalid cents: "+name);return v;};
  const id=text(input.quoteId,"quote ID",64);
  if(!/^[A-Za-z0-9_-]+$/.test(id))throw Error("Quote ID must use letters, digits, underscores or hyphens");
  const packageKind=input.packageKind??"planning";
  const fulfillmentVersion=input.fulfillmentVersion??"legacy";
  if(!["legacy","starter-2026-11-30","starter-2026-12-01"].includes(fulfillmentVersion)||fulfillmentVersion!=="legacy"&&packageKind!=="starter")throw Error("Invalid fulfillment version");
  const international=input.currency!=="USD";
  if(international&&(input.internationalPlanningOnly!==true||packageKind!=="planning"||!["PHP","MYR","IDR","COP","DOP","PAB","THB"].includes(input.currency)))throw Error("International drafts require an explicitly selected supported planning currency; Starter and payment replay remain USD only.");
  if(!["planning","starter"].includes(packageKind))throw Error("Unknown service package");
  const subtotal=money(input.serviceCents,"service price"),tax=money(input.taxCents,"tax");
  if(packageKind==="starter"&&subtotal!==14900)throw Error("Starter service price must be $149 USD before separately agreed tax");
  if(subtotal===0)throw Error("Service price must be positive");
  const costs={};
  for(const k of ["laborCents","creativeCents","thirdPartyCents","processorCents","otherCents"])costs[k]=money(input.costs?.[k],k);
  const costTotal=Object.values(costs).reduce((a,b)=>a+b,0);
  const contribution=subtotal-costTotal;
  const marginBps=Math.round(contribution*10000/subtotal);
  const revisions=input.revisions;
  if(!Number.isInteger(revisions)||revisions<0||revisions>20)throw Error("Invalid revision count");
  if(fulfillmentVersion!=="legacy"&&revisions!==1)throw Error("Current Starter Package includes one revision round");
  const customer=text(input.customer,"customer"),market=text(input.market,"market"),scope=text(input.scope,"scope",500),schedule=text(input.schedule,"schedule",300);
  const policies={};
  for(const k of ["termsVersion","refundVersion","privacyVersion","supportContact"])policies[k]=text(input.policies?.[k],k);
  return {quoteId:id,packageKind,fulfillmentVersion,currency:input.currency,internationalPlanningOnly:international,customer,market,scope,schedule,revisions,policies,subtotal,tax,total:subtotal+tax,costs,costTotal,contribution,marginBps,status:"DRAFT_NOT_SENT",costStatus:"ESTIMATED_NOT_ACTUAL",paymentStatus:"NOT_REQUESTED",fulfillmentStatus:"NOT_STARTED"};
}
// Private estimate portfolio only: never combines currencies or recognizes revenue.
export function summarizeQuotePortfolio(inputs) {
 if(!Array.isArray(inputs)||inputs.length<1||inputs.length>1000)throw Error("Select 1 to 1000 private quote inputs.");
 const seen=new Set(), groups=new Map();
 for(const input of inputs){
   const quote=estimateQuote(input);
   const key=quote.quoteId.toUpperCase();
   if(seen.has(key))throw Error("Duplicate quotation reference; select only one current draft per quote.");
   seen.add(key);
   if(!groups.has(quote.currency))groups.set(quote.currency,{currency:quote.currency,quoteCount:0,subtotal:0,tax:0,total:0,costTotal:0,contribution:0,negativeContributionCount:0});
   const group=groups.get(quote.currency);group.quoteCount++;
   for(const field of ["subtotal","tax","total","costTotal","contribution"])group[field]+=quote[field];
   if(quote.contribution<0)group.negativeContributionCount++;
 }
 const currencies=Array.from(groups.values()).sort((a,b)=>a.currency.localeCompare(b.currency)).map(group=>({...group,marginBps:Math.round(group.contribution*10000/group.subtotal)}));
 return {status:"DRAFT_ESTIMATES_ONLY",quoteCount:inputs.length,currencies,combinedCurrencyTotal:null,fxApplied:false,revenueRecognized:false,paymentVerified:false};
}
// REV-007: country-level reporting from independently reconciled period totals.
// Missing data stays null; quotes and operator-reported payments are not cash evidence.
export const commercialTerritories=Object.freeze([
 ["CO","Medellín"],["RO","Bucharest"],["DO","Santo Domingo"],["PH","Manila"],
 ["MY","Kuala Lumpur"],["PT","Lisbon"],["LT","Vilnius"],["ES","Madrid"]
].map(([countryCode,city])=>Object.freeze({countryCode,city})));
// Version 2 separates cash, earned revenue, refund adjustments and expense classes.
// Amounts are USD cents from operator-provided reconciliations, never provider-verified here.
export function summarizeCommercialTerritoriesV2(input){
 if(!input||input.schema!=="alpha-commercial-country-reconciliation/v2"||input.currency!=="USD"||!Array.isArray(input.countries))throw Error("Expected version 2 USD commercial reconciliation");
 const date=v=>typeof v==="string"&&/^\d{4}-\d{2}-\d{2}$/.test(v)&&Number.isFinite(Date.parse(v+"T00:00:00Z"))&&new Date(v+"T00:00:00Z").toISOString().slice(0,10)===v;
 if(!date(input.periodStart)||!date(input.periodEnd)||input.periodStart>input.periodEnd)throw Error("Invalid reporting period");
 const counts=["prospects_discovered","qualified","outreach_sent","interested","proposals","paid_orders"];
 const cash=["gross_customer_payments","taxes_collected","cash_refunds"];
 const revenue=["recognized_revenue_before_refunds","revenue_refund_adjustments"];
 const direct=["cac","ai_provider_cost","creative_production_cost_excluding_ai","human_fulfillment_cost","stripe_fees","other_direct_cost"];
 const overhead=["allocated_overhead"];
 const financial=[...cash,...revenue,...direct,...overhead];
 const groups=[["cashEvidenceRef",cash],["revenueEvidenceRef",revenue],["costEvidenceRef",direct],["overheadEvidenceRef",overhead]];
 const evidence=(v)=>typeof v==="string"&&/^[A-Za-z0-9][A-Za-z0-9._:-]{0,199}$/.test(v);
 const byCountry=new Map();
 for(const row of input.countries){
  if(!row||!commercialTerritories.some(t=>t.countryCode===row.countryCode)||byCountry.has(row.countryCode))throw Error("Unknown or duplicate country");
  // Reject ambiguous legacy fields rather than silently counting them again.
  for(const field of ["gross_revenue","fulfillment_cost","fees","refunds","net_contribution","recognized_net_revenue","operating_profit","contribution_margin_bps"])if(Object.hasOwn(row,field))throw Error("Ambiguous or derived input: "+field);
  if(!evidence(row.evidenceRef))throw Error("Country source evidence reference required");
  const clean={evidenceRef:row.evidenceRef};
  for(const field of [...counts,...financial]){
   const value=row[field]??null;
   if(value!==null&&(!Number.isSafeInteger(value)||value<0||value>1000000000000))throw Error("Invalid "+field);
   clean[field]=value;
  }
  for(const [key,fields] of groups){
   const value=row[key]??null;
   if((value!==null&&!evidence(value))||(fields.some(field=>clean[field]!==null)&&!evidence(value)))throw Error("Missing or invalid "+key);
   clean[key]=value;
  }
  if(clean.gross_customer_payments!==null&&clean.taxes_collected!==null&&clean.taxes_collected>clean.gross_customer_payments)throw Error("Collected tax exceeds gross customer payments");
  byCountry.set(row.countryCode,clean);
 }
 const countries=commercialTerritories.map(t=>{
  const row=byCountry.get(t.countryCode)??Object.fromEntries([...counts,...financial,"evidenceRef",...groups.map(g=>g[0])].map(k=>[k,null]));
  // Recognition is not inferred from cash, paid-order counts or payment fees.
  // Cash refunds can include taxes and prior-period items: only the distinct revenue adjustment reduces recognized revenue.
  const recognized=revenue.every(k=>row[k]!==null)?row.recognized_revenue_before_refunds-row.revenue_refund_adjustments:null;
  const contribution=recognized!==null&&direct.every(k=>row[k]!==null)?recognized-direct.reduce((sum,k)=>sum+row[k],0):null;
  const exactMargin=contribution!==null&&recognized>0?(BigInt(contribution)*10000n+(contribution>=0?BigInt(recognized)/2n:-BigInt(recognized)/2n))/BigInt(recognized):null;
  const margin=exactMargin!==null&&exactMargin<=BigInt(Number.MAX_SAFE_INTEGER)&&exactMargin>=-BigInt(Number.MAX_SAFE_INTEGER)?Number(exactMargin):null;
  const marginStatus=margin!==null?"CALCULATED":exactMargin!==null?"OUT_OF_SAFE_RANGE":recognized===null||contribution===null?"INCOMPLETE":"NONPOSITIVE_REVENUE";
  return {...t,...row,recognized_net_revenue:recognized,net_contribution:contribution,contribution_margin_bps:margin,contribution_margin_status:marginStatus,operating_profit:contribution!==null&&row.allocated_overhead!==null?contribution-row.allocated_overhead:null};
 });
 return {schema:input.schema,currency:"USD",moneyUnit:"cents",periodStart:input.periodStart,periodEnd:input.periodEnd,sourceStatus:"OPERATOR_REPORTED_RECONCILIATION_NOT_INDEPENDENTLY_VERIFIED",paymentVerified:false,ledgerPosted:false,countries};
}
export function summarizeCommercialTerritories(input){
 if(input?.schema==="alpha-commercial-country-reconciliation/v2")return summarizeCommercialTerritoriesV2(input);
 if(!input||input.currency!=="USD"||!Array.isArray(input.countries))throw Error("Expected USD commercial snapshot");
 const validDate=v=>typeof v==="string"&&/^\d{4}-\d{2}-\d{2}$/.test(v)&&Number.isFinite(Date.parse(v+"T00:00:00Z"))&&new Date(v+"T00:00:00Z").toISOString().slice(0,10)===v;
 if(!validDate(input.periodStart)||!validDate(input.periodEnd)||input.periodStart>input.periodEnd)throw Error("Invalid reporting period");
 const counts=["prospects_discovered","qualified","outreach_sent","interested","proposals","paid_orders"];
 const financial=["gross_revenue","cac","fulfillment_cost","fees","refunds"];
 const byCountry=new Map();
 for(const row of input.countries){
  if(!row||!commercialTerritories.some(t=>t.countryCode===row.countryCode)||byCountry.has(row.countryCode))throw Error("Unknown or duplicate country");
  if(typeof row.evidenceRef!=="string"||!row.evidenceRef.trim()||row.evidenceRef.length>200)throw Error("Source evidence reference required");
  const clean={evidenceRef:row.evidenceRef};
  for(const field of [...counts,...financial]){
   const value=row[field]??null;
   if(value!==null&&(!Number.isSafeInteger(value)||value<0||value>1000000000000))throw Error("Invalid "+field);
   clean[field]=value;
  }
  if((clean.paid_orders===0&&clean.gross_revenue>0)||(clean.paid_orders>0&&clean.gross_revenue===0))throw Error("Paid order and gross revenue mismatch");
  byCountry.set(row.countryCode,clean);
 }
 const countries=commercialTerritories.map(t=>{
  const row=byCountry.get(t.countryCode)??Object.fromEntries([...counts,...financial,"evidenceRef"].map(k=>[k,null]));
  const net=financial.every(k=>row[k]!==null)?row.gross_revenue-row.cac-row.fulfillment_cost-row.fees-row.refunds:null;
  return {...t,...row,net_contribution:net};
 });
 return {currency:"USD",moneyUnit:"cents",periodStart:input.periodStart,periodEnd:input.periodEnd,sourceStatus:"INPUT_RECONCILIATION_REQUIRED",countries};
}
const example={
  "quoteId": "ALPHA-SAMPLE-001",
  "currency": "USD",
  "customer": "Example business (fictional)",
  "market": "Example market",
  "scope": "Five planning deliverables, no finished advertising media",
  "schedule": "Proposed delivery timing to be confirmed",
  "revisions": 1,
  "serviceCents": 14900,
  "taxCents": 0,
  "costs": {
    "laborCents": 6000,
    "creativeCents": 0,
    "thirdPartyCents": 0,
    "processorCents": 500,
    "otherCents": 500
  },
  "policies": {
    "termsVersion": "PENDING",
    "refundVersion": "PENDING",
    "privacyVersion": "PENDING",
    "supportContact": "PENDING"
  }
};
export function customerDraft(q){
 const dollars=c=>(q.currency==="USD"?"$":"")+(c/100).toFixed(2)+" "+q.currency;
 const md=s=>s.replace(/[\\`*_{}\[\]()<>#|!~]/g,"\\$&");
 return [
 q.packageKind==="starter"?"# ALPHA GLOBAL MEDIA LLC — Digital Advertising Starter Package":"# ALPHA GLOBAL MEDIA LLC — Campaign Planning & Coordination",
 "**DRAFT — NOT AN OFFER OR INVOICE; review before sending**",
 "Quote: "+md(q.quoteId),"Customer: "+md(q.customer),"Market: "+md(q.market),
 "","## Scope",md(q.scope),"",
 ...(["starter-2026-11-30","starter-2026-12-01"].includes(q.fulfillmentVersion)?["static_or_carousel_creative_1","static_or_carousel_creative_2","short_vertical_or_social_video","advertising_copy_set_1","advertising_copy_set_2","advertising_copy_set_3"]:q.packageKind==="starter"?["brand_and_campaign_brief","custom_advertising_artwork","promotional_content_design","digital_marketing_materials","customer_review_and_delivery"]:deliverables).map((d,i)=>(i+1)+". "+d.replaceAll("_"," ")),
 "",q.packageKind==="starter"?"Exclusions: No advertising media expenditure, ongoing advertising management, booked creators, paid placement, publication, guaranteed audience or results. Specify formats, usage rights and acceptance in the written scope.":"Exclusions: No finished advertising media, booked creators, paid placement, publication, guaranteed audience or results.",
 "","Proposed schedule: "+md(q.schedule),"Included revisions: "+q.revisions,
 "","## Proposed price","Service: "+dollars(q.subtotal),"Tax (operator-entered, verify applicability): "+dollars(q.tax),"Total: "+dollars(q.total),
 "","Terms: "+md(q.policies.termsVersion),"Cancellation/refund: "+md(q.policies.refundVersion),"Privacy: "+md(q.policies.privacyVersion),"Support: "+md(q.policies.supportContact),
 "",...(q.internationalPlanningOnly?["Native-currency estimate only. Amounts were entered in "+q.currency+"; no FX conversion or payment mechanism is authorized."]:[]),
 "Written scope, policy, tax, merchant and customer approval required. No payment requested, no order accepted and no delivery initiated."
 ].join("\n")+"\n";
}
function selfTest(){
 const q=estimateQuote(example);
 assert.equal(q.total,14900);assert.equal(q.costTotal,7000);assert.equal(q.contribution,7900);assert.equal(q.marginBps,5302);
 assert.ok(estimateQuote({...example,costs:{...example.costs,laborCents:20000}}).contribution<0);
 for(const change of [{taxCents:-1},{currency:"PHP"},{serviceCents:0},{costs:{...example.costs,processorCents:undefined}},{scope:"line\nbreak"}])assert.throws(()=>estimateQuote({...example,...change}));
 const draft=customerDraft(q);assert.ok(draft.includes("$149.00 USD"));assert.ok(draft.includes("DRAFT"));assert.ok(!draft.includes("$70.00"));assert.ok(!draft.includes("marginBps"));
 const starter=estimateQuote({...example,packageKind:"starter",scope:"Custom artwork and agreed promotional materials"});
 assert.equal(starter.packageKind,"starter");assert.match(customerDraft(starter),/custom advertising artwork/);assert.match(customerDraft(starter),/promotional content design/);assert.doesNotMatch(customerDraft(starter),/No finished advertising media/);assert.throws(()=>estimateQuote({...example,packageKind:"starter",serviceCents:14800}));assert.throws(()=>estimateQuote({...example,packageKind:"unknown"}));
 for(const currency of ["PHP","MYR","IDR","COP","DOP","PAB","THB"]){const native=estimateQuote({...example,currency,internationalPlanningOnly:true});assert.equal(native.currency,currency);assert.equal(native.total,14900);assert.equal(native.internationalPlanningOnly,true);assert.ok(customerDraft(native).includes("149.00 "+currency));assert.ok(!customerDraft(native).includes("$149.00 USD"));}
 assert.throws(()=>estimateQuote({...example,currency:"JPY",internationalPlanningOnly:true}));assert.throws(()=>estimateQuote({...example,currency:"PHP",internationalPlanningOnly:true,packageKind:"starter"}));
 const portfolio=summarizeQuotePortfolio([example,{...example,quoteId:"PHP-1",currency:"PHP",internationalPlanningOnly:true},{...example,quoteId:"USD-2",costs:{...example.costs,laborCents:20000}}]);
 assert.equal(portfolio.quoteCount,3);assert.equal(portfolio.currencies.length,2);assert.equal(portfolio.combinedCurrencyTotal,null);
 const usd=portfolio.currencies.find(x=>x.currency==="USD");assert.equal(usd.total,29800);assert.equal(usd.costTotal,28000);assert.equal(usd.contribution,1800);assert.equal(usd.negativeContributionCount,1);
 assert.equal(portfolio.currencies.find(x=>x.currency==="PHP").total,14900);assert.equal(portfolio.revenueRecognized,false);
 assert.throws(()=>summarizeQuotePortfolio([example,{...example,quoteId:example.quoteId.toLowerCase()}]));assert.throws(()=>summarizeQuotePortfolio([]));assert.throws(()=>summarizeQuotePortfolio([example,{...example,quoteId:"BAD",taxCents:-1}]));
 const currentStarter=estimateQuote({...example,packageKind:"starter",fulfillmentVersion:"starter-2026-11-30",scope:"Two static creatives, one short video and three copy sets, one language",schedule:"48–72 hours after payment and complete brief"});
 const gatedStarter=estimateQuote({...example,packageKind:"starter",fulfillmentVersion:"starter-2026-12-01",scope:"Two graphics, one video, three copy sets"});assert.match(customerDraft(gatedStarter),/short vertical or social video/);assert.throws(()=>estimateQuote({...example,packageKind:"starter",fulfillmentVersion:"starter-2026-12-01",revisions:2}));
 assert.match(customerDraft(currentStarter),/short vertical or social video/);assert.match(customerDraft(currentStarter),/advertising copy set 3/);assert.throws(()=>estimateQuote({...example,packageKind:"starter",fulfillmentVersion:"starter-2026-11-30",revisions:2}));assert.throws(()=>estimateQuote({...example,fulfillmentVersion:"starter-2026-11-30"}));
 const base={currency:"USD",periodStart:"2026-12-01",periodEnd:"2026-12-01",countries:[]};
 const actual={countryCode:"CO",evidenceRef:"fictional-reconciliation-fixture",paid_orders:1,gross_revenue:14900,cac:1000,fulfillment_cost:5000,fees:500,refunds:0};
 const report=summarizeCommercialTerritories({...base,countries:[actual]});
 assert.equal(report.countries.length,8);assert.equal(report.countries[0].net_contribution,8400);
 assert.equal(report.countries[1].gross_revenue,null);assert.equal(report.countries[1].net_contribution,null);
 assert.equal(summarizeCommercialTerritories({...base,countries:[{...actual,fees:null}]}).countries[0].net_contribution,null);
 assert.throws(()=>summarizeCommercialTerritories({...base,countries:[actual,actual]}));
 assert.throws(()=>summarizeCommercialTerritories({...base,countries:[{...actual,countryCode:"ID"}]}));
 assert.throws(()=>summarizeCommercialTerritories({...base,countries:[{...actual,paid_orders:0}]}));
 assert.throws(()=>summarizeCommercialTerritories({...base,countries:[{...actual,fees:-1}]}));
 assert.throws(()=>summarizeCommercialTerritories({...base,periodStart:"2026-02-31"}));
 const reconciled={countryCode:"RO",evidenceRef:"fixture-country",cashEvidenceRef:"fixture-cash",revenueEvidenceRef:"fixture-revenue",costEvidenceRef:"fixture-costs",overheadEvidenceRef:"fixture-overhead",paid_orders:1,gross_customer_payments:15900,taxes_collected:1000,cash_refunds:1200,recognized_revenue_before_refunds:14900,revenue_refund_adjustments:1000,cac:1000,ai_provider_cost:500,creative_production_cost_excluding_ai:1500,human_fulfillment_cost:2500,stripe_fees:500,other_direct_cost:100,allocated_overhead:800};
 const version2={...base,schema:"alpha-commercial-country-reconciliation/v2",countries:[reconciled]};
 const report2=summarizeCommercialTerritories(version2),ro=report2.countries.find(x=>x.countryCode==="RO");
 assert.equal(ro.recognized_net_revenue,13900);assert.equal(ro.net_contribution,7800);assert.equal(ro.contribution_margin_bps,5612);assert.equal(ro.operating_profit,7000);assert.equal(report2.paymentVerified,false);
 const absent=report2.countries.find(x=>x.countryCode==="CO");assert.equal(absent.net_contribution,null);assert.equal(absent.gross_customer_payments,null);
 const row2=changes=>summarizeCommercialTerritories({...version2,countries:[{...reconciled,...changes}]}).countries.find(x=>x.countryCode==="RO");
 assert.equal(row2({stripe_fees:null}).net_contribution,null);assert.equal(row2({allocated_overhead:null}).operating_profit,null);
 assert.equal(row2({recognized_revenue_before_refunds:0,revenue_refund_adjustments:1000}).contribution_margin_bps,null);
 assert.equal(row2({paid_orders:0,gross_customer_payments:0,taxes_collected:0,cash_refunds:20000}).recognized_net_revenue,13900);
 assert.equal(row2({human_fulfillment_cost:20000}).contribution_margin_bps,-6978);
 assert.equal(row2({recognized_revenue_before_refunds:1,revenue_refund_adjustments:0,human_fulfillment_cost:1000000000000}).contribution_margin_status,"OUT_OF_SAFE_RANGE");
 for(const change of [{taxes_collected:16000},{cashEvidenceRef:null},{stripe_fees:-1},{refunds:100},{net_contribution:1}])assert.throws(()=>row2(change));
 assert.throws(()=>summarizeCommercialTerritories({...version2,countries:[reconciled,reconciled]}));
 console.log("PASS: cent-based costing, native-currency planning drafts, loss detection, input validation, customer draft separation");
}
async function main(){
 const a=process.argv.slice(2);
 if(a.length===1&&a[0]==="--self-test"){selfTest();return;}
 if(a.length===3&&a[0]==="--country-report"){
  const report=summarizeCommercialTerritories(JSON.parse(await readFile(a[1],"utf8")));
  await writeFile(a[2],JSON.stringify(report,null,2)+"\n",{flag:"wx",mode:0o600});
  console.log("Private country report exported; no payment or database write performed.");return;
 }
 if(a.length!==2)throw Error("Usage: node scripts/alpha346-quote-costing.mjs INPUT.json NEW_OUTPUT_DIRECTORY");
 const quote=estimateQuote(JSON.parse(await readFile(a[0],"utf8")));
 await mkdir(a[1]);
 await writeFile(join(a[1],"PRIVATE-estimate.json"),JSON.stringify(quote,null,2)+"\n",{flag:"wx",mode:0o600});
 await writeFile(join(a[1],"customer-proposal-DRAFT.md"),customerDraft(quote),{flag:"wx",mode:0o600});
 console.log("Created private cost estimate and unsent customer proposal draft.");
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href)main().catch(e=>{console.error(e.message);process.exitCode=1;});
