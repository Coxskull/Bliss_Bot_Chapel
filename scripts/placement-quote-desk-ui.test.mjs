import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
// Placement quote desk: only the three desk POSTs; the amount is never sent by the browser.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const html=readFileSync("frontend/public/staff-creative-preparation.html","utf8");
for(const id of ["pq-match","pq-slot","pq-market","pq-model","pq-rate","pq-workspace","pq-plan","pq-plan-reviewed","pq-create","pq-decision","pq-rationale","pq-terms-reviewed","pq-review"])
  assert.match(html,new RegExp('id="'+id+'"'),id);
const a=js.indexOf("// Single-placement Economics desk"),b=js.indexOf('  const leadsMarket=el("research-leads-market")',a);assert.ok(a>0&&b>a);
const desk=js.slice(a,b);
assert.deepEqual([...desk.matchAll(/send\("([^"]+)"/g)].map(m=>m[1]),["/api/internal/commercial-placement-quote/rate","/api/internal/commercial-placement-quote","/api/internal/commercial-placement-quote/review"]);
assert.doesNotMatch(desk,/amount:|unitAmount|target:|price:/);
assert.match(desk,/d\.approvalGranted!==false\|\|d\.paymentAuthorized!==false/);
assert.match(desk,/pq\("rationale"\)\.value\.trim\(\)\.length<10/);
assert.doesNotMatch(desk,/innerHTML|stripe|checkout/i);
// The plan hash comes from the server's canonical recommendation; drafting is disabled unless it is unchanged.
assert.match(desk,/pq\("create"\)\.disabled=!recommendation\|\|!plan\|\|/);
assert.match(desk,/pq\("plan"\)\.value\.trim\(\)!==plan/);
console.log("PLACEMENT_QUOTE_DESK_UI_PASS");
