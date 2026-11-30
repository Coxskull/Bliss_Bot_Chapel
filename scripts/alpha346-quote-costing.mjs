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
  const customer=text(input.customer,"customer"),market=text(input.market,"market"),scope=text(input.scope,"scope",500),schedule=text(input.schedule,"schedule",300);
  const policies={};
  for(const k of ["termsVersion","refundVersion","privacyVersion","supportContact"])policies[k]=text(input.policies?.[k],k);
  return {quoteId:id,packageKind,currency:input.currency,internationalPlanningOnly:international,customer,market,scope,schedule,revisions,policies,subtotal,tax,total:subtotal+tax,costs,costTotal,contribution,marginBps,status:"DRAFT_NOT_SENT",costStatus:"ESTIMATED_NOT_ACTUAL",paymentStatus:"NOT_REQUESTED",fulfillmentStatus:"NOT_STARTED"};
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
 ...(q.packageKind==="starter"?["brand_and_campaign_brief","custom_advertising_artwork","promotional_content_design","digital_marketing_materials","customer_review_and_delivery"]:deliverables).map((d,i)=>(i+1)+". "+d.replaceAll("_"," ")),
 "",q.packageKind==="starter"?"Exclusions: No booked creators, paid placement, publication, guaranteed audience or results. Specify asset count, formats, usage rights and acceptance in the written scope.":"Exclusions: No finished advertising media, booked creators, paid placement, publication, guaranteed audience or results.",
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
 console.log("PASS: cent-based costing, native-currency planning drafts, loss detection, input validation, customer draft separation");
}
async function main(){
 const a=process.argv.slice(2);
 if(a.length===1&&a[0]==="--self-test"){selfTest();return;}
 if(a.length!==2)throw Error("Usage: node scripts/alpha346-quote-costing.mjs INPUT.json NEW_OUTPUT_DIRECTORY");
 const quote=estimateQuote(JSON.parse(await readFile(a[0],"utf8")));
 await mkdir(a[1]);
 await writeFile(join(a[1],"PRIVATE-estimate.json"),JSON.stringify(quote,null,2)+"\n",{flag:"wx",mode:0o600});
 await writeFile(join(a[1],"customer-proposal-DRAFT.md"),customerDraft(quote),{flag:"wx",mode:0o600});
 console.log("Created private cost estimate and unsent customer proposal draft.");
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href)main().catch(e=>{console.error(e.message);process.exitCode=1;});
