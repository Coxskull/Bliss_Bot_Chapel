import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
// Matched-placement offer UI: customer accepts exact terms only; staff issues from the exact draft hash only.
// Neither page creates payment links, collects payment, reserves inventory or contacts anyone.
const customer=readFileSync("frontend/public/advertiser-placement-offers.js","utf8");
const staff=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const html=readFileSync("frontend/public/advertiser-dashboard.html","utf8");
assert.match(html,/<script defer src="\/advertiser-placement-offers\.js"><\/script>/);
const posts=[...customer.matchAll(/fetch\(([^,]+),\s*\{\s*method:\s*"POST"/g)].map(m=>m[1].trim());
assert.deepEqual(posts,["endpoint"]);
assert.match(customer,/const endpoint = "\/api\/advertisers\/my-placement-offers";/);
assert.match(customer,/body: JSON\.stringify\(\{ offerId: item\.offerId, offerSha256: item\.offerSha256, acceptedExactTerms: true \}\)/);
assert.match(customer,/"X-CSRF-TOKEN": csrf/);
assert.match(customer,/if \(r\.status === 403 \|\| r\.status === 404\) \{ section\.hidden = true; return; \}/);
assert.match(customer,/item\.terms\.payment === "NOT_COLLECTED_BY_THIS_OFFER" && item\.terms\.inventory === "NOT_RESERVED"/);
assert.match(customer,/d\.paymentCollected !== false/);
assert.doesNotMatch(customer,/stripe|checkout|innerHTML|payment_link|\/pay/i);
assert.match(customer,/if \(item\.state === "OFFERED"\)/);
// Accepted-but-unreserved is explicit; only a server-confirmed hold shows as held.
assert.match(customer,/ACCEPTED_UNRESERVED: "Accepted — placement not currently held/);
assert.match(customer,/if \(item\.state === "ACCEPTED_HELD" && item\.holdExpiresAtUtc\)/);
assert.match(staff,/"\/api\/internal\/commercial-proposal\/offer"/);
assert.match(staff,/JSON\.stringify\(\{proposalId:item\.proposalId,proposalSha256:item\.proposalSha256,exactTermsReviewed:true\}\)/);
assert.match(staff,/d\.customerNotified!==false/);
console.log("PLACEMENT_OFFERS_UI_PASS: exact-terms acceptance and exact-draft issuing only; no payment, reservation or contact");
