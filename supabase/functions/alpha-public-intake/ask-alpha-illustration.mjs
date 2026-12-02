import {academyPromptGuidance,selectAcademyReference,academySourceCommit} from "./academy-reference-guidance.mjs";
import {containsSensitiveChatData} from "./ask-alpha.mjs";
export const illustrationNotice="AGM-ASK-ALPHA-ILLUSTRATION-2026-12-02";
const legacyModel="gpt-image-2.5-flare";
// Disabled by default, separate signed prospect-only lane. A caller-provided
// paid-order string is never commercial payment authority.
export function selectIllustrationTier(internal,env){
 if(!internal?.tier)return {model:legacyModel,quality:internal?"high":"low",version:"legacy"};
 if(internal.tier!=="PROSPECT_DRAFT"||env("ALPHA_AGENT_PROSPECT_26_ENABLED")!=="true")return null;
 return {model:"gpt-image-2.6-flare",quality:"low",version:"prospect-v2"};
}
const sizes={Square:"1024x1024",Portrait:"1024x1536",Landscape:"1536x1024","Stream advertising placement":"1536x1024"};
const styles=["Professional commercial","Photorealistic product","Editorial illustration","Flat vector","Watercolor","3D illustration","Choose for me"];
const uuid=x=>typeof x==="string"&&/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(x);
async function hash(salt,value){
 const key=await crypto.subtle.importKey("raw",new TextEncoder().encode(salt),{name:"HMAC",hash:"SHA-256"},false,["sign"]);
 return Array.from(new Uint8Array(await crypto.subtle.sign("HMAC",key,new TextEncoder().encode(value))),n=>n.toString(16).padStart(2,"0")).join("");
}
export function illustrationCost(u){
 const t=u?.input_tokens_details?.text_tokens,i=u?.input_tokens_details?.image_tokens,o=u?.output_tokens;
 if(![t,i,o,u?.input_tokens].every(n=>Number.isSafeInteger(n)&&n>=0)||i!==0||t+i!==u.input_tokens||o===0)throw Error("USAGE");
 const cost=Math.ceil((t*5+i*8+o*30)*100)/100000000;
 if(!Number.isFinite(cost)||cost<0||cost>=10000)throw Error("COST_ENCODING");
 return cost;
}
async function boundedJson(response,signal,limit=9*1024*1024){
 const reader=response.body?.getReader();if(!reader)throw Error("BODY");
 let size=0;const chunks=[];const abort=()=>void reader.cancel().catch(()=>{});
 signal.addEventListener("abort",abort,{once:true});
 try{for(;;){const {done,value}=await reader.read();if(signal.aborted)throw Error("TIMEOUT");if(done)break;size+=value.byteLength;if(size>limit)throw Error("SIZE");chunks.push(value);}}
 finally{signal.removeEventListener("abort",abort);await reader.cancel().catch(()=>{});}
 const bytes=new Uint8Array(size);let pos=0;for(const chunk of chunks){bytes.set(chunk,pos);pos+=chunk.length;}
 return JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(bytes));
}
// Read-only readiness: never reserve a receipt, transmit a prompt or contact OpenAI.
export function illustrationReadiness(req,env=k=>Deno.env.get(k),internal=false){
 if(env("ALPHA_ASK_ALPHA_IMAGE_ENABLED")!=="true"||env("ALPHA_ASK_ALPHA_IMAGE_BUDGET_APPROVAL")!=="IMAGE_PILOT_V1")return "ILLUSTRATION_NOT_ENABLED";
 // Owner-approved existing project: a dedicated image key is permitted within it.
 // Owner-confirmed provider hard spend ceiling governs this image lane.
 const apiKey=env("ALPHA_ASK_ALPHA_IMAGE_API_KEY"),project=env("ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID"),org=env("ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID"),salt=env("ALPHA_ASK_ALPHA_HASH_SECRET");
 if(!apiKey||!salt||salt.length<32||!/^proj_[A-Za-z0-9_-]{4,96}$/.test(project||"")||project!==env("ALPHA_ASK_ALPHA_OPENAI_PROJECT_ID")||!/^org-[A-Za-z0-9_-]{4,96}$/.test(org||""))return "ILLUSTRATION_NOT_CONFIGURED";
 if(internal)return env("ALPHA_AGENT_ILLUSTRATION_ENABLED")==="true"?null:"AGENT_ILLUSTRATION_NOT_ENABLED";
 const ingress=env("ALPHA_ASK_ALPHA_INGRESS_VERIFIED"),ip=req.headers.get("cf-connecting-ip")?.trim();
 if(!["CF_IP_OVERWRITE_PROBE_PASS_V1","CF_IP_SPOOF_DENIED_AT_EDGE_V1"].includes(ingress)||!ip||ip.length>45||!/^[a-fA-F0-9.:]+$/.test(ip))return "ILLUSTRATION_INGRESS_UNVERIFIED";
 return null;
}
// Grounded in ALPHA-VIDEO-GEOMETRY-QUALITY-357-RECEIPT.md.
// These are concept instructions, not pixel-accurate production compositions.
export function buildIllustrationPrompt(p){
 const subject=p.subject.trim();
 const broadcast=p.format==="Stream advertising placement"||/\b(?:live[ -]?stream|broadcast|podcast|ad(?:vertising)? placement in (?:a )?stream)\b/i.test(subject);
 let guidance="";
 if(broadcast){
  const count=subject.match(/\b([246])\s*[- ]?\s*(?:spaces?|slots?|panels?|ads?|rectangles?)\b/i)?.[1];
  const layout=count==="6"?"Six ad rectangles: two equal top banners, two equal bottom banners, full-height left and right side panels between the bands; one uninterrupted central creator region.":count==="4"?"Four ad rectangles: two equal top banners and two equal bottom banners, one uninterrupted center video.":count==="2"?"Two equal bottom advertising rectangles, with one uninterrupted creator region above.":"Show one continuous fictional creator livestream and a clearly separated sponsor banner or side panel; keep the host and main content visible.";
  guidance=" The word stream means an ONLINE VIDEO BROADCAST, not a river or creek. Render a complete fictional broadcast screen mockup with real-looking hosts or creator content, a LIVE indicator, and the requested business's advertisement integrated in the screen. "+layout+" Maintain clear hierarchy, readable text, original brand identity and no overlapping ads. Treat this as a conceptual preview, not exact ALPHA 1920x1080 production geometry, live inventory, approved placement or delivered campaign.";
 }else guidance=" Create the requested original commercial artwork with legible brand messaging, appropriate visual hierarchy and no imitation of another brand.";
 return "Create an original professional illustration. Visual style: "+p.style+". Subject (creative brief): "+subject+"."+guidance+" No invented contact details, prices, certifications, endorsements or guaranteed results.";
}
// Prompt policy is a creative instruction, not OCR or proof of copy accuracy.
export const premiumCopyPolicy="ALPHA_APPROVED_COPY_ONLY_V1";
export function buildPremiumIllustrationPrompt(p){
 const subject=p.subject.trim();
 // Internal provider artwork is a compositor input. Landscape is a dimension,
 // not a broadcast layout; only explicit placement intent selects a mockup.
 const placement=p.format==="Stream advertising placement"||/\b(?:livestream|live stream|broadcast|podcast)\s+(?:sponsorship\s+)?(?:screen\s+)?(?:mockup|layout|overlay|placement\s+mockup)\b/i.test(subject);
 const guidance=placement
  ?" Create a fictional sponsorship composition with distinct creator and advertising regions, only where requested. Keep the creator region neutral unless the brief explicitly asks for a fictional presenter. Preserve clear space for compositor overlays. Do not render live status badges, viewer counts, chat messages, reactions, handles, platform chrome or invented audience statistics. No implication of actual sponsorship."
  :" Create standalone commercial product or service artwork, with cinematic visual hierarchy and clean negative space for compositor branding. Do not introduce a presenter, split-screen, broadcast interface, livestream status, audience metrics, chat or social platform controls merely because the audience or intended distribution is mentioned.";
 return "Create an original professional illustration. Visual style: "+p.style+". Subject (creative brief): "+subject+"."+guidance+academyPromptGuidance(p.subject)+"\nMANDATORY COMMERCIAL COPY RULE: Use only the exact text explicitly requested for display in the brief. Do not add slogans, taglines, captions, filler, prices, discounts, calls to action, comparative or superiority claims, endorsements, contact details, extra brand names, or invented factual statements. If no exact display copy is supplied, render an entirely text-free image. Descriptions of mood, design and scene are not display copy. If a requested word cannot be rendered accurately, leave its space blank for the ALPHA compositor; never improvise a replacement. Preserve clear negative space, professional visual hierarchy and product fidelity. Internal concept, not approved advertising.";
}
export async function handleIllustration({payload,req,client,origin,out,env=k=>Deno.env.get(k),providerFetch=fetch,internal=null}){
 const p=payload;
 if(!internal&&(p.notice_version!==illustrationNotice||p.image_processing_consent!==true))return out(origin,{error:"ILLUSTRATION_CONSENT_REQUIRED"},403);
 if(!uuid(p.session_id)||!uuid(p.request_key)||typeof p.subject!=="string"||!p.subject.trim()||p.subject.length>1200||
 containsSensitiveChatData(p.subject)||!styles.includes(p.style)||!Object.hasOwn(sizes,p.format))return out(origin,{error:"INVALID_ILLUSTRATION_BRIEF"},422);
 const reason=illustrationReadiness(req,env,!!internal);
 if(reason)return out(origin,{error:reason},503);
 const apiKey=env("ALPHA_ASK_ALPHA_IMAGE_API_KEY"),project=env("ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID"),org=env("ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID"),salt=env("ALPHA_ASK_ALPHA_HASH_SECRET");
 const ip=internal?"agent:"+internal.agent:req.headers.get("cf-connecting-ip").trim();
 const selected=selectIllustrationTier(internal,env);
 if(!selected)return out(origin,{error:"ILLUSTRATION_TIER_NOT_ENABLED"},503);
 const {model,quality,version}=selected;
 // Preserve historical reservation identity exactly. New tier binds model,
 // quality and purpose into the existing input hash, not a second ledger.
 const input=JSON.stringify(internal?(version==="legacy"?[p.subject,p.style,p.format,quality,internal.agent]:[p.subject,p.style,p.format,quality,internal.agent,model,version]):[p.subject,p.style,p.format]);
 let receipt;
 try{
 const result=await client.rpc("alpha_ask_illustration_reserve",{p_request_key:p.request_key,p_session_hash:await hash(salt,"image-session:"+p.session_id),p_ip_hash:await hash(salt,"image-ip:"+ip),p_input_hash:await hash(salt,"image-input:"+input)});
 if(result.error){
  const code=result.error.message;
  if(code==="UNRECONCILED_IMAGE_USAGE")return out(origin,{error:"ILLUSTRATION_RECONCILIATION_REQUIRED"},503);
  if(code==="IMAGE_PROVIDER_LIMIT_COOLDOWN")return out(origin,{error:"ILLUSTRATION_PROVIDER_LIMIT"},429);
  if(code==="IMAGE_AUTH_REPAIR_REQUIRED")return out(origin,{error:"ILLUSTRATION_AUTH_REJECTED"},503);
  return out(origin,{error:"ILLUSTRATION_BUDGET_OR_METERING_HOLD"},503);
 }
 receipt=Array.isArray(result.data)?result.data[0]:result.data;
 if(!uuid(receipt?.receipt_id)||receipt.state!=="RESERVED"||receipt.is_replay!==false)return out(origin,{error:"ILLUSTRATION_ALREADY_RESERVED"},409);
 }catch{return out(origin,{error:"ILLUSTRATION_METERING_UNAVAILABLE"},503);}
 let state="UNKNOWN",image=null,usd=null,providerId=null,outputHash=null,usage=null;
 let failure="NETWORK",providerStatus=0,providerLimitRejected=false;
 const abort=new AbortController(),timer=setTimeout(()=>abort.abort(),internal?105000:55000);
 try{
 const response=await providerFetch("https://api.openai.com/v1/images/generations",{method:"POST",redirect:"error",signal:abort.signal,headers:{"Authorization":"Bearer "+apiKey,"Content-Type":"application/json","OpenAI-Project":project,"OpenAI-Organization":org,"Idempotency-Key":p.request_key},
 body:JSON.stringify({model,n:1,quality,size:sizes[p.format],output_format:"png",prompt:internal?buildPremiumIllustrationPrompt(p):buildIllustrationPrompt(p)})});
 providerStatus=response.status;
 const candidateId=response.headers.get("x-request-id");
 if(candidateId&&/^[A-Za-z0-9_-]{1,180}$/.test(candidateId))providerId=candidateId;
 failure="PROVIDER_HTTP";
 if(!response.ok){
  if([429,402,403].includes(providerStatus)&&/^req_[A-Za-z0-9_-]+$/.test(providerId||"")){
   // Read only the error code, never expose the response body.
   const rejected=await boundedJson(response,abort.signal);
   providerLimitRejected=["project_spend_limit_exceeded","organization_spend_limit_exceeded","organization_usage_limit_exceeded","credit_balance_exhausted","insufficient_quota"].includes(rejected?.error?.code);
  }
  throw Error("PROVIDER");
 }
 failure="PROVIDER_BODY";
 const data=await boundedJson(response,abort.signal,internal?17*1024*1024:9*1024*1024);
 failure="OUTPUT_VALIDATION";
 if(!Array.isArray(data.data)||data.data.length!==1)throw Error("OUTPUT");
 const b64=data.data[0]?.b64_json;
 if(typeof b64!=="string"||b64.length>(internal?16:8)*1024*1024||!/^iVBORw0KGgo[A-Za-z0-9+/]*={0,2}$/.test(b64))throw Error("PNG");
 const header=atob(b64.slice(0,32)),view=new DataView(Uint8Array.from(header,c=>c.charCodeAt(0)).buffer);
 const [w,h]=sizes[p.format].split("x").map(Number);
 if(view.getUint32(16)!==w||view.getUint32(20)!==h)throw Error("DIMENSIONS");
 failure="USAGE_VALIDATION";
 usd=illustrationCost(data.usage);usage=data.usage;
 failure="PROVIDER_RECEIPT";
 if(!providerId)throw Error("RECEIPT");
 outputHash=await hash(salt,"image-output:"+b64);image=b64;state="SETTLED";
 }catch{
  image=null;state="UNKNOWN";
  if(abort.signal.aborted)failure="TIMEOUT";
  if(failure==="PROVIDER_HTTP"&&providerStatus===401&&/^req_[A-Za-z0-9_-]+$/.test(providerId||""))state="AUTH_REJECTED";
  if(failure==="PROVIDER_HTTP"&&providerLimitRejected&&!abort.signal.aborted)state="PROVIDER_LIMIT_REJECTED";
  // Only fixed categories and HTTP status; no prompt, credentials or provider body.
  console.warn("ASK_ALPHA_ILLUSTRATION_FAILURE",failure,providerStatus);
 }finally{clearTimeout(timer);}
 try{
 const result=await client.rpc("alpha_ask_illustration_settle",{p_receipt_id:receipt.receipt_id,p_state:state,p_actual_usd:usd,p_provider_id:providerId,p_output_hash:outputHash,p_input_tokens:usage?.input_tokens??null,p_output_tokens:usage?.output_tokens??null});
 if(result.error||result.data!==true)return out(origin,{error:"ILLUSTRATION_RECEIPT_UNVERIFIED"},503);
 }catch{return out(origin,{error:"ILLUSTRATION_RECEIPT_UNVERIFIED"},503);}
 if(state==="AUTH_REJECTED")return out(origin,{error:"ILLUSTRATION_AUTH_REJECTED",receipt_id:receipt.receipt_id},503);
 if(state==="PROVIDER_LIMIT_REJECTED")return out(origin,{error:"ILLUSTRATION_PROVIDER_LIMIT",receipt_id:receipt.receipt_id},429);
 if(state!=="SETTLED")return out(origin,{error:"ILLUSTRATION_RECONCILIATION_REQUIRED",receipt_id:receipt.receipt_id},503);
 return out(origin,{status:"ILLUSTRATED",receipt_id:receipt.receipt_id,model,...(internal?{quality,requesting_agent:internal.agent,actual_cost_usd:usd,provider_request_id:providerId,release:"HELD",delivery:"NOT_SENT",visual_qa:"HUMAN_REVIEW_PENDING",academy_reference_id:selectAcademyReference(p.subject)?.referenceId??null,academy_source_commit:academySourceCommit,academy_reference_images_sent:false}:{}),image_base64:image,media_type:"image/png",width:Number(sizes[p.format].split("x")[0]),height:Number(sizes[p.format].split("x")[1])},200);
}
