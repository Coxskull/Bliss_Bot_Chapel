// Read-only Task20 billing evidence. Run only in an authorized finance environment.
// No database mutation, secret output, model request or scheduling.
import {pathToFileURL} from "node:url";
import assert from "node:assert/strict";
import {createHash} from "node:crypto";

const base="https://api.openai.com/v1/organization/";
const DAY=86400;
export async function collectCosts({key,projectId,now=new Date(),period="current",fetchImpl=globalThis.fetch}){
 if(typeof key!=="string"||!key.trim()||!/^proj_[A-Za-z0-9_-]+$/.test(projectId??""))throw Error("FINANCE_CONFIGURATION_REQUIRED");
 const observed=Math.floor(now.getTime()/1000);
 if(!Number.isSafeInteger(observed)||observed<=0||!["current","previous"].includes(period))throw Error("INVALID_TIME_OR_PERIOD");
 const boundary=Date.UTC(now.getUTCFullYear(),now.getUTCMonth(),1)/1000;
 const start=period==="previous"?Date.UTC(now.getUTCFullYear(),now.getUTCMonth()-1,1)/1000:boundary;
 const end=period==="previous"?boundary:observed;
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
   if(b?.object!=="bucket"||b.start_time!==expected||!Number.isSafeInteger(b.end_time)||b.end_time!==Math.min(b.start_time+DAY,end)||!Array.isArray(b.results)||b.results.length>1)throw Error("INCOMPLETE_COST_COVERAGE");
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
   if(p.data.length===0||expected>=end)throw Error("INVALID_COST_PAGINATION");
   if(typeof p.next_page!=="string"||!p.next_page||cursors.has(p.next_page))throw Error("INVALID_COST_CURSOR");
   cursors.add(p.next_page);params.set("page",p.next_page);
  }
 }
 if(hasMore||expected!==end||count===0)throw Error("INCOMPLETE_COST_EVIDENCE");
 return {status:"BILLING_EVIDENCE_ONLY",projectId,month:new Date(start*1000).toISOString().slice(0,7)+"-01",period,requestedAtUtc:new Date(observed*1000).toISOString(),queriedThroughUtc:new Date(end*1000).toISOString(),providerReportedUsd:micros/1000000,conservativeLedgerInputUsd:(micros+10000)/1000000,automaticMeterWrite:false,note:"Provider reporting may lag. Confirm project identity, complete cost evidence and unresolved reservations before any separate meter update. Do not reduce existing financial controls."};
}
/** Gather both adjacent periods using one UTC observation boundary.
 * Missing cost attribution remains a hold, not zero spend. This is not
 * a finance approval, reporting-freshness attestation or SQL input writer. */
export async function collectMonthCloseEvidence(options={}){
 const now=options.now??new Date();
 const previous=await collectCosts({...options,now,period:"previous"});
 const current=await collectCosts({...options,now,period:"current"});
 if(previous.projectId!==current.projectId||previous.requestedAtUtc!==current.requestedAtUtc||
    previous.queriedThroughUtc!==current.month+"T00:00:00.000Z")
   throw Error("MONTH_CLOSE_PERIOD_MISMATCH");
 const document=evidence=>{
   const canonical=JSON.stringify(evidence);
   return {evidence,sha256:createHash("sha256").update(canonical,"utf8").digest("hex")};
 };
 return {status:"MONTH_CLOSE_REVIEW_REQUIRED",previous:document(previous),current:document(current),
  automaticMeterWrite:false,reportingFreshnessVerified:false,financeApproval:false,
  note:"Retain the exact UTF-8 JSON.stringify(evidence) bytes privately. Independently verify final prior-month reporting, new-month freshness, ledger and unresolved turns. Do not automatically roll over."};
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
 await assert.rejects(run({...fixture,data:[{...fixture.data[0],results:[row,row]}]}),/INCOMPLETE/);
 await assert.rejects(run({...fixture,data:[{...fixture.data[0],end_time:start+1},{...fixture.data[0],start_time:start+1}]}),/INCOMPLETE/);
 await assert.rejects(run({...fixture,has_more:true,next_page:"extra"}),/PAGINATION/);
 await assert.rejects(run(fixture,{id:projectId,name:"Wrong",status:"active"}),/IDENTITY/);
 await assert.rejects(run({...fixture,data:[{...fixture.data[0],results:[{...row,project_id:"proj_wrong"}]}]}),/UNVERIFIED/);
 await assert.rejects(run({...fixture,has_more:true,next_page:null}),/PAGINATION/);
 const multiNow=new Date("2026-11-02T01:00:00Z"),multiEnd=multiNow.getTime()/1000;
 const first={object:"bucket",start_time:start,end_time:start+DAY,results:[row]};
 const second={object:"bucket",start_time:start+DAY,end_time:multiEnd,results:[]};
 const multi=async(firstPage,secondPage)=>collectCosts({key:"fixture",projectId,now:multiNow,fetchImpl:async(url)=>({ok:true,json:async()=>url.pathname.includes("/projects/")?{id:projectId,name:"Ask Alpha Production",status:"active"}:url.searchParams.has("page")?secondPage:firstPage})});
 const page1={object:"page",has_more:true,next_page:"next",data:[first]},page2={object:"page",has_more:false,data:[second]};
 assert.equal((await multi(page1,page2)).providerReportedUsd,0.02);
 await assert.rejects(multi({...page1,next_page:null},page2),/CURSOR/);
 await assert.rejects(multi(page1,{...page2,data:[first]}),/INCOMPLETE/);
 await assert.rejects(multi(page1,{...page2,data:[],has_more:true,next_page:"next"}),/PAGINATION/);
 const prevStart=Date.UTC(2026,9,1)/1000,prevEnd=start;
 const prior=await collectCosts({key:"fixture",projectId,now,period:"previous",fetchImpl:async(url)=>{
  if(url.pathname.includes("/projects/"))return {ok:true,json:async()=>({id:projectId,name:"Ask Alpha Production",status:"active"})};
  assert.equal(url.searchParams.get("start_time"),String(prevStart));assert.equal(url.searchParams.get("end_time"),String(prevEnd));
  return {ok:true,json:async()=>({object:"page",has_more:false,data:Array.from({length:31},(_,i)=>({object:"bucket",start_time:prevStart+i*DAY,end_time:prevStart+(i+1)*DAY,results:i===0?[row]:[]}))})};
 }});
 assert.equal(prior.month,"2026-10-01");assert.equal(prior.period,"previous");assert.equal(prior.queriedThroughUtc,"2026-11-01T00:00:00.000Z");assert.equal(prior.providerReportedUsd,0.02);assert.equal(prior.automaticMeterWrite,false);
 const pairFetch=async(url)=>{
  if(url.pathname.includes("/projects/"))return {ok:true,json:async()=>({id:projectId,name:"Ask Alpha Production",status:"active"})};
  const begin=Number(url.searchParams.get("start_time")),finish=Number(url.searchParams.get("end_time"));
  return {ok:true,json:async()=>({object:"page",has_more:false,data:Array.from({length:Math.ceil((finish-begin)/DAY)},(_,i)=>({object:"bucket",start_time:begin+i*DAY,end_time:Math.min(begin+(i+1)*DAY,finish),results:i===0?[row]:[]}))})};
 };
 const pair=await collectMonthCloseEvidence({key:"fixture",projectId,now,fetchImpl:pairFetch});
 assert.equal(pair.previous.evidence.month,"2026-10-01");
 assert.equal(pair.current.evidence.month,"2026-11-01");
 assert.equal(pair.financeApproval,false);assert.equal(pair.reportingFreshnessVerified,false);
 assert.equal(pair.automaticMeterWrite,false);
 for(const p of [pair.previous,pair.current])assert.equal(p.sha256,createHash("sha256").update(JSON.stringify(p.evidence)).digest("hex"));
 assert.notEqual(pair.previous.sha256,pair.current.sha256);
 await assert.rejects(collectMonthCloseEvidence({key:"fixture",projectId,now:new Date("2026-11-01T00:00:00Z"),fetchImpl:pairFetch}),/NEW_MONTH_DATA_NOT_READY/);
 console.log("TASK20_COST_EVIDENCE_SELF_TEST_PASS");
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href){
 (async()=>{if(process.argv[2]==="--self-test")return selfTest();
 if(process.argv.length>3||(process.argv.length===3&&!["--previous-month","--month-close-pair"].includes(process.argv[2])))throw Error("UNSUPPORTED_ARGUMENTS");
 const opts={key:process.env.ALPHA_OPENAI_FINANCE_ADMIN_KEY,projectId:process.env.ALPHA_ASK_ALPHA_OPENAI_PROJECT_ID};
 const evidence=process.argv[2]==="--month-close-pair"?await collectMonthCloseEvidence(opts):await collectCosts({...opts,period:process.argv[2]==="--previous-month"?"previous":"current"});
 console.log(JSON.stringify(evidence));
 })().catch(()=>{console.error("TASK20_COST_EVIDENCE_FAILED_CLOSED");process.exitCode=1;});
}
