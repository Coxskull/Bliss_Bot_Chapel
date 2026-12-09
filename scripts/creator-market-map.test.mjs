import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// AGM-019 Task 3: the staff creator market map renders counts only, labels declared geography/language as
// not verified, keeps a missing language as unknown, and refuses any response that claims verification or authority.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const a=js.indexOf("  const mapButton=el(\"market-map-load\")"),b=js.indexOf("  const industryEls=",a);
assert.ok(a>0&&b>a);const source=js.slice(a,b);
assert.doesNotMatch(source,/\bpost\(|research-leads\?|fetch\(/);
const node=()=>{const n={children:[],hidden:true,textContent:"",disabled:false,listeners:{},
  append(c){n.children.push(c);},replaceChildren(){n.children=[];},addEventListener(t,f){n.listeners[t]=f;}};return n;};
const ok={schema:"alpha.creator-market-map/v1",market:"PH",
  factory:{source:"factory",status:"OK",reason:null,evidenceSha256:"a".repeat(64)},
  demand:{schema:"alpha.market-intelligence/v2",languageEvidence:"UNKNOWN",sourceProvenance:"STORED_RUN_LINEAGE_NOT_VERIFICATION",operationallyApproved:false,
    lineage:{addresses:5,addressCity:3,addressCountry:2,addressUnattributed:1,sourceLinked:3,sourceMismatched:1,sourceUnlinked:1,evidenceDigestInvalid:1},
    bigFishMultiplePhoneIdentitiesListed:0,bigFishUnknownGroupingListed:1,basis:"HELD_LISTING_FIELDS_ONLY",verification:"HEURISTIC_NOT_VERIFIED",complete:true,cityMarkets:1,marketsComplete:true,listings:5,verifiedResearchListings:2,
    unreviewedListings:3,phoneNative:3,phoneForeign:1,phoneUnknown:0,ownWebsites:2,websiteNative:0,multiLocationListings:2,bigFishCandidates:1,bigFishCrossMarketListed:1,bigFishTruncated:false},
  supply:{verifiedCreatorsWithAvailableInventory:2,availableSlots:3,heldSlots:1,exhaustedSlots:1,ledgerInvalidSlots:0,localLanguageCreators:1,languagesTruncated:false,
    byDeclaredLanguage:[{language:"fil",creators:1,availableSlots:2,marketLanguage:true},{language:"UNKNOWN",creators:1,availableSlots:1,marketLanguage:null},{language:"UNRECOGNIZED_DECLARATION",creators:1,availableSlots:1,marketLanguage:null}]},
  creatorSupply:"READ",unattributedGeographyCreators:1,geographyBasis:"SELF_DECLARED_AT_REGISTRATION",geographyVerified:false,
  languageBasis:"SELF_DECLARED_OPTIONAL_ABSENT_IS_UNKNOWN",languageVerified:false,coverage:"VERIFIED_RESEARCH_DEMAND_AND_DECLARED_SUPPLY",
  consent:"NONE",outreachAuthorized:false,commercialMatch:false};
const run=async body=>{
  const els={"market-map-load":node(),"market-map-status":node(),"market-map-content":node()},market=node();market.value="PH";
  const urls=[],ctx={leadsMarket:market,el:id=>els[id],session:async()=>{},window:{addEventListener(){}},
    document:{createElement:()=>({textContent:""})},Number,String,Error,encodeURIComponent,
    get:async u=>{urls.push(u);return {ok:true,status:200,json:async()=>body};}};
  vm.createContext(ctx);vm.runInContext(source,ctx);
  await els["market-map-load"].listeners.click();
  return {urls,text:els["market-map-content"].children.map(c=>c.textContent).join("\n"),status:els["market-map-status"].textContent,hidden:els["market-map-content"].hidden};
};
let r=await run(ok);
assert.deepEqual(r.urls,["/api/internal/commercial-opportunities/creator-market-map?market=PH"]);
assert.equal(r.hidden,false);assert.equal(r.status,"Read-only. Counts only.");
assert.match(r.text,/heuristic, not verified/);assert.match(r.text,/Big Fish groups \(listings sharing one website; not an enterprise, decision-maker or purchasing intent\) 1/);assert.match(r.text,/several cities listed 1, several countries listed unknown/);
assert.match(r.text,/fil \(market-local\): 1 creator/);assert.match(r.text,/language not declared \(unknown\): 1 creator/);
assert.match(r.text,/not attributed to any market\): 1/);
assert.match(r.text,/placeable \(1 held, 1 hold ledger exhausted, 0 ledger unreadable\)/);assert.match(r.text,/unrecognized language declaration \(unknown\): 1 creator/);assert.match(r.text,/Listing language evidence: UNKNOWN/);assert.match(r.text,/not approved \(historical\)/);
assert.match(r.text,/not verification\): linked 3, mismatched 1, unlinked 1/);assert.match(r.text,/1 unknown\)/);
// v1 demand: no lineage line, eligibility unknown.
r=await run({...ok,demand:{...ok.demand,schema:"alpha.market-intelligence/v1",languageEvidence:"NOT_PROVIDED",operationallyApproved:null,lineage:null,
  bigFishMultiplePhoneIdentitiesListed:null,bigFishUnknownGroupingListed:null}});
assert.match(r.text,/Mission market: unknown/);assert.doesNotMatch(r.text,/lineage/);assert.doesNotMatch(r.text,/phone identity/);assert.match(r.text,/SELF_DECLARED_AT_REGISTRATION/);
// Unknown sides are never shown as zero.
r=await run({...ok,demand:null,supply:null,creatorSupply:"SUPPLY_BOUND_EXCEEDED",unattributedGeographyCreators:null,coverage:"UNKNOWN",factory:{...ok.factory,status:"UNAVAILABLE",reason:"EXISTING_CHANNEL_NOT_CONFIGURED"}});
assert.match(r.text,/Demand unknown/);assert.match(r.text,/above the read bound \(unknown, not none\)/);assert.match(r.text,/market\): unknown/);
// A response claiming verified geography, authority or a different market is refused and nothing is rendered.
for(const bad of [{geographyVerified:true},{languageVerified:true},{outreachAuthorized:true},{commercialMatch:true},{consent:"GRANTED"},{market:"RO"},{schema:"x"}]){
  r=await run({...ok,...bad});assert.equal(r.hidden,true);assert.equal(r.text,"");assert.match(r.status,/Unexpected creator market map response/);
}
console.log("creator-market-map: ok");
