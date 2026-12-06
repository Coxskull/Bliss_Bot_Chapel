import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// AGM-019 Task 5: the read-only quality tally panel shows counts and regression evidence, never a fabricated pass,
// and shows nothing (not zeros) when the tally is unavailable, over its bound or inconsistent.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const a=js.indexOf("  // Task 5: read-only ACA-6 quality tally"),b=js.indexOf("  const ordersButton=el(\"commercial-orders-load\")",a);
assert.ok(a>0&&b>a);const source=js.slice(a,b);
assert.doesNotMatch(source,/method\s*:\s*["']POST|post\(/);
const node=()=>{const n={children:[],hidden:true,textContent:"",disabled:false,listeners:{},append(c){n.children.push(c);},replaceChildren(){n.children=[];},addEventListener(t,f){n.listeners[t]=f;}};return n;};
const ok={schema:"alpha.starter-artwork-quality-tally/v1",reviews:5,pass:1,revise:2,fail:1,unreadable:1,withoutRecordedReasons:1,
  independence:{independentOfRequester:2,samePrincipalAsRequester:1,unknownIdentity:1},byRejectionCode:{FLAT_LIGHTING:2,QR_FAILURE:0},byFailedGate:{GEOGRAPHIC_AUTHENTICITY:1},
  observations:"HUMAN_STAFF_QA_NO_AUTOMATIC_VISUAL_EVALUATION",regression:{status:"BASELINE_NOT_RECORDED",passed:false,briefs:12,acceptedBaselines:0,proposedRows:12,baselineFilePresent:true},providerCalls:0};
const run=async(body,status=200)=>{
  const els={"quality-tally-load":node(),"quality-tally-status":node(),"quality-tally-content":node()},urls=[];
  const ctx={el:id=>els[id],session:async()=>{},get:async u=>{urls.push(u);return {ok:status===200,status,json:async()=>body};},document:{createElement:()=>({textContent:""})},
    Number,Object,String,Error};
  vm.createContext(ctx);vm.runInContext(source,ctx);await els["quality-tally-load"].listeners.click();
  return {urls,text:els["quality-tally-content"].children.map(c=>c.textContent).join("\n"),hidden:els["quality-tally-content"].hidden,status:els["quality-tally-status"].textContent};
};
let r=await run(ok);
assert.deepEqual(r.urls,["/api/internal/creative-preparation/quality-rejections"]);assert.equal(r.hidden,false);
assert.match(r.text,/PASS 1, REVISE 2, FAIL 1, unverifiable 1 \(bound to the paid run by metadata; image bytes not re-read\)/);
assert.match(r.text,/independent 2, same principal 1, identity unknown 1/);
assert.match(r.text,/FLAT_LIGHTING 2/);assert.doesNotMatch(r.text,/QR_FAILURE/);
assert.match(r.text,/0 accepted, 12 proposed \(awaiting owner acceptance\)\. Status BASELINE_NOT_RECORDED — not passed; no comparison has run/);
for(const bad of [{reviews:6},{providerCalls:1},{observations:"AUTOMATIC"},{independence:{}},{regression:{...ok.regression,proposedRows:-1}}]){
  r=await run({...ok,...bad});assert.equal(r.hidden,true);assert.equal(r.text,"");assert.match(r.status,/Unexpected quality tally response/);
}
r=await run({},503);assert.equal(r.hidden,true);assert.match(r.status,/unavailable \(HTTP 503\)\. Nothing is shown as zero/);
r=await run({},409);assert.match(r.status,/bound exceeded; nothing counted/);
console.log("quality-tally-ui: ok");
