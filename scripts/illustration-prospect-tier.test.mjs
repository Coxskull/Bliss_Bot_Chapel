import test from "node:test";
import assert from "node:assert/strict";
import {createHmac} from "node:crypto";
import {authenticateAgentIllustration,executeAgentIllustration} from "../supabase/functions/alpha-public-intake/agent-illustration.mjs";
import {selectIllustrationTier,illustrationCost} from "../supabase/functions/alpha-public-intake/ask-alpha-illustration.mjs";
const secret="a".repeat(64),id="00000000-0000-4000-8000-000000000042";
const legacy={agent:"devin",format:"Square",job_id:id,purpose:"INTERNAL_SAMPLE",schema:"alpha.agent-illustration/v1",style:"Professional commercial",subject:"Fictional hotel concept",tenant:"ALPHA_INTERNAL"};
const prospect={...legacy,purpose:"PROSPECT_DRAFT",schema:"alpha.agent-illustration/v2"};
const settings={ALPHA_AGENT_ILLUSTRATION_ENABLED:"true",ALPHA_AGENT_ILLUSTRATION_HMAC_KEY:secret,ALPHA_ASK_ALPHA_IMAGE_ENABLED:"true",ALPHA_ASK_ALPHA_IMAGE_BUDGET_APPROVAL:"IMAGE_PILOT_V1",ALPHA_ASK_ALPHA_IMAGE_API_KEY:"synthetic-no-network",ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID:"proj_fixture",ALPHA_ASK_ALPHA_OPENAI_PROJECT_ID:"proj_fixture",ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID:"org-fixture",ALPHA_ASK_ALPHA_HASH_SECRET:"b".repeat(64)};
function req(p){const body=JSON.stringify(p),ts=String(Math.floor(Date.now()/1000)),signature=createHmac("sha256",Buffer.from(secret,"hex")).update("alpha-agent-illustration-v1\n"+ts+"\n").update(body).digest("hex");return new Request("https://example.test",{method:"POST",headers:{"content-type":"application/json","x-alpha-timestamp":ts,"x-alpha-signature":signature},body});}
const out=(_origin,data,status)=>({data,status});
test("legacy public and internal paths retain their original model, signed prospect disabled by default",()=>{
 const env=k=>settings[k];
 assert.deepEqual(selectIllustrationTier(null,env),{model:"gpt-image-2.5-flare",quality:"low",version:"legacy"});
 assert.deepEqual(selectIllustrationTier({agent:"devin"},env),{model:"gpt-image-2.5-flare",quality:"high",version:"legacy"});
 assert.equal(selectIllustrationTier({tier:"PROSPECT_DRAFT"},env),null);
 assert.equal(selectIllustrationTier({tier:"PAID_ORDER"},()=> "true"),null);
});
test("signed exact v2 prospect intent only, cannot self-assert payment",async()=>{
 const env=k=>settings[k];
 assert.deepEqual(await authenticateAgentIllustration(req(legacy),env),legacy);
 assert.deepEqual(await authenticateAgentIllustration(req(prospect),env),prospect);
 assert.equal(await authenticateAgentIllustration(req({...prospect,purpose:"PAID_ORDER"}),env),null);
 assert.equal(await authenticateAgentIllustration(req({...prospect,quality:"high"}),env),null);
 let calls=0;const result=await executeAgentIllustration({req:req(prospect),env,out,client:{rpc:()=>{calls++;throw Error("unexpected");}},providerFetch:()=>{calls++;throw Error("unexpected");}});
 assert.equal(result.status,503);assert.equal(result.data.error,"ILLUSTRATION_TIER_NOT_ENABLED");assert.equal(calls,0);
});
test("enabled prospect tier uses existing reservation and settlement with exact Flare low request",async()=>{
 const env=k=>({...settings,ALPHA_AGENT_PROSPECT_26_ENABLED:"true"})[k];
 const operations=[],png=Buffer.alloc(33);Buffer.from("89504e470d0a1a0a","hex").copy(png);png.write("IHDR",12);png.writeUInt32BE(1024,16);png.writeUInt32BE(1024,20);
 const usage={input_tokens:100,input_tokens_details:{text_tokens:100,image_tokens:0},output_tokens:200};
 const client={rpc:async(name,args)=>{operations.push({name,args});return name==="alpha_ask_illustration_reserve"?{data:{receipt_id:id,state:"RESERVED",is_replay:false}}:{data:true};}};
 let calls=0;const r=await executeAgentIllustration({req:req(prospect),env,out,client,providerFetch:async(url,options)=>{calls++;assert.equal(url,"https://api.openai.com/v1/images/generations");const body=JSON.parse(options.body);assert.equal(body.model,"gpt-image-2.6-flare");assert.equal(body.quality,"low");assert.equal(options.headers["Idempotency-Key"],id);return new Response(JSON.stringify({data:[{b64_json:png.toString("base64")}],usage}),{headers:{"x-request-id":"req_fixture"}});}});
 assert.equal(r.status,200);assert.equal(r.data.model,"gpt-image-2.6-flare");assert.equal(r.data.quality,"low");assert.equal(r.data.actual_cost_usd,illustrationCost(usage));assert.equal(r.data.release,"HELD");assert.equal(calls,1);
 assert.deepEqual(operations.map(x=>x.name),["alpha_ask_illustration_reserve","alpha_ask_illustration_settle"]);
 assert.equal(operations[1].args.p_actual_usd,illustrationCost(usage));
});

test("signed model metadata probe sends only two exact GETs and creates no reservation",async()=>{
 const p={agent:"devin",job_id:id,purpose:"MODEL_METADATA_ONLY",schema:"alpha.agent-model-readback/v1",tenant:"ALPHA_INTERNAL"};
 const env=k=>settings[k];let calls=0;
 const r=await executeAgentIllustration({req:req(p),env,out,client:{rpc:()=>{throw Error("unexpected reservation");}},providerFetch:async(url,opts)=>{
  calls++;assert.equal(opts.method,"GET");assert.equal(opts.body,undefined);assert.equal(opts.redirect,"error");
  const model=url.split("/").pop();assert.ok(["gpt-image-2.6-flare","gpt-image-2.6-sunburst"].includes(model));
  return new Response(JSON.stringify({id:model,object:"model"}));
 }});
 assert.equal(r.status,200);assert.equal(calls,2);assert.equal(r.data.models.every(x=>x.state==="VISIBLE"),true);assert.equal(r.data.generationEligibilityVerified,false);assert.equal(r.data.batchEligibilityVerified,false);assert.equal(r.data.paidGenerationCalls,0);assert.equal(r.data.reservationCreated,false);
 assert.equal(await authenticateAgentIllustration(req({...p,subject:"unapproved text"}),env),null);
});
test("metadata permission failure does not fall back or imply eligibility",async()=>{
 const p={agent:"devin",job_id:id,purpose:"MODEL_METADATA_ONLY",schema:"alpha.agent-model-readback/v1",tenant:"ALPHA_INTERNAL"};
 let calls=0;const r=await executeAgentIllustration({req:req(p),env:k=>settings[k],out,client:{rpc:()=>{throw Error("unexpected");}},providerFetch:async()=>{calls++;return new Response("private error",{status:403});}});
 assert.equal(calls,2);assert.equal(r.data.models.every(x=>x.state==="NOT_VISIBLE_OR_NOT_AUTHORIZED"),true);assert.equal(r.data.generationEligibilityVerified,false);
});

const batchProbe={schema:"alpha.agent-illustration-batch/v1",operation:"PROBE_ELIGIBILITY",tenant:"ALPHA_INTERNAL",requestId:id};
test("signed Batch eligibility is inert by default and rejects paid and arbitrary operations",async()=>{
 const env=k=>settings[k];let calls=0;const none=()=>{calls++;throw Error("unexpected provider or reservation");};
 const r=await executeAgentIllustration({req:req(batchProbe),env,out,client:{rpc:none},providerFetch:none});
 assert.equal(r.status,200);assert.equal(r.data.schema,"alpha.agent-illustration-batch/v1-result");assert.equal(r.data.model,"gpt-image-2.6-flare");assert.equal(r.data.quality,"medium");assert.equal(r.data.modelVisible,false);assert.equal(r.data.batchEndpointSupported,false);assert.equal(r.data.evidence.state,"PROBE_DISABLED");assert.equal(r.data.paidGenerationCalls,0);assert.equal(r.data.reservationCreated,false);
 for(const operation of ["CREATE_BATCH","FIND_BATCH","BATCH_STATUS","BATCH_RESULTS"])assert.equal((await executeAgentIllustration({req:req({...batchProbe,operation}),env,out,client:{rpc:none},providerFetch:none})).status,403);
 assert.equal(await authenticateAgentIllustration(req({...batchProbe,prompt:"not allowed"}),env),null);assert.equal(await authenticateAgentIllustration(req({...batchProbe,tenant:"OTHER"}),env),null);assert.equal(calls,0);
});
test("Batch probe uses only exact read-only metadata paths; visibility and list access never grant eligibility",async()=>{
 const env=k=>({...settings,ALPHA_AGENT_BATCH_PROBE_ENABLED:"true"})[k];const paths=[];
 const r=await executeAgentIllustration({req:req(batchProbe),env,out,client:{rpc:()=>{throw Error("unexpected reservation");}},providerFetch:async(url,opts)=>{
  paths.push(url);assert.equal(opts.method,"GET");assert.equal(opts.body,undefined);assert.equal(opts.redirect,"error");
  return url.endsWith("/models/gpt-image-2.6-flare")?new Response(JSON.stringify({id:"gpt-image-2.6-flare",object:"model"})):new Response(JSON.stringify({data:[{id:"private-batch"}]}));
 }});
 assert.deepEqual(paths,["https://api.openai.com/v1/models/gpt-image-2.6-flare","https://api.openai.com/v1/batches?limit=1"]);assert.equal(r.status,200);assert.equal(r.data.modelVisible,true);assert.equal(r.data.evidence.batchListAccessible,true);assert.equal(r.data.batchEndpointSupported,false);assert.equal(r.data.dispatchAuthorized,false);assert.doesNotMatch(JSON.stringify(r.data),/private-batch/);
});
test("unavailable model skips Batch list and remains held",async()=>{
 const env=k=>({...settings,ALPHA_AGENT_BATCH_PROBE_ENABLED:"true"})[k];let calls=0;
 const r=await executeAgentIllustration({req:req(batchProbe),env,out,client:{rpc:()=>{throw Error("unexpected reservation");}},providerFetch:async()=>{calls++;return new Response("not accessible",{status:404});}});
 assert.equal(calls,1);assert.equal(r.data.modelVisible,false);assert.equal(r.data.batchEndpointSupported,false);assert.equal(r.data.evidence.batchListHttpStatus,null);
});

test("signed FIND_BATCH retrieves only an immutable bound ledger ID, never a false negative",async()=>{
 const payload={...batchProbe,operation:"FIND_BATCH",inputDigest:"c".repeat(64)},env=k=>({...settings,ALPHA_AGENT_BATCH_RECOVERY_ENABLED:"true"})[k];
 let calls=0;
 const none=()=>{throw Error("unexpected provider call");};
 const disabled=await executeAgentIllustration({req:req(payload),env:k=>settings[k],out,client:{rpc:none},providerFetch:none});
 assert.equal(disabled.status,503);
 for(const state of ["BOUND","SETTLED","REVIEW_REQUIRED"]){
  const r=await executeAgentIllustration({req:req(payload),env,out,client:{rpc:async(name,args)=>{calls++;assert.equal(name,"alpha_ask_batch_find");assert.deepEqual(args,{p_input_digest:payload.inputDigest});return {data:[{state,provider_batch_id:"batch_fixture"}]};}},providerFetch:none});
  assert.equal(r.status,200);assert.equal(r.data.operation,"FIND_BATCH");assert.equal(r.data.providerBatchId,"batch_fixture");assert.equal(r.data.dispatchAuthorized,false);
 }
 for(const data of [[],[{state:"RESERVED",provider_batch_id:null}],[{state:"BOUND",provider_batch_id:"invalid"}]]){
  const r=await executeAgentIllustration({req:req(payload),env,out,client:{rpc:async()=>({data})},providerFetch:none});
  assert.ok([409,503].includes(r.status));assert.equal(Object.hasOwn(r.data,"providerBatchId"),false);
 }
 assert.equal(await authenticateAgentIllustration(req({...payload,inputDigest:"invalid"}),env),null);
 assert.equal(await authenticateAgentIllustration(req({...payload,prompt:"unapproved"}),env),null);
 assert.equal(calls,3);
});

test("signed BATCH_STATUS checks local immutable ownership and exact remote Batch metadata",async()=>{
 const payload={...batchProbe,operation:"BATCH_STATUS",providerBatchId:"batch_fixture"},env=k=>({...settings,ALPHA_AGENT_BATCH_RECOVERY_ENABLED:"true"})[k],digest="d".repeat(64);
 const row={state:"BOUND",provider_batch_id:payload.providerBatchId,input_digest:digest,item_count:2};
 const data={object:"batch",id:payload.providerBatchId,endpoint:"/v1/images/generations",metadata:{alpha_input_digest:digest,private:"not returned"},status:"completed",request_counts:{total:2,completed:1,failed:1}};
 let calls=0;
 const client={rpc:async(name,args)=>{assert.equal(name,"alpha_ask_batch_lookup");assert.deepEqual(args,{p_provider_batch_id:payload.providerBatchId});return {data:[row]};}};
 const providerFetch=async(url,opts)=>{calls++;assert.equal(url,"https://api.openai.com/v1/batches/batch_fixture");assert.equal(opts.method,"GET");assert.equal(opts.body,undefined);return new Response(JSON.stringify(data));};
 const r=await executeAgentIllustration({req:req(payload),env,out,client,providerFetch});
 assert.equal(r.status,200);assert.equal(r.data.batchStatus,"COMPLETED");assert.equal(r.data.completedItems,1);assert.equal(r.data.failedItems,1);assert.equal(r.data.dispatchAuthorized,false);assert.equal(r.data.paidGenerationCalls,0);assert.doesNotMatch(JSON.stringify(r.data),/not returned/);
 const no=await executeAgentIllustration({req:req(payload),env,out,client:{rpc:async()=>({data:[]})},providerFetch});assert.equal(no.status,503);assert.equal(calls,1);
 const off=await executeAgentIllustration({req:req(payload),env:k=>settings[k],out,client,providerFetch});assert.equal(off.status,503);assert.equal(calls,1);
 for(const patch of [{id:"batch_other"},{endpoint:"/v1/responses"},{metadata:{alpha_input_digest:"e".repeat(64)}},{request_counts:{total:2,completed:3,failed:0}},{status:"cancelling"}]){
  const bad=await executeAgentIllustration({req:req(payload),env,out,client,providerFetch:async()=>new Response(JSON.stringify({...data,...patch}))});
  assert.equal(bad.status,409);
 }
 assert.equal(await authenticateAgentIllustration(req({...payload,providerBatchId:"../files"}),env),null);
});
