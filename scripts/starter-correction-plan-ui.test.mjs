import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// AGM-019 Task 5: the staff page shows the recorded correction plan as held (no retry, reservation or provider call),
// and never shows a plan that claims authority or does not bind the same run.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const a=js.indexOf("      const plan=run.correctionPlan;"),b=js.indexOf("      if(run.status!==\"SUCCEEDED_PENDING_REVIEW\"",a);
assert.ok(a>0&&b>a);const source=js.slice(a,b);
assert.doesNotMatch(source,/fetch\(|call\(|post\(|button\(/);
const el=()=>{const n={children:[],textContent:"",className:"",appendChild(c){n.children.push(c);return c;}};return n;};
const run=(r)=>{const slot=el();const ctx={run:r,slot,hex:/^[a-f0-9]{64}$/,document:{createElement:el},String,Array};vm.createContext(ctx);vm.runInContext(source,ctx);
  const box=slot.children[0];return box?{head:box.children[0].textContent,lines:(box.children[1]?.children||[]).map(x=>x.textContent)}:null;};
const R="11111111-1111-4111-8111-111111111111",H="b".repeat(64);
const plan=(o={})=>({schema:"alpha.starter-artwork-correction-plan/v1",runId:R,status:"HELD_BUDGET_APPROVAL_REQUIRED",paidGenerationAuthorized:false,providerCalls:0,
  correctionLines:["Use directional key light with visible contrast and modelled shadows."],...o});
let r=run({runId:R,correctionPlan:plan(),correctionPlanSha256:H});
assert.match(r.head,/held — a retry needs separate owner budget approval; nothing generated/);assert.deepEqual(r.lines,["Use directional key light with visible contrast and modelled shadows."]);
r=run({runId:R,correctionPlan:plan({status:"NOT_ELIGIBLE_NO_RECORDED_REASONS",correctionLines:[]}),correctionPlanSha256:H});
assert.match(r.head,/without ACA-6 reasons\. Nothing is inferred/);assert.deepEqual(r.lines,[]);
for(const bad of [{paidGenerationAuthorized:true},{providerCalls:1},{runId:"22222222-2222-4222-8222-222222222222"},{schema:"x"}])
  assert.equal(run({runId:R,correctionPlan:plan(bad),correctionPlanSha256:H}),null);
assert.equal(run({runId:R,correctionPlan:plan(),correctionPlanSha256:"x"}),null);
assert.equal(run({runId:R,correctionPlan:null}),null);
console.log("starter-correction-plan-ui: ok");
