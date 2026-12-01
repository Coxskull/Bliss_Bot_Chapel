// Private offline qualification triage. No network, outreach, or database writes.
// Usage: node scripts/alpha346-prospect-assessment.mjs INPUT.json NEW_OUTPUT.json
import {readFile,writeFile} from "node:fs/promises";
import {pathToFileURL} from "node:url";
import assert from "node:assert/strict";
export function assessProspectReviews(input){
const uuid=/^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const markets={CO:"Medellín, Colombia",RO:"Bucharest, Romania",DO:"Santo Domingo, Dominican Republic",PH:"Manila, Philippines",MY:"Kuala Lumpur, Malaysia",PT:"Lisbon, Portugal",LT:"Vilnius, Lithuania",ES:"Madrid, Spain"};
const verification=["VERIFIED","PARTIALLY_VERIFIED","NOT_YET_VERIFIED","REJECTED"];
const quality=["COMPLETE","INCOMPLETE","CONFLICT","NOT_CHECKED"];
const gaps=["ADDRESS_DISCREPANCY","OPERATING_STATUS_UNCONFIRMED","CONTACT_CONFLICT","IDENTITY_INCOMPLETE"];

 if(!input||input.schema!=="alpha-prospect-review-snapshot/v1"||!Array.isArray(input.reviews)||input.reviews.length>200)throw Error("Invalid review snapshot");
 const ids=new Set(),receipts=new Set();
 const rows=input.reviews.map(r=>{
  if(!r||!uuid.test(r.discovery_id||"")||!uuid.test(r.review_id||"")||ids.has(r.discovery_id.toLowerCase())||receipts.has(r.review_id.toLowerCase())||
    !Object.hasOwn(markets,r.countryCode)||markets[r.countryCode]!==r.market||
    !verification.includes(r.verification_status)||!quality.includes(r.contact_data_quality)||r.qualification_status!=="NOT_ASSESSED"||
    !Array.isArray(r.evidence_gaps)||r.evidence_gaps.length>gaps.length||new Set(r.evidence_gaps).size!==r.evidence_gaps.length||!r.evidence_gaps.every(g=>gaps.includes(g)))
    throw Error("Invalid, duplicate, or already-assessed review");
  ids.add(r.discovery_id.toLowerCase());receipts.add(r.review_id.toLowerCase());
  const blockers=[];
  if(r.verification_status==="REJECTED")blockers.push("REJECTED");
  else if(r.verification_status==="NOT_YET_VERIFIED")blockers.push("IDENTITY_REVIEW_REQUIRED");
  if(r.contact_data_quality==="CONFLICT"||r.evidence_gaps.includes("CONTACT_CONFLICT"))blockers.push("CONTACT_CONFLICT");
  if(r.evidence_gaps.includes("ADDRESS_DISCREPANCY"))blockers.push("ADDRESS_RECONCILIATION_REQUIRED");
  if(r.evidence_gaps.includes("OPERATING_STATUS_UNCONFIRMED"))blockers.push("CURRENT_OPERATION_REVIEW_REQUIRED");
  if(r.evidence_gaps.includes("IDENTITY_INCOMPLETE")&&!blockers.includes("IDENTITY_REVIEW_REQUIRED"))blockers.push("IDENTITY_REVIEW_REQUIRED");
  const tier=blockers.length?"HOLD_EVIDENCE_REVIEW":r.verification_status==="VERIFIED"?"PRIORITY_COMMERCIAL_REVIEW":"ADDITIONAL_IDENTITY_REVIEW";
  return {discovery_id:r.discovery_id.toLowerCase(),review_id:r.review_id.toLowerCase(),countryCode:r.countryCode,market:r.market,
   verification_status:r.verification_status,contact_data_quality:r.contact_data_quality,
   evidence_gaps:[...r.evidence_gaps],triage:tier,blockers,
   requirements:["CONFIRM_CURRENT_BUSINESS_IDENTITY","CONFIRM_AUTHORIZED_DECISION_MAKER","CONFIRM_LAWFUL_CONTACT_AND_CONSENT","CHECK_SUPPRESSION_AND_APPROVAL","CONFIRM_CUSTOMER_SPECIFIC_SCOPE_AND_COSTS"],
   qualification_status:"NOT_ASSESSED",outreach_status:"NOT_AUTHORIZED",proposal_status:"NOT_SENT"};
 });
 return {schema:"alpha-prospect-commercial-triage/v1",sourceStatus:"OPERATOR_REPORTED_SNAPSHOT_NOT_LIVE_ATTESTATION",reviewCount:rows.length,
  heldCount:rows.filter(r=>r.triage==="HOLD_EVIDENCE_REVIEW").length,
  priorityReviewCount:rows.filter(r=>r.triage==="PRIORITY_COMMERCIAL_REVIEW").length,
  additionalReviewCount:rows.filter(r=>r.triage==="ADDITIONAL_IDENTITY_REVIEW").length,
  qualifiedCount:0,outreachAuthorizedCount:0,paymentVerified:false,ledgerPosted:false,rows};
}
function selfTest(){
 const base={discovery_id:"11111111-1111-4111-8111-111111111111",review_id:"22222222-2222-4222-8222-222222222222",countryCode:"RO",market:"Bucharest, Romania",verification_status:"VERIFIED",contact_data_quality:"INCOMPLETE",qualification_status:"NOT_ASSESSED",evidence_gaps:[]};
 const assess=reviews=>assessProspectReviews({schema:"alpha-prospect-review-snapshot/v1",reviews});
 const result=assess([base]);
 assert.equal(result.priorityReviewCount,1);assert.equal(result.qualifiedCount,0);assert.equal(result.outreachAuthorizedCount,0);
 assert.equal(assess([{...base,evidence_gaps:["ADDRESS_DISCREPANCY"]}]).heldCount,1);
 assert.equal(assess([{...base,contact_data_quality:"CONFLICT"}]).heldCount,1);
 assert.equal(assess([{...base,verification_status:"PARTIALLY_VERIFIED"}]).additionalReviewCount,1);
 assert.equal(assess([{...base,verification_status:"NOT_YET_VERIFIED"}]).heldCount,1);
 const mixed={...base,discovery_id:"abcdefab-1111-4111-8111-111111111111",review_id:"fedcbafe-2222-4222-8222-222222222222"};
 const upper={...mixed,discovery_id:mixed.discovery_id.toUpperCase(),review_id:mixed.review_id.toUpperCase()};
 assert.equal(assess([upper]).rows[0].discovery_id,mixed.discovery_id);assert.equal(assess([upper]).rows[0].review_id,mixed.review_id);
 assert.throws(()=>assess([mixed,{...upper,review_id:base.review_id}]));
 assert.throws(()=>assess([mixed,{...upper,discovery_id:base.discovery_id}]));
 assert.throws(()=>assess([mixed,upper]));
 assert.throws(()=>assess([base,base]));assert.throws(()=>assess([{...base,countryCode:"ID"}]));assert.throws(()=>assess([{...base,qualification_status:"QUALIFIED"}]));
 assert.throws(()=>assess([{...base,evidence_gaps:["UNKNOWN"]}]));
 console.log("Private prospect triage self-test PASS");
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href){
 if(process.argv[2]==="--self-test")selfTest();
 else{
  if(process.argv.length!==4)throw Error("Usage: node scripts/alpha346-prospect-assessment.mjs INPUT.json NEW_OUTPUT.json");
  const raw=await readFile(process.argv[2],"utf8");
  if(Buffer.byteLength(raw)>262144)throw Error("Snapshot too large");
  const result=assessProspectReviews(JSON.parse(raw));
  await writeFile(process.argv[3],JSON.stringify(result,null,2)+"\n",{flag:"wx",mode:0o600});
  console.log("Private review triage created. No qualification, outreach or payment authorized.");
 }
}
