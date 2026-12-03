// Strict provider-file normalization for the existing signed Factory contract.
// Docs: https://developers.openai.com/api/docs/guides/batch
// No cost is inferred from image dimensions, token usage or target economics.
const enc=new TextEncoder();
const uuid=x=>typeof x==="string"&&/^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(x);
const model="gpt-image-2.6-flare",quality="medium",size="1024x1024";
export const maxTransportBytes=512*1024;
export const maxFileBytes=24*1024*1024;
const bad=()=>{throw Error("BATCH_RESULT_UNVERIFIED");};
async function sha(bytes){return Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),n=>n.toString(16).padStart(2,"0")).join("");}
function lines(raw,limit){
 if(typeof raw!=="string"||enc.encode(raw).byteLength>limit)bad();
 const rows=raw.split(/\r?\n/).filter(x=>x.trim()!=="");
 if(rows.length>20)bad();
 return rows.map(x=>JSON.parse(x));
}
export async function verifyBatchInput(raw,digest,count,generations){
 if(typeof generations!=="string"||!/^[01](,[01]){0,19}$/.test(generations))bad();
 const rounds=generations.split(",").map(Number);
 if(rounds.length!==count)bad();
 const rows=lines(raw,128*1024),ids=new Set(),items=[];
 if(rows.length!==count||count<1||count>20)bad();
 for(const r of rows){
  const b=r?.body;
  if(!uuid(r?.custom_id)||ids.has(r.custom_id)||r.method!=="POST"||r.url!=="/v1/images/generations"||!b||
   Object.keys(b).sort().join(",")!=="model,n,output_format,prompt,quality,size"||b.model!==model||b.quality!==quality||b.size!==size||b.n!==1||b.output_format!=="png"||
   typeof b.prompt!=="string"||!b.prompt.trim()||enc.encode(b.prompt).byteLength>6000)bad();
  ids.add(r.custom_id);items.push({id:r.custom_id,prompt:b.prompt,generation:rounds[items.length]});
 }
 if(await sha(enc.encode(JSON.stringify({model,quality,size,items})))!==digest)bad();
 return [...ids];
}
export async function normalizeBatchResults(output,error,expected,counts,customId=null){
 return normalizeBatchRecords([...lines(output,maxFileBytes),...lines(error,maxFileBytes)],expected,counts,customId);
}
export async function normalizeBatchRecords(records,expected,counts,customId=null){
 if(!Array.isArray(expected)||expected.length<1||expected.length>20||new Set(expected).size!==expected.length||!expected.every(uuid))bad();
 const seen=new Map();
 if(counts.total!==expected.length||counts.completed+counts.failed!==counts.total||customId!==null&&!expected.includes(customId))bad();
 let successes=0,artwork=null;
 for await(const r of records){
  if(!expected.includes(r?.custom_id)||seen.has(r.custom_id)||typeof r.id!=="string"||!/^batch_req_[A-Za-z0-9_-]{1,120}$/.test(r.id))bad();
  const response=r.response;
  if(response?.status_code===200&&r.error==null){
   const b=response.body,art=b?.data?.[0]?.b64_json;
   if(!Array.isArray(b?.data)||b.data.length!==1||typeof art!=="string"||art.length<100||art.length>16*1024*1024||!/^iVBORw0KGgo[A-Za-z0-9+/]*={0,2}$/.test(art)||
     (b.output_format!=null&&b.output_format!=="png")||(b.quality!=null&&b.quality!==quality))bad();
   const decoded=atob(art),bytes=new Uint8Array(decoded.length);for(let i=0;i<decoded.length;i++)bytes[i]=decoded.charCodeAt(i);
   const view=new DataView(bytes.buffer);
   if(bytes.length<45||view.getUint32(8)!==13||String.fromCharCode(...bytes.slice(12,16))!=="IHDR"||view.getUint32(16)!==1024||view.getUint32(20)!==1024)bad();
   // Header and hash verification, not a claim of full PNG decode/visual QA.
   const artworkSha256=await sha(bytes);
   seen.set(r.custom_id,{customId:r.custom_id,status:"COMPLETED",artworkSha256,actualCostMicroUsd:null,providerItemId:r.id});
   if(r.custom_id===customId)artwork={customId,artworkBase64:art,artworkSha256};successes++;
  }else{
   if(!(r.error&&typeof r.error==="object")&&!(Number.isInteger(response?.status_code)&&response.status_code>=400&&response.status_code<=599))bad();
   // Never disclose raw provider error text, prompts or personal details.
   seen.set(r.custom_id,{customId:r.custom_id,status:"FAILED",error:"PROVIDER_ITEM_FAILED",actualCostMicroUsd:null,providerItemId:r.id});
  }
 }
 if(seen.size!==expected.length||successes!==counts.completed||seen.size-successes!==counts.failed)bad();
 const items=expected.map(id=>seen.get(id));
 return {items,artwork,manifestSha256:await sha(enc.encode(JSON.stringify(items))),actualCostMicroUsd:null,costBasis:"NOT_REPORTED_BY_PROVIDER"};
}
export async function readBatchFile(fileId,env,providerFetch,limit){
 if(typeof fileId!=="string"||!/^file-[A-Za-z0-9_-]{4,120}$/.test(fileId))bad();
 const r=await providerFetch("https://api.openai.com/v1/files/"+fileId+"/content",{method:"GET",redirect:"error",signal:AbortSignal.timeout(30000),headers:{Authorization:"Bearer "+env("ALPHA_ASK_ALPHA_IMAGE_API_KEY"),"OpenAI-Project":env("ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID"),"OpenAI-Organization":env("ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID")}});
 if(!r.ok||!r.body?.getReader){await r.body?.cancel().catch(()=>{});bad();}
 const reader=r.body.getReader(),decoder=new TextDecoder("utf-8",{fatal:true});let bytes=0,text="";
 try{for(;;){const {done,value}=await reader.read();if(done)break;bytes+=value.byteLength;if(bytes>limit)bad();text+=decoder.decode(value,{stream:true});}return text+decoder.decode();}
 finally{await reader.cancel().catch(()=>{});}
}

export async function buildBatchInput(items,digest){
 if(!Array.isArray(items)||items.length<1||items.length>20)bad();
 const ids=new Set(),lines=[];
 for(const item of items){
  if(!item||Object.keys(item).sort().join(",")!=="customId,generation,model,prompt,quality,size"||!uuid(item.customId)||ids.has(item.customId)||item.model!==model||item.quality!==quality||item.size!==size||![0,1].includes(item.generation)||typeof item.prompt!=="string"||!item.prompt.trim()||enc.encode(item.prompt).byteLength>6000)bad();
  ids.add(item.customId);
  lines.push(JSON.stringify({custom_id:item.customId,method:"POST",url:"/v1/images/generations",body:{model,quality,size,prompt:item.prompt,n:1,output_format:"png"}}));
 }
 const result=lines.join("\n")+"\n";
 await verifyBatchInput(result,digest,items.length,items.map(x=>x.generation).join(","));
 return result;
}
export async function providerJson(r){
 if(!r.ok||!r.body?.getReader){await r.body?.cancel().catch(()=>{});bad();}
 const reader=r.body.getReader(),decoder=new TextDecoder("utf-8",{fatal:true});let bytes=0,text="";
 try{for(;;){const {done,value}=await reader.read();if(done)break;bytes+=value.byteLength;if(bytes>65536)bad();text+=decoder.decode(value,{stream:true});}return JSON.parse(text+decoder.decode());}
 finally{await reader.cancel().catch(()=>{});}
}

// Stream provider result JSONL, retaining at most one record plus the requested
// artwork; do not load a whole 20-image batch into Edge memory. Total and line
// bounds include JSON framing; no truncation or partial manifest settlement.
export async function* streamBatchRecords(fileId,env,providerFetch){
 if(fileId==null)return;
 if(typeof fileId!=="string"||!/^file-[A-Za-z0-9_-]{4,120}$/.test(fileId))bad();
 const r=await providerFetch("https://api.openai.com/v1/files/"+fileId+"/content",{method:"GET",redirect:"error",signal:AbortSignal.timeout(45000),headers:{Authorization:"Bearer "+env("ALPHA_ASK_ALPHA_IMAGE_API_KEY"),"OpenAI-Project":env("ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID"),"OpenAI-Organization":env("ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID")}});
 if(!r.ok||!r.body?.getReader){await r.body?.cancel().catch(()=>{});bad();}
 const reader=r.body.getReader(),decoder=new TextDecoder("utf-8",{fatal:true});let total=0,pending="",count=0;
 const maxLine=17*1024*1024;
 try{
  for(;;){
   const {done,value}=await reader.read();
   if(!done){total+=value.byteLength;if(total>20*maxLine)bad();}
   pending+=done?decoder.decode():decoder.decode(value,{stream:true});
   let newline;
   while((newline=pending.indexOf("\n"))>=0){
    const line=pending.slice(0,newline);pending=pending.slice(newline+1);
    if(line.length>maxLine)bad();if(line.trim()){if(++count>20)bad();yield JSON.parse(line);}
   }
   if(pending.length>maxLine)bad();
   if(done){if(pending.trim()){if(++count>20)bad();yield JSON.parse(pending);}break;}
  }
 }finally{await reader.cancel().catch(()=>{});}
}
