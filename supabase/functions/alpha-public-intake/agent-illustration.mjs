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
 try{for(;;){const {done,value}=await reader.read();if(done)break;size+=value.length;if(size>6000)return null;chunks.push(value);}}
 catch{return null;}finally{await reader.cancel().catch(()=>{});}
 const bytes=new Uint8Array(size);let offset=0;for(const c of chunks){bytes.set(c,offset);offset+=c.length;}
 const prefix=enc.encode("alpha-agent-illustration-v1\n"+ts+"\n"),message=new Uint8Array(prefix.length+size);message.set(prefix);message.set(bytes,prefix.length);
 const fromHex=s=>Uint8Array.from(s.match(/../g),x=>parseInt(x,16));
 const key=await crypto.subtle.importKey("raw",fromHex(secret),{name:"HMAC",hash:"SHA-256"},false,["verify"]);
 if(!await crypto.subtle.verify("HMAC",key,fromHex(sig),message))return null;
 try{
  const p=JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(bytes));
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
 if(p.schema==="alpha.agent-model-readback/v1")return modelReadback({p,req,out,env,providerFetch});
 return handleIllustration({payload:{subject:p.subject,style:p.style,format:p.format,session_id:p.job_id,request_key:p.job_id},req,client,origin:null,out,env,providerFetch,internal:{agent:p.agent,...(p.schema==="alpha.agent-illustration/v2"?{tier:"PROSPECT_DRAFT"}:{})}});
}

// Provider model metadata only. Never sends creative text, generates an image,
// reserves funds or implies that a visible model may actually be used.
export async function modelReadback({p,req,out,env,providerFetch}){
 const reason=illustrationReadiness(req,env,true);
 if(reason)return out(null,{error:reason},503);
 const models=["gpt-image-2.6-flare","gpt-image-2.6-sunburst"],results=[];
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
