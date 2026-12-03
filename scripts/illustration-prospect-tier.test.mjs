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

test("Batch result parser binds exact input digest, IDs, PNG hashes and never invents actual cost",async()=>{
 const {verifyBatchInput,normalizeBatchResults}=await import("../supabase/functions/alpha-public-intake/illustration-batch-results.mjs");
 const {createHash}=await import("node:crypto"),model="gpt-image-2.6-flare",quality="medium",size="1024x1024",other="00000000-0000-4000-8000-000000000043";
 const items=[{id,prompt:"Fictional retail art",generation:0},{id:other,prompt:"Fictional hotel art",generation:1}],digest=createHash("sha256").update(JSON.stringify({model,quality,size,items})).digest("hex");
 const input=items.map(x=>JSON.stringify({custom_id:x.id,method:"POST",url:"/v1/images/generations",body:{model,quality,size,prompt:x.prompt,n:1,output_format:"png"}})).join("\n");
 assert.deepEqual(await verifyBatchInput(input,digest,2,"0,1"),[id,other]);
 await assert.rejects(verifyBatchInput(input,"d".repeat(64),2,"0,1"));
 await assert.rejects(verifyBatchInput(input.replace("medium","low"),digest,2,"0,1"));
 await assert.rejects(verifyBatchInput(input,digest,2,"0,0"));
 await assert.rejects(verifyBatchInput(input,digest,2,undefined));
 const png=Buffer.alloc(100);Buffer.from("89504e470d0a1a0a","hex").copy(png);png.writeUInt32BE(13,8);png.write("IHDR",12);png.writeUInt32BE(1024,16);png.writeUInt32BE(1024,20);
 const good={id:"batch_req_fixture",custom_id:id,response:{status_code:200,body:{data:[{b64_json:png.toString("base64")}],usage:{output_tokens:100}}},error:null};
 const failed={id:"batch_req_failed",custom_id:other,response:null,error:{message:"private error"}};
 const counts={total:2,completed:1,failed:1};
 const normalized=await normalizeBatchResults(JSON.stringify(good),JSON.stringify(failed),[id,other],counts);
 assert.equal(normalized.items[0].artworkSha256,createHash("sha256").update(png).digest("hex"));assert.equal(normalized.items[1].error,"PROVIDER_ITEM_FAILED");assert.equal(normalized.actualCostMicroUsd,null);assert.equal(normalized.costBasis,"NOT_REPORTED_BY_PROVIDER");assert.doesNotMatch(JSON.stringify(normalized),/private error/);
 await assert.rejects(normalizeBatchResults(JSON.stringify(good),JSON.stringify({...failed,custom_id:id}),[id,other],counts));
 await assert.rejects(normalizeBatchResults(JSON.stringify(good),"",[id,other],counts));
 await assert.rejects(normalizeBatchResults(JSON.stringify(good),JSON.stringify(failed),[id,other],{total:2,completed:2,failed:0}));
});
test("signed BATCH_RESULTS retrieves only exact owned files and settles unknown cost as review required",async()=>{
 const {createHash}=await import("node:crypto"),model="gpt-image-2.6-flare",quality="medium",size="1024x1024",prompt="Fictional artwork",items=[{id,prompt,generation:0}];
 const digest=createHash("sha256").update(JSON.stringify({model,quality,size,items})).digest("hex");
 const input=JSON.stringify({custom_id:id,method:"POST",url:"/v1/images/generations",body:{model,quality,size,prompt,n:1,output_format:"png"}});
 const png=Buffer.alloc(100);Buffer.from("89504e470d0a1a0a","hex").copy(png);png.writeUInt32BE(13,8);png.write("IHDR",12);png.writeUInt32BE(1024,16);png.writeUInt32BE(1024,20);
 const output=JSON.stringify({id:"batch_req_fixture",custom_id:id,response:{status_code:200,body:{data:[{b64_json:png.toString("base64")}]}},error:null});
 const meta={object:"batch",id:"batch_fixture",endpoint:"/v1/images/generations",metadata:{alpha_input_digest:digest,alpha_generations:"0"},status:"completed",request_counts:{total:1,completed:1,failed:0},input_file_id:"file-input",output_file_id:"file-output",error_file_id:null};
 const env=k=>({...settings,ALPHA_AGENT_BATCH_RECOVERY_ENABLED:"true",ALPHA_AGENT_BATCH_RESULTS_ENABLED:"true"})[k],payload={...batchProbe,operation:"BATCH_RESULTS",providerBatchId:"batch_fixture"};
 let calls=[],rpc=[],manifest=null;
 const client={rpc:async(name,args)=>{rpc.push(name);if(name==="alpha_ask_batch_lookup")return {data:[{state:manifest?"REVIEW_REQUIRED":"BOUND",provider_batch_id:"batch_fixture",input_digest:digest,item_count:1,result_manifest_sha256:manifest}]};assert.equal(name,"alpha_ask_batch_settle");assert.equal(args.p_actual_cost_micro_usd,null);assert.equal(args.p_cost_basis,"NOT_REPORTED_BY_PROVIDER");manifest=args.p_manifest_sha256;return {data:"REVIEW_REQUIRED"};}};
 const providerFetch=async(url,opts)=>{calls.push(url);assert.equal(opts.method,"GET");assert.equal(opts.redirect,"error");return new Response(url.endsWith("/batch_fixture")?JSON.stringify(meta):url.endsWith("/file-input/content")?input:output);};
 const r=await executeAgentIllustration({req:req(payload),env,out,client,providerFetch});
 assert.equal(r.status,200);assert.equal(Object.hasOwn(r.data.items[0],"artworkBase64"),false);assert.equal(r.data.items[0].artworkSha256,createHash("sha256").update(png).digest("hex"));assert.equal(r.data.ledgerState,"REVIEW_REQUIRED");assert.deepEqual(rpc,["alpha_ask_batch_lookup","alpha_ask_batch_settle"]);assert.equal(calls.length,3);
 const disabled=await executeAgentIllustration({req:req(payload),env:k=>settings[k],out,client,providerFetch});assert.equal(disabled.status,503);assert.equal(calls.length,3);
 const art=await executeAgentIllustration({req:req({...payload,operation:"BATCH_ARTWORK",customId:id}),env,out,client,providerFetch});assert.equal(art.status,200);assert.equal(art.data.artworkBase64,png.toString("base64"));assert.equal(art.data.artworkSha256,r.data.items[0].artworkSha256);assert.equal(rpc.filter(x=>x==="alpha_ask_batch_settle").length,1);
 manifest="e".repeat(64);const corrupt=await executeAgentIllustration({req:req({...payload,operation:"BATCH_ARTWORK",customId:id}),env,out,client,providerFetch});assert.equal(corrupt.status,409);assert.equal(Object.hasOwn(corrupt.data,"artworkBase64"),false);
});

test("signed CREATE_BATCH requires exact authority, existing provider eligibility and binds once",async()=>{
 const {createHash}=await import("node:crypto"),model="gpt-image-2.6-flare",quality="medium",size="1024x1024",prompt="Fictional artwork",items=[{customId:id,model,quality,size,prompt,generation:0}];
 const digest=createHash("sha256").update(JSON.stringify({model,quality,size,items:[{id,prompt,generation:0}]})).digest("hex");
 const payload={...batchProbe,operation:"CREATE_BATCH",inputDigest:digest,model,quality,items};
 const config={...settings,ALPHA_AGENT_BATCH_PROBE_ENABLED:"true",ALPHA_AGENT_BATCH_RECOVERY_ENABLED:"true",ALPHA_AGENT_BATCH_RESULTS_ENABLED:"true",ALPHA_AGENT_BATCH_SUBMIT_ENABLED:"true",ALPHA_AGENT_BATCH_CAPABILITY_EVIDENCE_SHA256:"a".repeat(64)};
 const env=k=>config[k],events=[];
 const client={rpc:async(name,args)=>{events.push(name);if(name==="alpha_ask_batch_reserve"){assert.equal(args.p_input_digest,digest);return {data:[{state:"RESERVED",is_replay:false,provider_batch_id:null,max_cost_micro_usd:6600}]};}assert.equal(name,"alpha_ask_batch_bind");assert.equal(args.p_provider_batch_id,"batch_fixture");return {data:true};}};
 const fetcher=async(url,opts)=>{events.push(opts.method+" "+url);
  if(url.endsWith("/models/"+model))return new Response(JSON.stringify({id:model,object:"model"}));
  if(url.endsWith("/batches?limit=1"))return new Response("{}");
  if(url.endsWith("/files")){assert.equal(opts.body.get("purpose"),"batch");const line=JSON.parse((await opts.body.get("file").text()).trim());assert.equal(line.body.model,model);assert.equal(line.body.quality,quality);assert.equal(line.body.size,size);assert.equal(line.body.prompt,prompt);return new Response(JSON.stringify({object:"file",purpose:"batch",id:"file-fixture"}));}
  const body=JSON.parse(opts.body);assert.equal(body.endpoint,"/v1/images/generations");assert.equal(body.metadata.alpha_input_digest,digest);assert.equal(body.metadata.alpha_generations,"0");return new Response(JSON.stringify({object:"batch",id:"batch_fixture",input_file_id:"file-fixture",endpoint:body.endpoint,metadata:body.metadata}));
 };
 const off=await executeAgentIllustration({req:req(payload),env:k=>settings[k],out,client,providerFetch:fetcher});assert.equal(off.status,503);assert.equal(events.length,0);
 const bad=await executeAgentIllustration({req:req({...payload,inputDigest:"b".repeat(64)}),env,out,client,providerFetch:fetcher});assert.equal(bad.status,400);assert.equal(events.length,0);
 const denied=await executeAgentIllustration({req:req(payload),env:k=>k==="ALPHA_AGENT_BATCH_CAPABILITY_EVIDENCE_SHA256"?undefined:env(k),out,client,providerFetch:fetcher});assert.equal(denied.status,503);assert.equal(events.length,2);events.length=0;
 const noAuthority=await executeAgentIllustration({req:req(payload),env,out,client:{rpc:async()=>({error:{message:"no authority"}})},providerFetch:fetcher});assert.equal(noAuthority.status,503);assert.equal(events.length,2);events.length=0;
 const ok=await executeAgentIllustration({req:req(payload),env,out,client,providerFetch:fetcher});assert.equal(ok.status,200);assert.equal(ok.data.providerBatchId,"batch_fixture");assert.deepEqual(events,["GET https://api.openai.com/v1/models/"+model,"GET https://api.openai.com/v1/batches?limit=1","alpha_ask_batch_reserve","POST https://api.openai.com/v1/files","POST https://api.openai.com/v1/batches","alpha_ask_batch_bind"]);events.length=0;
 const replay=await executeAgentIllustration({req:req(payload),env,out,client:{rpc:async()=>({data:[{state:"BOUND",is_replay:true,provider_batch_id:"batch_fixture"}]})},providerFetch:fetcher});assert.equal(replay.status,200);assert.equal(replay.data.isReplay,true);assert.equal(events.length,2);
});
