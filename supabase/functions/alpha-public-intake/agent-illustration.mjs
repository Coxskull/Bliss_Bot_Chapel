import {handleIllustration} from "./ask-alpha-illustration.mjs";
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
  if(!p||Object.keys(p).sort().join(",")!=="agent,format,job_id,purpose,schema,style,subject,tenant"||p.tenant!=="ALPHA_INTERNAL"||!((p.schema==="alpha.agent-illustration/v1"&&p.purpose==="INTERNAL_SAMPLE")||(p.schema==="alpha.agent-illustration/v2"&&p.purpose==="PROSPECT_DRAFT"))||!agents.has(p.agent)||!uuid(p.job_id))return null;
  return p;
 }catch{return null;}
}
export async function executeAgentIllustration({req,client,out,env=k=>Deno.env.get(k),providerFetch=fetch}){
 const p=await authenticateAgentIllustration(req,env);
 if(!p)return out(null,{error:"AGENT_ILLUSTRATION_AUTH_REQUIRED"},403);
 return handleIllustration({payload:{subject:p.subject,style:p.style,format:p.format,session_id:p.job_id,request_key:p.job_id},req,client,origin:null,out,env,providerFetch,internal:{agent:p.agent,...(p.schema==="alpha.agent-illustration/v2"?{tier:"PROSPECT_DRAFT"}:{})}});
}
