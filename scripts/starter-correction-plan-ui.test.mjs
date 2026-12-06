import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// AGM-019 Task 5: the staff page shows the recorded correction plan as held (no retry, reservation or provider call),
// and never shows a plan that claims authority or does not bind the same run.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const a=js.indexOf("      const plan=run.correctionPlan;"),b=js.indexOf("      if(run.status!==\"SUCCEEDED_PENDING_REVIEW\"",a);
assert.ok(a>0&&b>a);const source=js.slice(a,b);
assert.doesNotMatch(source,/fetch\(|post\(/);
const el=()=>{const n={children:[],textContent:"",className:"",appendChild(c){n.children.push(c);return c;}};return n;};
const C="33333333-3333-4333-8333-333333333333";
let sent=[];
const run=(r,{consent=C}={})=>{const slot=el(),buttons=[],notice={textContent:""};
  const ctx={run:r,slot,hex:/^[a-f0-9]{64}$/,uuid:/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/,document:{createElement:el},String,Array,Error,notice,
    order:{paidConsentReceiptId:consent},payload:{outputId:"static_or_carousel_creative_1"},
    field:(box,label)=>{const c={label,checked:false,type:""};box.appendChild(c);return c;},
    button:(box,label,handler)=>{const b={label,handler};buttons.push(b);box.appendChild(b);return b;},
    call:async p=>{sent.push(p);return {json:async()=>({runId:"44444444-4444-4444-8444-444444444444",retryOfRunId:r.runId,revisionRound:1,correctionPlanSha256:p.correctionPlanSha256,
      budgetReserved:true,dispatchAuthorized:false,providerCalls:0,release:"HELD"})};}};
  vm.createContext(ctx);vm.runInContext(source,ctx);
  const box=slot.children[0];return box?{head:box.children[0].textContent,lines:(box.children[1]?.children||[]).map(x=>x.textContent),buttons,box,notice}:null;};
const R="11111111-1111-4111-8111-111111111111",H="b".repeat(64);
const A="a".repeat(64),O="static_or_carousel_creative_1";
const plan=(o={})=>({schema:"alpha.starter-artwork-correction-plan/v1",runId:R,outputId:O,sourceArtworkSha256:A,decision:"REVISE",status:"HELD_BUDGET_APPROVAL_REQUIRED",
  paidGenerationAuthorized:false,providerCalls:0,correctionLines:["Use directional key light with visible contrast and modelled shadows."],...o});
const base={runId:R,outputId:O,artworkSha256:A,qualityDecision:"REVISE"};
let r=run({...base,correctionPlan:plan(),correctionPlanSha256:H,retryReserved:false,revisionRound:0});
assert.match(r.head,/Correction plan for REVISE of aaaaaaaaaaaa \(held — a retry needs separate owner budget approval; nothing generated\)\. Server-provided plan SHA-256/);assert.deepEqual(r.lines,["Use directional key light with visible contrast and modelled shadows."]);
// One explicit, budget-approved retry reservation for this exact plan; refused until both confirmations are checked.
assert.deepEqual(r.buttons.map(b=>b.label),["Reserve one correction retry (held)"]);
await assert.rejects(r.buttons[0].handler(),/Confirm intake and the one-retry budget first/);assert.equal(sent.length,0);
r.box.children.filter(c=>"checked" in c).forEach(c=>c.checked=true);
await r.buttons[0].handler();
assert.deepEqual([sent[0].action,sent[0].correctionPlanSha256,sent[0].operatorBudgetApproved,sent[0].consentReceiptId],["RESERVE_PAID_STARTER_RETRY",H,true,C]);
assert.match(r.notice.textContent,/reserved \(held\).*No generation dispatched/);
// No retry control once a retry exists, without consent, or on a retry run itself.
assert.equal(run({...base,correctionPlan:plan(),correctionPlanSha256:H,retryReserved:true,revisionRound:0}).buttons.length,0);
assert.equal(run({...base,correctionPlan:plan(),correctionPlanSha256:H,retryReserved:false,revisionRound:0},{consent:null}).buttons.length,0);
r=run({...base,correctionPlan:plan({status:"NOT_ELIGIBLE_NO_RECORDED_REASONS",correctionLines:[]}),correctionPlanSha256:H,retryReserved:false});
assert.match(r.head,/without ACA-6 reasons\. Nothing is inferred/);assert.deepEqual(r.lines,[]);assert.equal(r.buttons.length,0);
for(const bad of [{paidGenerationAuthorized:true},{providerCalls:1},{runId:"22222222-2222-4222-8222-222222222222"},{schema:"x"},
  {status:"AUTHORIZED"},{outputId:"static_or_carousel_creative_2"},{sourceArtworkSha256:"b".repeat(64)},{decision:"FAIL"},{decision:"PASS"},{correctionLines:[]}])
  assert.equal(run({...base,correctionPlan:plan(bad),correctionPlanSha256:H}),null);
assert.equal(run({...base,correctionPlan:plan(),correctionPlanSha256:"x"}),null);
assert.equal(run({...base,correctionPlan:null}),null);
console.log("starter-correction-plan-ui: ok");
