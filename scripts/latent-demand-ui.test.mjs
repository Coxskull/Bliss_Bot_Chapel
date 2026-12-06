import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
// Latent demand panel: reads reconsideration, forms only the exact candidate and records staff review;
// it never quotes, offers, contacts or pays.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const html=readFileSync("frontend/public/staff-creative-preparation.html","utf8");
for(const id of ["latent-demand-load","latent-demand-status","latent-demand-list"])assert.match(html,new RegExp('id="'+id+'"'));
const a=js.indexOf("// Pumpkin Principle:"),b=js.indexOf('  const leadsMarket=el("research-leads-market")',a);assert.ok(a>0&&b>a);
const panel=js.slice(a,b);
const posts=[...panel.matchAll(/post\("([^"]+)"/g)].map(m=>m[1]).sort();
assert.deepEqual(posts,["/api/internal/commercial-opportunities/match-review","/api/internal/commercial-opportunities/reconsideration/form"]);
assert.match(panel,/\{opportunityId:c\.opportunityId,creatorId:c\.creatorId,ruleVersionId:c\.ruleVersionId,evidenceSha256:c\.evidenceSha256\}/);
assert.match(panel,/d\.matchFormed!==false\|\|d\.contactAuthorized!==false\|\|d\.quoteAuthorized!==false/);
assert.match(panel,/body\.quoted!==false\|\|body\.offered!==false\|\|body\.contacted!==false/);
assert.match(panel,/if\(!box\.checked\|\|text\.length<10\)/);
assert.match(panel,/\{matchId,evaluationId,decision:decision\.value,rationale:text,evidenceReviewed:true\}/);
assert.match(panel,/body\.evidenceSha256!==c\.evidenceSha256/);
assert.doesNotMatch(panel,/innerHTML|stripe|checkout|mailto/i);
console.log("LATENT_DEMAND_UI_PASS");
