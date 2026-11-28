// Read-only Task20 billing evidence. Run only in an authorized finance environment.
// No database mutation, secret output, model request or scheduling.
import {pathToFileURL} from "node:url";
import assert from "node:assert/strict";

const base="https://api.openai.com/v1/organization/";
const DAY=86400;
export async function collectCosts({key,projectId,now=new Date(),fetchImpl=globalThis.fetch}){
 if(typeof key!=="string"||!key.trim()||!/^proj_[A-Za-z0-9_-]+$/.test(projectId??""))throw Error("FINANCE_CONFIGURATION_REQUIRED");
 const end=Math.floor(now.getTime()/1000);
 if(!Number.isSafeInteger(end)||end<=0)throw Error("INVALID_TIME");
 const start=Date.UTC(now.getUTCFullYear(),now.getUTCMonth(),1)/1000;
 if(end<=start)throw Error("NEW_MONTH_DATA_NOT_READY");
 const get=async(path)=>{
  const response=await fetchImpl(new URL(path,base),{method:"GET",headers:{Authorization:"Bearer "+key,Accept:"application/json"},redirect:"error",signal:AbortSignal.timeout(15000)});
  if(!response.ok)throw Error("FINANCE_READ_FAILED");
  return response.json();
 };
 const project=await get("projects/"+projectId);
 if(project?.id!==projectId||project?.name!=="Ask Alpha Production"||project?.status!=="active")throw Error("PROJECT_IDENTITY_NOT_VERIFIED");
 const params=new URLSearchParams({start_time:String(start),end_time:String(end),bucket_width:"1d",limit:"31"});
 params.append("project_ids[]",projectId);
 params.append("group_by[]","project_id");
 let count=0,micros=0,expected=start,hasMore=true;
 const cursors=new Set();
 for(let i=0;i<4&&hasMore;i++){
  const p=await get("costs?"+params.toString());
  if(p?.object!=="page"||!Array.isArray(p.data)||typeof p.has_more!=="boolean")throw Error("INVALID_COST_PAGE");
  for(const b of p.data){
   if(b?.object!=="bucket"||b.start_time!==expected||!Number.isSafeInteger(b.end_time)||b.end_time<=b.start_time||b.end_time>Math.min(b.start_time+DAY,end)||!Array.isArray(b.results))throw Error("INCOMPLETE_COST_COVERAGE");
   for(const row of b.results){
    if(row?.object!=="organization.costs.result"||row.project_id!==projectId||row.amount?.currency!=="usd"||!Number.isFinite(row.amount?.value)||row.amount.value<0||row.amount.value>1000000)throw Error("UNVERIFIED_COST_ROW");
    micros+=Math.ceil(row.amount.value*1000000);
    if(!Number.isSafeInteger(micros))throw Error("INVALID_COST_TOTAL");
    count++;
   }
   expected=b.end_time;
  }
  hasMore=p.has_more;
  if(hasMore){
   if(typeof p.next_page!=="string"||!p.next_page||cursors.has(p.next_page))throw Error("INVALID_COST_CURSOR");
   cursors.add(p.next_page);params.set("page",p.next_page);
  }
 }
 if(hasMore||expected!==end||count===0)throw Error("INCOMPLETE_COST_EVIDENCE");
 return {status:"BILLING_EVIDENCE_ONLY",projectId,month:now.toISOString().slice(0,7)+"-01",queriedThroughUtc:new Date(end*1000).toISOString(),providerReportedUsd:micros/1000000,conservativeLedgerInputUsd:(micros+10000)/1000000,automaticMeterWrite:false,note:"Provider reporting may lag. Confirm project identity, complete cost evidence and unresolved reservations before any separate meter update. Do not reduce existing financial controls."};
}
async function selfTest(){
 const projectId="proj_fixture",now=new Date("2026-11-01T01:00:00Z"),start=Date.UTC(2026,10,1)/1000,end=now.getTime()/1000;
 const row={object:"organization.costs.result",project_id:projectId,amount:{currency:"usd",value:0.02}};
 const fixture={object:"page",has_more:false,data:[{object:"bucket",start_time:start,end_time:end,results:[row]}]};
 const run=(page=fixture,project={id:projectId,name:"Ask Alpha Production",status:"active"})=>collectCosts({key:"fixture",projectId,now,fetchImpl:async(url,opts)=>{
  assert.equal(url.origin,"https://api.openai.com");assert.equal(opts.redirect,"error");
  return {ok:true,json:async()=>url.pathname.includes("/projects/")?project:page};
 }});
 const result=await run();assert.equal(result.providerReportedUsd,0.02);assert.equal(result.conservativeLedgerInputUsd,0.03);assert.equal(result.automaticMeterWrite,false);
 await assert.rejects(run({...fixture,data:[]}),/INCOMPLETE/);
 await assert.rejects(run(fixture,{id:projectId,name:"Wrong",status:"active"}),/IDENTITY/);
 await assert.rejects(run({...fixture,data:[{...fixture.data[0],results:[{...row,project_id:"proj_wrong"}]}]}),/UNVERIFIED/);
 await assert.rejects(run({...fixture,has_more:true,next_page:null}),/CURSOR/);
 console.log("TASK20_COST_EVIDENCE_SELF_TEST_PASS");
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href){
 (async()=>{if(process.argv[2]==="--self-test")return selfTest();
 if(process.argv.length!==2)throw Error("UNSUPPORTED_ARGUMENTS");
 const evidence=await collectCosts({key:process.env.ALPHA_OPENAI_FINANCE_ADMIN_KEY,projectId:process.env.ALPHA_ASK_ALPHA_OPENAI_PROJECT_ID});
 console.log(JSON.stringify(evidence));
 })().catch(()=>{console.error("TASK20_COST_EVIDENCE_FAILED_CLOSED");process.exitCode=1;});
}
