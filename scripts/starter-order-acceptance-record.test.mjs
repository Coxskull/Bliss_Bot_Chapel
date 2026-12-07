import test from "node:test";
import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
const js=readFileSync(new URL("../frontend/public/advertiser-campaign-drafts.js",import.meta.url),"utf8");
test("accepted order record preserves scope and terms but never claims payment",()=>{
 const start=js.indexOf('const receipt=document.createElement("button");receipt.type="button";receipt.textContent="Save order acceptance record (TXT)"');
 const end=js.indexOf('const refresh=document.createElement("button");',start);
 assert.ok(start>js.indexOf('if(result.status==="OFFERED")'));
 assert.ok(end>start);
 const record=js.slice(start,end);
 for(const marker of ["!csrf","current!==generation","!card.isConnected","!receipt.isConnected","offerButton.disabled","result.offerId","row.campaignId","result.offerSha256","result.scope","result.terms","Not a tax invoice, payment receipt","text/plain;charset=utf-8","previewUrls.push(url)","/support.html"])assert.ok(record.includes(marker),marker);
 assert.doesNotMatch(record,/fetch\(|localStorage|sessionStorage|innerHTML/);
});

test("customer fulfillment tracking shows only fixed labels for allowlisted stages",()=>{
 const start=js.indexOf("const fulfillmentLabels={");
 const end=js.indexOf("offerPanel.appendChild(tracking);",start);
 assert.ok(start>0&&end>start);
 const section=js.slice(start,end);
 for(const stage of ["AWAITING_ACCEPTANCE","AWAITING_PAYMENT_INSTRUCTIONS","AWAITING_PAYMENT","IN_PRODUCTION","PRODUCTION_REVIEW",
   "PACKAGE_READY_FOR_REVIEW","REVISION_IN_PROGRESS","AWAITING_FINAL_APPROVAL","COMPLETED","REVIEW_REQUIRED"])assert.ok(section.includes(stage+":"),stage);
 assert.match(section,/Object\.hasOwn\(fulfillmentLabels,result\.fulfillmentStage\)/);
 assert.match(section,/Fulfillment status unavailable/);
 // Server-provided free text and failure detail are never rendered.
 assert.doesNotMatch(section,/fulfillmentNextStep|fulfillmentNextActor|innerHTML|INTERRUPT|QA_FAILED|STOP_UNVERIFIED|recover|retry/i);
 assert.match(section,/No action is needed from you/);
});
