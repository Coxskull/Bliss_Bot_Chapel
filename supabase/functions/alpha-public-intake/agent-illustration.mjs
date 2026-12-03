import {verifyBatchInput,normalizeBatchRecords,readBatchFile,buildBatchInput,providerJson,maxTransportBytes,streamBatchRecords} from "./illustration-batch-results.mjs";
import {handleIllustration,illustrationReadiness} from "./ask-alpha-illustration.mjs";
const agents=new Set(["codex","github","devin","chatgpt"]);
const uuid=x=>typeof x==="string"&&/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(x);
const enc=new TextEncoder();
export async function authenticateAgentIllustration(req,env=k=>Deno.env.get(k),now=Math.floor(Date.now()/1000)){
 if(req.method!=="POST"||req.headers.has("origin")||req.headers.get("content-type")!=="application/json")return null;
 if(env("ALPHA_AGENT_ILLUSTRATION_ENABLED")!=="true")return null;
 const secret=env("ALPHA_AGENT_ILLUSTRATION_HMAC_KEY"),ts=req.headers.get("x-alpha-timestamp"),sig=req.headers.get("x-alpha-signature");
 if(!/^[a-f0-9]{64}$/.test(secret||"")||!/^\d{10}$/.test(ts||"")||Math.abs(now-Number(ts))>60||!/^[a-f0-9]{64}$/.test(sig||""))return null;
 const reader=req.body?.getReader();if(!reader)return null;
 const chunks=[];let size=0;
 try{for(;;){const {done,value}=await reader.read();if(done)break;size+=value.length;if(size>128*1024)return null;chunks.push(value);}}
 catch{return null;}finally{await reader.cancel().catch(()=>{});}
 const bytes=new Uint8Array(size);let offset=0;for(const c of chunks){bytes.set(c,offset);offset+=c.length;}
 const prefix=enc.encode("alpha-agent-illustration-v1\n"+ts+"\n"),message=new Uint8Array(prefix.length+size);message.set(prefix);message.set(bytes,prefix.length);
 const fromHex=s=>Uint8Array.from(s.match(/../g),x=>parseInt(x,16));
 const key=await crypto.subtle.importKey("raw",fromHex(secret),{name:"HMAC",hash:"SHA-256"},false,["verify"]);
 if(!await crypto.subtle.verify("HMAC",key,fromHex(sig),message))return null;
 try{
  const p=JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(bytes));
  if(size>6000&&!(p?.schema==="alpha.agent-illustration-batch/v1"&&p.operation==="CREATE_BATCH"))return null;
  if(p?.schema==="alpha.agent-illustration-batch/v1"){
   // Read-only operations only. Never interpret an unresolved reservation as no submission.
   if(p.tenant!=="ALPHA_INTERNAL"||!uuid(p.requestId))return null;
   const keys=Object.keys(p).sort().join(",");
   if(p.operation==="PROBE_ELIGIBILITY")return keys==="operation,requestId,schema,tenant"?p:null;
   if(p.operation==="FIND_BATCH")return keys==="inputDigest,operation,requestId,schema,tenant"&&typeof p.inputDigest==="string"&&/^[a-f0-9]{64}$/.test(p.inputDigest)?p:null;
   if(p.operation==="CREATE_BATCH")return keys==="inputDigest,items,model,operation,quality,requestId,schema,tenant"&&p.model==="gpt-image-2.6-flare"&&p.quality==="medium"&&typeof p.inputDigest==="string"&&/^[a-f0-9]{64}$/.test(p.inputDigest)&&Array.isArray(p.items)&&p.items.length>=1&&p.items.length<=20?p:null;
   if(["BATCH_STATUS","BATCH_RESULTS"].includes(p.operation))return keys==="operation,providerBatchId,requestId,schema,tenant"&&typeof p.providerBatchId==="string"&&/^batch_[A-Za-z0-9_-]{4,120}$/.test(p.providerBatchId)?p:null;
   if(p.operation==="BATCH_ARTWORK")return keys==="customId,operation,providerBatchId,requestId,schema,tenant"&&typeof p.providerBatchId==="string"&&/^batch_[A-Za-z0-9_-]{4,120}$/.test(p.providerBatchId)&&typeof p.customId==="string"&&/^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(p.customId)?p:null;
   return null;
  }
  if(p?.schema==="alpha.agent-model-readback/v1"){
   return Object.keys(p).sort().join(",")==="agent,job_id,purpose,schema,tenant"&&p.tenant==="ALPHA_INTERNAL"&&p.purpose==="MODEL_METADATA_ONLY"&&agents.has(p.agent)&&uuid(p.job_id)?p:null;
  }
  if(!p||Object.keys(p).sort().join(",")!=="agent,format,job_id,purpose,schema,style,subject,tenant"||p.tenant!=="ALPHA_INTERNAL"||!((p.schema==="alpha.agent-illustration/v1"&&p.purpose==="INTERNAL_SAMPLE")||(p.schema==="alpha.agent-illustration/v2"&&p.purpose==="PROSPECT_DRAFT"))||!agents.has(p.agent)||!uuid(p.job_id))return null;
  return p;
 }catch{return null;}
}
export async function executeAgentIllustration({req,client,out,env=k=>Deno.env.get(k),providerFetch=fetch}){
 const p=await authenticateAgentIllustration(req,env);
 if(!p)return out(null,{error:"AGENT_ILLUSTRATION_AUTH_REQUIRED"},403);
 if(p.schema==="alpha.agent-illustration-batch/v1"){
  if(p.operation==="FIND_BATCH")return batchFind({p,client,out,env});
  if(p.operation==="BATCH_STATUS")return batchStatus({p,req,client,out,env,providerFetch});
  if(["BATCH_RESULTS","BATCH_ARTWORK"].includes(p.operation))return batchResults({p,req,client,out,env,providerFetch});
  if(p.operation==="CREATE_BATCH")return batchCreate({p,req,client,out,env,providerFetch});
  return batchEligibilityReadback({p,req,out,env,providerFetch});
 }
 if(p.schema==="alpha.agent-model-readback/v1")return modelReadback({p,req,out,env,providerFetch});
 return handleIllustration({payload:{subject:p.subject,style:p.style,format:p.format,session_id:p.job_id,request_key:p.job_id},req,client,origin:null,out,env,providerFetch,internal:{agent:p.agent,...(p.schema==="alpha.agent-illustration/v2"?{tier:"PROSPECT_DRAFT"}:{})}});
}

// Provider model metadata only. Never sends creative text, generates an image,
// reserves funds or implies that a visible model may actually be used.
export async function modelReadback({p,req,out,env,providerFetch,models=["gpt-image-2.6-flare","gpt-image-2.6-sunburst"]}){
 const reason=illustrationReadiness(req,env,true);
 if(reason)return out(null,{error:reason},503);
 const results=[];
 for(const model of models){
  let state="UNVERIFIED",status=null;
  try{
   const r=await providerFetch("https://api.openai.com/v1/models/"+model,{method:"GET",redirect:"error",signal:AbortSignal.timeout(10000),headers:{Authorization:"Bearer "+env("ALPHA_ASK_ALPHA_IMAGE_API_KEY"),"OpenAI-Project":env("ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID"),"OpenAI-Organization":env("ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID")}});
   status=r.status;
   if(r.ok&&r.body?.getReader){
    const reader=r.body.getReader(),decoder=new TextDecoder("utf-8",{fatal:true});let n=0,body="";
    try{for(;;){const {done,value}=await reader.read();if(done)break;n+=value.byteLength;if(n>65536)throw Error("MODEL_METADATA_LIMIT");body+=decoder.decode(value,{stream:true});}body+=decoder.decode();}
    finally{await reader.cancel().catch(()=>{});}
    const data=JSON.parse(body);
    if(data.id===model&&data.object==="model")state="VISIBLE";
   }else{
    state=[401,403,404].includes(status)?"NOT_VISIBLE_OR_NOT_AUTHORIZED":"UNVERIFIED";
    await r.body?.cancel().catch(()=>{});
   }
  }catch{state="UNVERIFIED";}
  results.push({model,state,httpStatus:status});
 }
 return out(null,{schema:"alpha.agent-model-readback-result/v1",requestId:p.job_id,models:results,generationEligibilityVerified:false,batchEligibilityVerified:false,paidGenerationCalls:0,reservationCreated:false,dispatchAuthorized:false},200);
}

const batchModel="gpt-image-2.6-flare";
// Devin's Factory transport expects the exact pinned model and explicit booleans.
// Model visibility and Batch list access do not establish support for the exact
// image generation endpoint, model, medium quality or commercial price.
async function batchEligibilityReadback({p,req,out,env,providerFetch}){
 const result={schema:"alpha.agent-illustration-batch/v1-result",operation:"PROBE_ELIGIBILITY",requestId:p.requestId,model:batchModel,quality:"medium",modelVisible:false,batchEndpointSupported:false,paidGenerationCalls:0,reservationCreated:false,dispatchAuthorized:false};
 if(env("ALPHA_AGENT_BATCH_PROBE_ENABLED")!=="true")return out(null,{...result,evidence:{state:"PROBE_DISABLED"}},200);
 const reason=illustrationReadiness(req,env,true);
 if(reason)return out(null,{...result,evidence:{state:reason}},200);
 const metadata=await modelReadback({p:{job_id:p.requestId},req,out:(_origin,data)=>data,env,providerFetch,models:[batchModel]});
 const model=metadata.models?.[0];
 result.modelVisible=model?.model===batchModel&&model.state==="VISIBLE";
 let batchListHttpStatus=null,batchListAccessible=false;
 if(result.modelVisible){
  try{
   const response=await providerFetch("https://api.openai.com/v1/batches?limit=1",{method:"GET",redirect:"error",signal:AbortSignal.timeout(10000),headers:{Authorization:"Bearer "+env("ALPHA_ASK_ALPHA_IMAGE_API_KEY"),"OpenAI-Project":env("ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID"),"OpenAI-Organization":env("ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID")}});
   batchListHttpStatus=response.status;
   // Do not expose or retain other jobs, identifiers, prompts or response bodies.
   batchListAccessible=response.ok;
   await response.body?.cancel().catch(()=>{});
  }catch{batchListAccessible=false;}
 }
 // The published model and endpoint support is documented; it does not prove
 // account-specific entitlement. Require the separately verified capability
 // evidence reference in the protected existing Edge configuration.
 const evidence=env("ALPHA_AGENT_BATCH_CAPABILITY_EVIDENCE_SHA256");
 result.batchEndpointSupported=result.modelVisible&&batchListAccessible&&/^[a-f0-9]{64}$/.test(evidence||"");
 return out(null,{...result,evidence:{state:result.batchEndpointSupported?"DOCUMENTED_SUPPORT_AND_RECORDED_PROJECT_EVIDENCE":"EXACT_BATCH_CAPABILITY_UNVERIFIED",modelMetadataState:model?.state??"UNVERIFIED",modelHttpStatus:model?.httpStatus??null,batchListHttpStatus,batchListAccessible,capabilityEvidenceSha256:result.batchEndpointSupported?evidence:null}},200);
}

async function batchFind({p,client,out,env}){
 if(env("ALPHA_AGENT_BATCH_RECOVERY_ENABLED")!=="true")return out(null,{error:"BATCH_RECOVERY_DISABLED"},503);
 try{
  const {data,error}=await client.rpc("alpha_ask_batch_find",{p_input_digest:p.inputDigest});
  if(error||!Array.isArray(data)||data.length!==1)return out(null,{error:"BATCH_RECOVERY_UNVERIFIED"},503);
  const row=data[0];
  if(!row||!["BOUND","SETTLED","REVIEW_REQUIRED"].includes(row.state)||typeof row.provider_batch_id!=="string"||!/^batch_[A-Za-z0-9_-]{4,120}$/.test(row.provider_batch_id))
   return out(null,{error:"BATCH_RECOVERY_UNRESOLVED"},409);
  return out(null,{schema:"alpha.agent-illustration-batch/v1-result",operation:"FIND_BATCH",requestId:p.requestId,providerBatchId:row.provider_batch_id,ledgerState:row.state,paidGenerationCalls:0,reservationCreated:false,dispatchAuthorized:false},200);
 }catch{return out(null,{error:"BATCH_RECOVERY_UNVERIFIED"},503);}
}

async function batchStatus({p,req,client,out,env,providerFetch,internal=false}){
 if(env("ALPHA_AGENT_BATCH_RECOVERY_ENABLED")!=="true")return out(null,{error:"BATCH_RECOVERY_DISABLED"},503);
 const reason=illustrationReadiness(req,env,true);
 if(reason)return out(null,{error:reason},503);
 try{
  const {data,error}=await client.rpc("alpha_ask_batch_lookup",{p_provider_batch_id:p.providerBatchId});
  if(error||!Array.isArray(data)||data.length!==1)return out(null,{error:"BATCH_STATUS_UNVERIFIED"},503);
  const row=data[0];
  if(!row||!["BOUND","SETTLED","REVIEW_REQUIRED"].includes(row.state)||row.provider_batch_id!==p.providerBatchId||typeof row.input_digest!=="string"||!/^[a-f0-9]{64}$/.test(row.input_digest)||!Number.isSafeInteger(row.item_count)||row.item_count<1||row.item_count>20)return out(null,{error:"BATCH_STATUS_UNVERIFIED"},409);
  const response=await providerFetch("https://api.openai.com/v1/batches/"+p.providerBatchId,{method:"GET",redirect:"error",signal:AbortSignal.timeout(10000),headers:{Authorization:"Bearer "+env("ALPHA_ASK_ALPHA_IMAGE_API_KEY"),"OpenAI-Project":env("ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID"),"OpenAI-Organization":env("ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID")}});
  if(!response.ok||!response.body?.getReader){await response.body?.cancel().catch(()=>{});return out(null,{error:"BATCH_STATUS_UNVERIFIED"},503);}
  const reader=response.body.getReader(),decoder=new TextDecoder("utf-8",{fatal:true});let size=0,body="";
  try{for(;;){const {done,value}=await reader.read();if(done)break;size+=value.byteLength;if(size>65536)throw Error("BATCH_STATUS_LIMIT");body+=decoder.decode(value,{stream:true});}body+=decoder.decode();}
  finally{await reader.cancel().catch(()=>{});}
  const result=JSON.parse(body),status=typeof result.status==="string"?result.status.toUpperCase():null;
  const counts=result.request_counts;
  if(result.object!=="batch"||result.id!==p.providerBatchId||result.endpoint!=="/v1/images/generations"||result.metadata?.alpha_input_digest!==row.input_digest||
   !["VALIDATING","IN_PROGRESS","FINALIZING","COMPLETED","FAILED","EXPIRED","CANCELLED"].includes(status)||
   !counts||![counts.total,counts.completed,counts.failed].every(n=>Number.isSafeInteger(n)&&n>=0)||counts.total!==row.item_count||counts.completed+counts.failed>counts.total)
   return out(null,{error:"BATCH_STATUS_UNVERIFIED"},409);
  if(internal)return {row,result,status,counts};
  return out(null,{schema:"alpha.agent-illustration-batch/v1-result",operation:"BATCH_STATUS",requestId:p.requestId,providerBatchId:p.providerBatchId,batchStatus:status,completedItems:counts.completed,failedItems:counts.failed,ledgerState:row.state,paidGenerationCalls:0,reservationCreated:false,dispatchAuthorized:false},200);
 }catch{return out(null,{error:"BATCH_STATUS_UNVERIFIED"},503);}
}

async function batchResults({p,req,client,out,env,providerFetch}){
 if(env("ALPHA_AGENT_BATCH_RESULTS_ENABLED")!=="true")return out(null,{error:"BATCH_RESULTS_DISABLED"},503);
 try{
  const info=await batchStatus({p,req,client,out:(_origin,data,status)=>({error:data.error,statusCode:status}),env,providerFetch,internal:true});
  if(!info?.row)return out(null,{error:"BATCH_RESULTS_UNVERIFIED"},info?.statusCode||503);
  const {row,result,status,counts}=info;
  if(!["COMPLETED","FAILED","EXPIRED","CANCELLED"].includes(status)||counts.completed+counts.failed!==counts.total)return out(null,{error:"BATCH_RESULTS_NOT_COMPLETE"},409);
  const artwork=p.operation==="BATCH_ARTWORK";
  if(artwork&&(!["REVIEW_REQUIRED","SETTLED"].includes(row.state)||typeof row.result_manifest_sha256!=="string"))return out(null,{error:"BATCH_MANIFEST_REQUIRED"},409);
  const expected=await verifyBatchInput(await readBatchFile(result.input_file_id,env,providerFetch,128*1024),row.input_digest,row.item_count,result.metadata?.alpha_generations);
  async function* records(){yield* streamBatchRecords(result.output_file_id,env,providerFetch);yield* streamBatchRecords(result.error_file_id,env,providerFetch);}
  const normalized=await normalizeBatchRecords(records(),expected,counts,artwork?p.customId:null);
  if(artwork){
   if(row.result_manifest_sha256!==normalized.manifestSha256||!normalized.artwork)return out(null,{error:"BATCH_ARTWORK_UNVERIFIED"},409);
   return out(null,{schema:"alpha.agent-illustration-batch/v1-result",operation:"BATCH_ARTWORK",requestId:p.requestId,providerBatchId:p.providerBatchId,...normalized.artwork,release:"HELD",delivery:"NOT_SENT",paidGenerationCalls:0},200);
  }
  const data={schema:"alpha.agent-illustration-batch/v1-result",operation:"BATCH_RESULTS",requestId:p.requestId,providerBatchId:p.providerBatchId,items:normalized.items,manifestSha256:normalized.manifestSha256,costBasis:normalized.costBasis,ledgerState:"REVIEW_REQUIRED",paidGenerationCalls:0,reservationCreated:false,dispatchAuthorized:false};
  // Metadata-only response fits the Factory limit; individual artwork is retrieved separately.
  if(enc.encode(JSON.stringify(data)).byteLength>maxTransportBytes)return out(null,{error:"BATCH_RESULT_TRANSPORT_LIMIT"},413);
  const settled=await client.rpc("alpha_ask_batch_settle",{p_input_digest:row.input_digest,p_provider_batch_id:p.providerBatchId,p_terminal_status:status,p_result_count:expected.length,p_manifest_sha256:normalized.manifestSha256,p_actual_cost_micro_usd:null,p_cost_basis:normalized.costBasis});
  if(settled.error||settled.data!=="REVIEW_REQUIRED")return out(null,{error:"BATCH_RECONCILIATION_UNVERIFIED"},503);
  return out(null,data,200);
 }catch{return out(null,{error:"BATCH_RESULTS_UNVERIFIED"},503);}
}

async function batchCreate({p,req,client,out,env,providerFetch}){
 if(env("ALPHA_AGENT_BATCH_SUBMIT_ENABLED")!=="true"||env("ALPHA_AGENT_BATCH_RESULTS_ENABLED")!=="true"||env("ALPHA_AGENT_BATCH_RECOVERY_ENABLED")!=="true")return out(null,{error:"BATCH_SUBMISSION_DISABLED"},503);
 const reason=illustrationReadiness(req,env,true);
 if(reason)return out(null,{error:reason},503);
 let input;
 try{input=await buildBatchInput(p.items,p.inputDigest);}catch{return out(null,{error:"BATCH_INPUT_UNVERIFIED"},400);}
 try{
  const probe=await batchEligibilityReadback({p,req,env,providerFetch,out:(_origin,data)=>data});
  if(probe.modelVisible!==true||probe.batchEndpointSupported!==true)return out(null,{error:"BATCH_ELIGIBILITY_REQUIRED"},503);
  const reservation=await client.rpc("alpha_ask_batch_reserve",{p_input_digest:p.inputDigest,p_request_key:p.requestId,p_item_count:p.items.length});
  if(reservation.error||!Array.isArray(reservation.data)||reservation.data.length!==1)return out(null,{error:"BATCH_COST_AUTHORITY_OR_METERING_HOLD"},503);
  const row=reservation.data[0];
  if(row?.is_replay===true){
   if(["BOUND","SETTLED","REVIEW_REQUIRED"].includes(row.state)&&typeof row.provider_batch_id==="string"&&/^batch_[A-Za-z0-9_-]{4,120}$/.test(row.provider_batch_id))
    return out(null,{schema:"alpha.agent-illustration-batch/v1-result",operation:"CREATE_BATCH",requestId:p.requestId,providerBatchId:row.provider_batch_id,isReplay:true,dispatchAuthorized:false},200);
   return out(null,{error:"BATCH_SUBMISSION_UNRESOLVED"},409);
  }
  if(row?.state!=="RESERVED"||row.is_replay!==false||row.provider_batch_id!==null||!Number.isSafeInteger(row.max_cost_micro_usd)||row.max_cost_micro_usd<p.items.length*6600)return out(null,{error:"BATCH_COST_AUTHORITY_OR_METERING_HOLD"},503);
  // From here any uncertain outcome stays reserved. Never blindly upload or submit again.
  const headers={Authorization:"Bearer "+env("ALPHA_ASK_ALPHA_IMAGE_API_KEY"),"OpenAI-Project":env("ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID"),"OpenAI-Organization":env("ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID")};
  const form=new FormData();form.set("purpose","batch");form.set("file",new Blob([input],{type:"application/jsonl"}),"alpha-"+p.inputDigest+".jsonl");
  const file=await providerJson(await providerFetch("https://api.openai.com/v1/files",{method:"POST",redirect:"error",signal:AbortSignal.timeout(20000),headers,body:form}));
  if(file.object!=="file"||file.purpose!=="batch"||typeof file.id!=="string"||!/^file-[A-Za-z0-9_-]{4,120}$/.test(file.id))throw Error("BATCH_FILE_UNVERIFIED");
  const created=await providerJson(await providerFetch("https://api.openai.com/v1/batches",{method:"POST",redirect:"error",signal:AbortSignal.timeout(20000),headers:{...headers,"Content-Type":"application/json"},body:JSON.stringify({input_file_id:file.id,endpoint:"/v1/images/generations",completion_window:"24h",metadata:{alpha_input_digest:p.inputDigest,alpha_generations:p.items.map(x=>x.generation).join(",")}})}));
  if(created.object!=="batch"||typeof created.id!=="string"||!/^batch_[A-Za-z0-9_-]{4,120}$/.test(created.id)||created.input_file_id!==file.id||created.endpoint!=="/v1/images/generations"||created.metadata?.alpha_input_digest!==p.inputDigest||created.metadata?.alpha_generations!==p.items.map(x=>x.generation).join(","))throw Error("BATCH_CREATE_UNVERIFIED");
  const bound=await client.rpc("alpha_ask_batch_bind",{p_input_digest:p.inputDigest,p_request_key:p.requestId,p_provider_batch_id:created.id});
  if(bound.error||bound.data!==true)throw Error("BATCH_BIND_UNVERIFIED");
  return out(null,{schema:"alpha.agent-illustration-batch/v1-result",operation:"CREATE_BATCH",requestId:p.requestId,providerBatchId:created.id,isReplay:false,reservationCreated:true,release:"HELD",delivery:"NOT_SENT"},200);
 }catch{return out(null,{error:"BATCH_SUBMISSION_UNRESOLVED"},503);}
}
