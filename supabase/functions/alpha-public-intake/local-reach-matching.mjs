// AGM-015 local reach extension of the existing budget-first evaluator.
// Separate from the deployed chat-only bundle; no automatic Edge activation.
import {validateAdvertiserBrief,evaluateVerifiedInventory} from "./marketplace-budget.mjs";
const validText=(v,max)=>typeof v==="string" && v.trim().length>0 && v.trim().length<=max;
const current=(e,now)=>e?.status==="VERIFIED" && validText(e.sourceRef,200) &&
  /^[a-f0-9]{64}$/i.test(e.sha256||"") && !!e.observedAt && !!e.expiresAt &&
  Number.isFinite(Date.parse(e.observedAt)) && Number.isFinite(Date.parse(e.expiresAt)) &&
  Date.parse(e.observedAt)<=now.getTime() && Date.parse(e.expiresAt)>=now.getTime();

export function evaluateLocalReachInventory(briefInput,offers,policy,options={}) {
  const brief=validateAdvertiserBrief(briefInput);
  const local=brief.localReachRequirement;
  if(local===undefined) return evaluateVerifiedInventory(brief,offers,policy,options);
  const now=options.now ? new Date(options.now) : new Date();
  if(!local || !validText(local.serviceAreaCode,120) ||
     !validText(local.measurementWindow,120) ||
     !Number.isSafeInteger(local.minimumEligibleImpressions) || local.minimumEligibleImpressions<=0 ||
     !current(local.serviceAreaEvidence,now)) throw Error("INVALID_LOCAL_REACH_REQUIREMENT");
  const ready=[],overBudget=[];
  let rejectedCount=0;
  for(const offer of offers||[]) {
    const measured=offer?.localReach;
    if(!measured || measured.serviceAreaCode!==local.serviceAreaCode ||
       measured.measurementWindow!==local.measurementWindow ||
       measured.unit!=="ELIGIBLE_IMPRESSIONS" ||
       !Number.isSafeInteger(measured.eligibleImpressions) ||
       measured.eligibleImpressions<local.minimumEligibleImpressions ||
       !current(measured.evidence,now)) {rejectedCount++;continue;}
    // Evaluate each offer independently so the legacy top-three truncation
    // cannot discard a candidate before local efficiency ranking.
    const result=evaluateVerifiedInventory(brief,[offer],policy,{now});
    const candidate=result.preferred || result.overBudget[0];
    if(!candidate){rejectedCount++;continue;}
    const ranked={...candidate,localReach:{serviceAreaCode:local.serviceAreaCode,
      measurementWindow:local.measurementWindow,unit:"ELIGIBLE_IMPRESSIONS",
      eligibleImpressions:measured.eligibleImpressions,evidenceRef:measured.evidence.sourceRef}};
    (result.preferred?ready:overBudget).push(ranked);
  }
  const cost=x=>x.quote.costs.totalAdvertiserCostMinor;
  ready.sort((a,b)=>{
    const ac=cost(a),bc=cost(b);
    if(ac>0 && bc>0){
      const left=BigInt(a.localReach.eligibleImpressions)*BigInt(bc);
      const right=BigInt(b.localReach.eligibleImpressions)*BigInt(ac);
      if(left!==right)return left>right?-1:1;
    }
    return ac-bc;
  });
  overBudget.sort((a,b)=>cost(a)-cost(b));
  const preferred=ready[0]||null;
  return {result:preferred&&overBudget.length?"LOWER_COST_ALTERNATIVE":preferred?"MATCH_FOUND":"NO_SUSTAINABLE_MATCH",
    preferred,alternatives:ready.slice(1,4),overBudget:overBudget.slice(0,3),rejectedCount,
    message:preferred?"Verified option fits the local reach requirement and all-in budget.":"No verified, sustainable option currently fits the local reach requirement and budget."};
}
