import assert from "node:assert/strict";
import test from "node:test";
import {readFileSync} from "node:fs";
import {
  validateAskAlpha, calculateLunaUsd, readBoundedProviderJson,
  handleAskAlpha, askAlphaConfiguration
} from "../supabase/functions/alpha-public-intake/ask-alpha.mjs";

// No production HTTP, no real API key, no customer data and no database writes.
// The real handler is exercised with synthetic request, RPC and provider mocks.
const validId = n => "00000000-0000-4000-8000-" + String(n).padStart(12, "0");
const consented = () => ({
  action: "ask_alpha", audience: "general",
  notice_version: "AGM-ASK-ALPHA-AI-2026-11-08",
  ai_processing_consent: true, marketing_opt_in: false,
  session_id: validId(1), request_key: validId(2),
  message: "What planning services does ALPHA offer?"
});
const liveDisabled = () => ({
  ALPHA_ASK_ALPHA_ENABLED: "false",
  OPENAI_API_KEY: "synthetic-local-key",
  ALPHA_ASK_ALPHA_HASH_SECRET: "synthetic-only-salt-".repeat(4),
  ALPHA_ASK_ALPHA_OPENAI_PROJECT_ID: "proj_example",
  ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID: "org-example"
});
const enabled = () => ({ ...liveDisabled(), ALPHA_ASK_ALPHA_ENABLED: "true",
  ALPHA_ASK_ALPHA_INGRESS_VERIFIED: "CF_IP_OVERWRITE_PROBE_PASS_V1" });
const environment = vars => key => vars[key] ?? null;
const request = (ip = "203.0.113.7") => new Request(
  "https://example.invalid/functions/v1/alpha-public-intake",
  { headers: ip === null ? {} : {"cf-connecting-ip":ip} }
);
const out = (_origin, body, status=200) => ({status,body});
const receipt = validId(15);
const makeClient = (mode="ok") => {
  const calls=[];
  const rpc=async (name, params) => {
    calls.push({name,params});
    if(name==="alpha_ask_alpha_reserve") {
      if(mode==="busy") return {error:{code:"P0001",message:"ASK_ALPHA_SESSION_BUSY"}};
      if(mode==="ipBusy") return {error:{code:"P0001",message:"ASK_ALPHA_IP_BUSY"}};
      if(mode==="capacityBusy") return {error:{code:"P0001",message:"ASK_ALPHA_CAPACITY_BUSY"}};
      if(mode==="replay") return {data:[{receipt_id:receipt,state:"RESERVED",is_replay:true}]};
      return {data:[{receipt_id:receipt,state:"RESERVED",is_replay:false}]};
    }
    if(name==="alpha_ask_alpha_settle") {
      if(mode==="settleFailure") return {error:{code:"PGRST500"}};
      return {data:true};
    }
    throw Error("unexpected RPC: "+name);
  };
  return {rpc,calls};
};
const response = (overrides={}) => {
  const data={
    id:"resp_synthetic_success", status:"completed", model:"gpt-6-luna",
    service_tier:"default",
    output:[{type:"message",content:[{type:"output_text",text:
      "ALPHA accepts planning inquiries; no purchase or booking is created."}]}],
    usage:{input_tokens:100,output_tokens:120,
      input_tokens_details:{cached_tokens:0,cache_write_tokens:0}},
    ...overrides
  };
  return new Response(JSON.stringify(data),{
    status:200,headers:{"content-type":"application/json"}
  });
};
const context=(client,providerFetch,vars=enabled(),ip="203.0.113.7",payload=consented())=>({
  client,providerFetch,env:environment(vars),
  origin:"https://alphacreativecontent.com",req:request(ip),out,payload
});

test("Ask Alpha model, notice and removed public caps match the approved policy",()=>{
  assert.equal(askAlphaConfiguration.model,"gpt-6-luna");
  assert.equal(askAlphaConfiguration.notice,"AGM-ASK-ALPHA-AI-2026-11-08");
  assert.equal(askAlphaConfiguration.reservedUsd,0.01);
  assert.equal(askAlphaConfiguration.dailyUsd,null);
  assert.equal(askAlphaConfiguration.monthlyUsd,null);
  assert.equal(askAlphaConfiguration.policy,"AGM-ASK-ALPHA-PUBLIC-001");
  assert.equal(validateAskAlpha(consented()),null);
  assert.equal(calculateLunaUsd({input_tokens:100,output_tokens:120,
    input_tokens_details:{cached_tokens:0,cache_write_tokens:0}}),0.00007);
  assert.equal(calculateLunaUsd({input_tokens:100,output_tokens:0,
    input_tokens_details:{cached_tokens:20,cache_write_tokens:10}}),0.0000097);
  assert.throws(()=>calculateLunaUsd({input_tokens:100,output_tokens:401}),
    /PROVIDER_USAGE_UNVERIFIED/);
});

test("consent and personal-information denials happen before metering and providers",async()=>{
  const invalid=[
    [{ai_processing_consent:false},"CONSENT_REQUIRED",403],
    [{notice_version:"LEGACY"},"CONSENT_REQUIRED",403],
    [{request_key:"not-a-uuid"},"INVALID_SESSION",422],
    [{audience:"staff_admin"},"INVALID_AUDIENCE",422],
    [{message:"My password: 123abc"},"PERSONAL_DATA_NOT_ACCEPTED",422],
    [{message:"Contact me at person@example.com"},"PERSONAL_DATA_NOT_ACCEPTED",422],
    [{history:[{role:"user",content:"My OTP: 223344"}]},"PERSONAL_DATA_NOT_ACCEPTED",422],
    [{marketing_opt_in:"yes"},"INVALID_MARKETING_CONSENT",422],
    [{message:"x".repeat(401)},"INVALID_MESSAGE",422]
  ];
  for(const [change,error,status] of invalid) {
    const client=makeClient();
    let providerCalls=0;
    const providerFetch=async()=>{providerCalls++;throw Error("unexpected provider call")};
    const actual=await handleAskAlpha(context(client,providerFetch,enabled(),
      "203.0.113.7",{...consented(),...change}));
    assert.equal(actual.status,status,error);
    assert.equal(actual.body.error,error);
    assert.equal(providerCalls,0,error);
    assert.equal(client.calls.length,0,error);
  }
});

test("disabled, unverified ingress, unconfigured or untrusted IP request fails without a paid call",async()=>{
  const cases=[
    [liveDisabled(),"203.0.113.7","AI_NOT_ENABLED"],
    [ {...enabled(), OPENAI_API_KEY:""},"203.0.113.7","AI_SERVICE_NOT_CONFIGURED"],
    [ {...enabled(), ALPHA_ASK_ALPHA_HASH_SECRET:"too-short"},"203.0.113.7","AI_SERVICE_NOT_CONFIGURED"],
    [ {...enabled(),ALPHA_ASK_ALPHA_INGRESS_VERIFIED:""},"203.0.113.7","RATE_LIMIT_INGRESS_NOT_VERIFIED"],
    [ {...enabled(),ALPHA_ASK_ALPHA_INGRESS_VERIFIED:"UNVERIFIED"},"203.0.113.7","RATE_LIMIT_INGRESS_NOT_VERIFIED"],
    [enabled(),null,"RATE_LIMIT_IDENTITY_UNAVAILABLE"],
    [enabled(),"malformed-client-supplied-ip","RATE_LIMIT_IDENTITY_UNAVAILABLE"]
  ];
  for(const [vars,ip,error] of cases) {
    const client=makeClient();let paidCalls=0;
    const actual=await handleAskAlpha(context(client,async()=>{
      paidCalls++;throw Error("paid provider invoked unexpectedly");
    },vars,ip));
    assert.equal(actual.status,503,error);
    assert.equal(actual.body.error,error);
    assert.equal(client.calls.length,0,error);
    assert.equal(paidCalls,0,error);
  }
});

test("valid synthetic request reserves budget, settles exact usage, returns receipt (no marketing)",async()=>{
  const client=makeClient();let paidCalls=0;
  const actual=await handleAskAlpha(context(client,async(_url,opts)=>{
    paidCalls++;
    assert.equal(_url,"https://api.openai.com/v1/responses");
    assert.equal(opts.method,"POST");
    assert.equal(opts.redirect,"error");
    assert.equal(opts.headers["Idempotency-Key"],validId(2));
    assert.equal(opts.headers["OpenAI-Project"],"proj_example");
    assert.equal(opts.headers["OpenAI-Organization"],"org-example");
    const posted=JSON.parse(opts.body);
    assert.equal(posted.model,"gpt-6-luna");
    assert.equal(posted.store,false);
    assert.deepEqual(posted.tools,[]);
    assert.equal(posted.max_output_tokens,400);
    assert.equal(posted.reasoning.effort,"none");
    assert.equal(posted.input.at(-1).content,consented().message);
    return response();
  }));
  assert.equal(actual.status,200);
  assert.equal(actual.body.status,"ANSWERED");
  assert.equal(actual.body.receipt_id,receipt);
  assert.equal(actual.body.marketing_opt_in,false);
  assert.equal(actual.body.support_case_created,false);
  assert.match(actual.body.answer,/planning inquiries/);
  assert.equal(paidCalls,1);
  assert.deepEqual(client.calls.map(c=>c.name),
    ["alpha_ask_alpha_reserve","alpha_ask_alpha_settle"]);
  assert.equal(client.calls[0].params.p_marketing_opt_in,false);
  assert.equal(client.calls[1].params.p_state,"SETTLED");
  assert.equal(client.calls[1].params.p_actual_usd,0.00007);
  assert.match(client.calls[1].params.p_output_hash,/^[0-9a-f]{64}$/);
  assert.doesNotMatch(JSON.stringify(client.calls),/synthetic-local-key/);
});

test("in-flight backpressure and duplicate reservation never call the provider",async()=>{
  for(const [mode,error,status] of [
    ["busy","AI_REQUEST_IN_PROGRESS",429],
    ["ipBusy","AI_REQUEST_IN_PROGRESS",429],
    ["capacityBusy","AI_PROVIDER_BUSY",503],
    ["replay","REQUEST_ALREADY_RESERVED",409]
  ]) {
    const client=makeClient(mode);let count=0;
    const actual=await handleAskAlpha(context(client,async()=>{count++;return response()}));
    assert.equal(actual.status,status,mode);
    assert.equal(actual.body.error,error,mode);
    if(mode==="ipBusy") assert.equal(actual.body.retry_after_seconds,2);
    if(mode==="capacityBusy") {
      assert.equal(actual.body.retry_after_seconds,5);
      assert.equal(actual.body.provider_request_sent,false);
    }
    assert.equal(count,0,mode);
    assert.deepEqual(client.calls.map(c=>c.name),["alpha_ask_alpha_reserve"]);
  }
});

test("explanations use country-native pricing, creator and placement facts",async()=>{
  const published=readFileSync(new URL("../frontend/public/services.html",import.meta.url),"utf8");
  assert.match(published,/data-pricing-policy="country-native-custom"/);
  const client=makeClient();
  const result=await handleAskAlpha(context(client,async(_url,options)=>{
    const request=JSON.parse(options.body);
    assert.doesNotMatch(request.instructions,/\$149|149 USD/);
    assert.match(request.instructions,/country, market evidence, preferred currency, customer budget, objectives and scope/);
    assert.match(request.instructions,/Missing evidence requires more information, not an invented price/);
    assert.match(request.instructions,/There is no universal price, minimum, fixed tier or automatic currency conversion/);
    assert.match(request.instructions,/Creator review is manual/);
    assert.match(request.instructions,/two bottom panels; two top plus two bottom/);
    assert.match(request.instructions,/Catalog facts and human-reviewed written terms are authoritative/);
    return response();
  }));
  assert.equal(result.status,200);
});

test("unpublished model prices never become verified explanatory replies",async()=>{
  for(const answer of ["Starter costs $149.","Starter costs $150.","Creator earnings are 200 USD.","The price is €149.","Costs RON 100.","Costs 200 COP.","Costs ₹100.","Costs 100 EUR."]){
    const client=makeClient();
    const result=await handleAskAlpha(context(client,async()=>response({output:[{type:"message",content:[{type:"output_text",text:answer}]}]})));
    assert.equal(result.status,503);
    assert.equal(result.body.answer,undefined);
    assert.equal(result.body.error,"AI_ANSWER_WITHHELD");
    assert.equal(result.body.receipt_id,receipt);
    assert.equal(client.calls[1].params.p_state,"SETTLED");
    assert.equal(client.calls[1].params.p_actual_usd,0.00007);
    assert.equal(client.calls[1].params.p_input_tokens,100);
    assert.equal(client.calls[1].params.p_output_tokens,120);
    assert.match(client.calls[1].params.p_output_hash,/^[0-9a-f]{64}$/);
  }
});

test("provider overload returns bounded upstream retry advice without automatic redispatch",async()=>{
  for(const [status,id,state] of [[429,"req_busy_fixture","SETTLED"],[429,null,"UNKNOWN"],[429,"invalid id","UNKNOWN"],[503,"req_busy_fixture","UNKNOWN"]]){
    const client=makeClient();let calls=0;
    const result=await handleAskAlpha(context(client,async()=>{
      calls++;return new Response("synthetic busy",{status,headers:{"retry-after":"2",...(id===null?{}:{"x-request-id":id})}});
    }));
    assert.equal(result.status,503);
    assert.equal(result.body.error,"AI_PROVIDER_BUSY");
    assert.equal(result.body.retry_after_seconds,2);
    assert.equal(client.calls[1].params.p_state,state);
    assert.equal(client.calls[1].params.p_actual_usd,state==="SETTLED"?0:null);
    assert.equal(client.calls[1].params.p_provider_request_id,state==="SETTLED"?id:null);
    assert.equal(client.calls[1].params.p_input_tokens,state==="SETTLED"?0:null);
    assert.equal(client.calls[1].params.p_output_tokens,state==="SETTLED"?0:null);
    if(state==="SETTLED") assert.equal(result.body.provider_request_sent,true);
    assert.equal(calls,1);
  }
});

test("verified usage settles even when output structure or safety checks withhold the answer",async()=>{
  for(const output of [
    [],
    [{type:"function_call",name:"unapproved"}],
    [{type:"message",content:[{type:"refusal",refusal:"No"}]}],
    [{type:"message",content:[{type:"output_text",text:"Visit https://example.invalid"}]}],
    [{type:"message",content:[{type:"output_text",text:"Reply to person@example.com"}]}]
  ]) {
    const client=makeClient();
    const result=await handleAskAlpha(context(client,async()=>response({output})));
    assert.equal(result.body.error,"AI_ANSWER_WITHHELD");
    assert.equal(result.body.answer,undefined);
    assert.equal(client.calls[1].params.p_state,"SETTLED");
    assert.equal(client.calls[1].params.p_actual_usd,0.00007);
    assert.equal(client.calls[1].params.p_provider_request_id,"resp_synthetic_success");
    assert.match(client.calls[1].params.p_output_hash,/^[0-9a-f]{64}$/);
  }
  const client=makeClient("settleFailure");
  const result=await handleAskAlpha(context(client,async()=>response({output:[]})));
  assert.equal(result.body.error,"AI_RECEIPT_NOT_COMMITTED");
});

test("provider failure or unverified output settles UNKNOWN and never exposes answer",async()=>{
  for(const kind of ["http-failure","bad-model","invalid-usage","missing-id","bad-tier"]) {
    const client=makeClient();let providerCalls=0;
    const providerFetch=async()=>{
      providerCalls++;
      if(kind==="http-failure") return new Response("",{status:401});
      if(kind==="bad-model") return response({model:"unapproved-model"});
      if(kind==="missing-id") return response({id:null});
      if(kind==="bad-tier") return response({service_tier:"unapproved"});
      return response({usage:{input_tokens:100,output_tokens:401}});
    };
    const actual=await handleAskAlpha(context(client,providerFetch));
    assert.equal(actual.status,503,kind);
    assert.equal(actual.body.error,"AI_UNAVAILABLE_RECONCILIATION_REQUIRED",kind);
    assert.equal(actual.body.answer,undefined,kind);
    assert.equal(client.calls[1].params.p_state,"UNKNOWN",kind);
    assert.equal(client.calls[1].params.p_actual_usd,null,kind);
    assert.equal(providerCalls,1,kind);
  }
});

test("receipt settlement failure cannot be misreported as successful chat",async()=>{
  const client=makeClient("settleFailure");
  const actual=await handleAskAlpha(context(client,async()=>response()));
  assert.equal(actual.status,503);
  assert.equal(actual.body.error,"AI_RECEIPT_NOT_COMMITTED");
  assert.equal(actual.body.answer,undefined);
  assert.deepEqual(client.calls.map(x=>x.name),
    ["alpha_ask_alpha_reserve","alpha_ask_alpha_settle"]);
});

test("provider body is capped independently from Content-Length",async()=>{
  await assert.rejects(()=>readBoundedProviderJson(
    new Response("x".repeat(30001))),/PROVIDER_RESPONSE_TOO_LARGE/);
  await assert.rejects(()=>readBoundedProviderJson(
    new Response("{}",{headers:{"content-length":"30001"}})),/PROVIDER_RESPONSE_TOO_LARGE/);
});

test("header-only provider stream hits body deadline and settles UNKNOWN",async()=>{
  const client=makeClient();let paidCalls=0,bodyAborted=false;
  const providerFetch=async (_url,opts)=>{
    paidCalls++;
    const stream=new ReadableStream({
      start(controller){
        opts.signal.addEventListener("abort",()=>{
          bodyAborted=true;
          controller.error(Error("synthetic stalled body aborted"));
        },{once:true});
      }
    });
    return new Response(stream,{status:200});
  };
  const actual=await handleAskAlpha({
    ...context(client,providerFetch),providerTimeoutMs:25
  });
  assert.equal(paidCalls,1);
  assert.equal(bodyAborted,true);
  assert.equal(actual.status,503);
  assert.equal(actual.body.error,"AI_UNAVAILABLE_RECONCILIATION_REQUIRED");
  assert.equal(actual.body.answer,undefined);
  assert.deepEqual(client.calls.map(c=>c.name),[
    "alpha_ask_alpha_reserve","alpha_ask_alpha_settle"
  ]);
  assert.equal(client.calls[1].params.p_state,"UNKNOWN");
  assert.equal(client.calls[1].params.p_actual_usd,null);
});

test("old-policy rollout holds remain truthful before the reviewed migration is deployed",async()=>{
 for(const message of ["ASK_ALPHA_METERING_NOT_VERIFIED","ASK_ALPHA_UNRECONCILED_USAGE"]){
  let calls=0;
  const client={rpc:async(name)=>{assert.equal(name,"alpha_ask_alpha_reserve");return {error:{code:"P0001",message}};}};
  const result=await handleAskAlpha(context(client,async()=>{calls++;throw Error("unexpected provider")}));
  assert.equal(result.status,503);
  assert.equal(result.body.error,"AI_TEMPORARILY_UNAVAILABLE");
  assert.match(result.body.fallback,/No AI request was sent/);
  assert.equal(calls,0);
  assert.equal(result.body.answer,undefined);
 }
});

import {handleIllustration,illustrationCost,illustrationNotice,illustrationReadiness,buildIllustrationPrompt} from "../supabase/functions/alpha-public-intake/ask-alpha-illustration.mjs";
const imagePayload={action:"ask_alpha_illustration",notice_version:illustrationNotice,image_processing_consent:true,session_id:validId(1),request_key:validId(2),subject:"Fictional coffee product illustration",style:"Professional commercial",format:"Square"};
const imageEnv={...enabled(),ALPHA_ASK_ALPHA_IMAGE_ENABLED:"true",ALPHA_ASK_ALPHA_IMAGE_BUDGET_APPROVAL:"IMAGE_PILOT_V1",ALPHA_ASK_ALPHA_IMAGE_API_KEY:"synthetic-image-key",ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID:"proj_example"};
test("illustration cost and shared project and independent consent gates",async()=>{
  assert.equal(illustrationCost({input_tokens:20,input_tokens_details:{text_tokens:20,image_tokens:0},output_tokens:200}),.0061);
  assert.equal(illustrationCost({input_tokens:20,input_tokens_details:{text_tokens:20,image_tokens:0},output_tokens:100000}),3.0001);
  let called=0;const denied=async()=>{called++;throw Error("Unexpected network");};
  const ctx={...context({rpc:denied},denied,imageEnv),payload:imagePayload};
  assert.equal((await handleIllustration({...ctx,payload:{...imagePayload,image_processing_consent:false}})).status,403);
  assert.equal((await handleIllustration({...ctx,env:environment({...imageEnv,ALPHA_ASK_ALPHA_IMAGE_ENABLED:"false"})})).status,503);
  assert.equal((await handleIllustration({...ctx,env:environment({...imageEnv,ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID:"proj_unapproved_example"})})).status,503);
  assert.equal(called,0);
});
test("illustration reservation precedes dispatch and failed provider retains UNKNOWN",async()=>{
  const calls=[];const client={rpc:async(name,params)=>{calls.push({name,params});return name.endsWith("_reserve")?{data:[{receipt_id:receipt,state:"RESERVED",is_replay:false}]}:{data:true};}};
  const result=await handleIllustration({...context(client,async(url,init)=>{
    assert.equal(calls[0].name,"alpha_ask_illustration_reserve");assert.equal(url,"https://api.openai.com/v1/images/generations");
    assert.equal(init.headers["OpenAI-Project"],"proj_example");assert.equal(JSON.parse(init.body).n,1);
    return new Response("synthetic failure",{status:503,headers:{"x-request-id":"req_synthetic_failure"}});
  },imageEnv),payload:imagePayload});
  assert.equal(result.status,503);assert.equal(calls[1].name,"alpha_ask_illustration_settle");assert.equal(calls[1].params.p_state,"UNKNOWN");
  assert.equal(result.body.image_base64,undefined);
});

test("illustration success returns exact PNG only after the usage receipt commits",async()=>{
  const {deflateSync,crc32}=await import("node:zlib");
  function chunk(type,data){
    const tag=Buffer.from(type),size=Buffer.alloc(4),crc=Buffer.alloc(4);
    size.writeUInt32BE(data.length);crc.writeUInt32BE(crc32(Buffer.concat([tag,data])));
    return Buffer.concat([size,tag,data,crc]);
  }
  const header=Buffer.alloc(13);header.writeUInt32BE(1024,0);header.writeUInt32BE(1024,4);header[8]=8;header[9]=2;
  const png=Buffer.concat([Buffer.from("89504e470d0a1a0a","hex"),chunk("IHDR",header),chunk("IDAT",deflateSync(Buffer.alloc((1024*3+1)*1024))),chunk("IEND",Buffer.alloc(0))]).toString("base64");
  const provider=async()=>new Response(JSON.stringify({data:[{b64_json:png}],usage:{input_tokens:20,input_tokens_details:{text_tokens:20,image_tokens:0},output_tokens:200}}),{status:200,headers:{"x-request-id":"req_synthetic_image"}});
  const calls=[];
  const client={rpc:async(name,params)=>{calls.push({name,params});return name.endsWith("_reserve")?{data:[{receipt_id:receipt,state:"RESERVED",is_replay:false}]}:{data:true};}};
  const result=await handleIllustration({...context(client,provider,imageEnv),payload:imagePayload});
  assert.equal(result.status,200);assert.equal(result.body.status,"ILLUSTRATED");assert.equal(result.body.image_base64,png);
  assert.equal(calls[1].params.p_state,"SETTLED");assert.equal(calls[1].params.p_actual_usd,.0061);assert.equal(calls[1].params.p_output_hash.length,64);
  const held={rpc:async(name)=>name.endsWith("_reserve")?{data:[{receipt_id:receipt,state:"RESERVED",is_replay:false}]}:{error:{code:"PGRST500"}}};
  const failed=await handleIllustration({...context(held,provider,imageEnv),payload:imagePayload});
  assert.equal(failed.status,503);assert.equal(failed.body.image_base64,undefined);
});

test("illustration readiness is read-only and uses the exact generation gates",()=>{
  assert.equal(illustrationReadiness(request(),environment(imageEnv)),null);
  assert.equal(illustrationReadiness(request(),environment({...imageEnv,ALPHA_ASK_ALPHA_IMAGE_ENABLED:"false"})),"ILLUSTRATION_NOT_ENABLED");
  assert.equal(illustrationReadiness(request(),environment({...imageEnv,ALPHA_ASK_ALPHA_IMAGE_PROJECT_ID:"proj_unapproved_example"})),"ILLUSTRATION_NOT_CONFIGURED");
  assert.equal(illustrationReadiness(request(null),environment(imageEnv)),"ILLUSTRATION_INGRESS_UNVERIFIED");
});

test("an unreconciled illustration receipt stops provider dispatch with an actionable status",async()=>{
  let calls=0;
  const client={rpc:async(name)=>{assert.equal(name,"alpha_ask_illustration_reserve");return {error:{message:"UNRECONCILED_IMAGE_USAGE",code:"P0001"}};}};
  const result=await handleIllustration({...context(client,async()=>{calls++;throw Error("unexpected dispatch")},imageEnv),payload:imagePayload});
  assert.equal(result.status,503);
  assert.equal(result.body.error,"ILLUSTRATION_RECONCILIATION_REQUIRED");
  assert.equal(calls,0);
});

test("definite provider HTTP 401 preserves the request ID without a fabricated image or cost",async()=>{
  const calls=[];const client={rpc:async(name,params)=>{calls.push({name,params});return name.endsWith("_reserve")?{data:[{receipt_id:receipt,state:"RESERVED",is_replay:false}]}:{data:true};}};
  const result=await handleIllustration({...context(client,async()=>new Response("synthetic authentication failure",{status:401,headers:{"x-request-id":"req_synthetic_rejection"}}),imageEnv),payload:imagePayload});
  assert.equal(result.status,503);
  assert.equal(result.body.error,"ILLUSTRATION_AUTH_REJECTED");
  assert.equal(calls[1].params.p_state,"AUTH_REJECTED");
  assert.equal(calls[1].params.p_provider_id,"req_synthetic_rejection");
  assert.equal(calls[1].params.p_actual_usd,null);
  assert.equal(calls[1].params.p_output_hash,null);
  assert.equal(result.body.image_base64,undefined);
});

test("ALPHA broadcast context disambiguates stream and applies 2/4/6 placement concepts",()=>{
 const p={...imagePayload,subject:"create an ad of coffee shop that place in a stream",format:"Stream advertising placement"};
 assert.match(buildIllustrationPrompt(p),/ONLINE VIDEO BROADCAST/);
 assert.match(buildIllustrationPrompt(p),/not a river or creek/);
 assert.match(buildIllustrationPrompt({...p,subject:"coffee shop in a 2-space livestream"}),/Two equal bottom/);
 assert.match(buildIllustrationPrompt({...p,subject:"coffee shop in a 4-space livestream"}),/Four ad rectangles/);
 assert.match(buildIllustrationPrompt({...p,subject:"coffee shop in a 6-space livestream"}),/full-height left and right side panels/);
 assert.match(buildIllustrationPrompt(p),/conceptual preview/);
 assert.doesNotMatch(buildIllustrationPrompt({...p,format:"Square",subject:"coffee shop beside a river"}),/ONLINE VIDEO BROADCAST/);
});

test("provider spend-limit response preserves request ID without reporting success",async()=>{
 const calls=[];const client={rpc:async(name,params)=>{calls.push({name,params});return name.endsWith("_reserve")?{data:[{receipt_id:receipt,state:"RESERVED",is_replay:false}]}:{data:true};}};
 const result=await handleIllustration({...context(client,async()=>new Response(JSON.stringify({error:{code:"project_spend_limit_exceeded"}}),{status:429,headers:{"x-request-id":"req_spend_limit_fixture"}}),imageEnv),payload:imagePayload});
 assert.equal(result.status,429);
 assert.equal(result.body.error,"ILLUSTRATION_PROVIDER_LIMIT");
 assert.equal(result.body.image_base64,undefined);
 assert.equal(calls[1].params.p_state,"PROVIDER_LIMIT_REJECTED");
 assert.equal(calls[1].params.p_actual_usd,null);
 assert.equal(calls[1].params.p_provider_id,"req_spend_limit_fixture");
});

import {executeAgentIllustration} from "../supabase/functions/alpha-public-intake/agent-illustration.mjs";
import {createHmac} from "node:crypto";
test("signed agent requests use high quality on shared metered provider and refuse unsigned or replayed requests",async()=>{
 const secret="a".repeat(64),env=environment({...imageEnv,ALPHA_AGENT_ILLUSTRATION_ENABLED:"true",ALPHA_AGENT_ILLUSTRATION_HMAC_KEY:secret});
 const body=JSON.stringify({schema:"alpha.agent-illustration/v1",agent:"codex",tenant:"ALPHA_INTERNAL",purpose:"INTERNAL_SAMPLE",job_id:validId(42),subject:"Fictional coffee brand campaign artwork",style:"Professional commercial",format:"Square"});
 const ts=String(Math.floor(Date.now()/1000)),sig=createHmac("sha256",Buffer.from(secret,"hex")).update("alpha-agent-illustration-v1\n"+ts+"\n"+body).digest("hex");
 const req=(signature=sig,origin=false)=>new Request("https://example.invalid/?lane=agent-illustration",{method:"POST",headers:{"content-type":"application/json","x-alpha-timestamp":ts,"x-alpha-signature":signature,...(origin?{origin:"https://alphacreativecontent.com"}:{})},body});
 let calls=0,providers=0,settled=false;
 const client={rpc:async(name)=>{calls++;return name.endsWith("_reserve")?{data:[{receipt_id:receipt,state:"RESERVED",is_replay:settled}]}:{data:(settled=true)};}};
 const providerFetch=async(url,opts)=>{providers++;assert.equal(JSON.parse(opts.body).quality,"high");assert.match(JSON.parse(opts.body).prompt,/MANDATORY COMMERCIAL COPY RULE/);assert.match(JSON.parse(opts.body).prompt,/entirely text-free image/);assert.match(JSON.parse(opts.body).prompt,/never improvise a replacement/);assert.equal(JSON.parse(opts.body).model,"gpt-image-2.5-flare");return new Response("synthetic failure",{status:503,headers:{"x-request-id":"req_synthetic_agent"}});};
 assert.equal((await executeAgentIllustration({req:req("b".repeat(64)),client,out,env,providerFetch})).status,403);
 assert.equal((await executeAgentIllustration({req:req(sig,true),client,out,env,providerFetch})).status,403);
 assert.equal(calls,0);
 assert.equal((await executeAgentIllustration({req:req(),client,out,env,providerFetch})).status,503);
 assert.equal(providers,1);assert.equal(calls,2);
 assert.equal((await executeAgentIllustration({req:req(),client,out,env,providerFetch})).status,409);
 assert.equal(providers,1);
});

import {buildPremiumIllustrationPrompt} from "../supabase/functions/alpha-public-intake/ask-alpha-illustration.mjs";
test("premium copy control excludes invented slogans and leaves exact typography to compositor",()=>{
 const p={...imagePayload,subject:"Fictional restaurant with exact headline Wood-Fired Friday"};
 const prompt=buildPremiumIllustrationPrompt(p);
 assert.match(prompt,/Wood-Fired Friday/);assert.match(prompt,/Do not add slogans, taglines/);assert.match(prompt,/comparative or superiority claims/);assert.match(prompt,/leave its space blank for the ALPHA compositor/);
 assert.doesNotMatch(buildIllustrationPrompt(p),/MANDATORY COMMERCIAL COPY RULE/);
});

import {academyReferences,otherPrototypeImages,selectAcademyReference,academyPromptGuidance} from "../supabase/functions/alpha-public-intake/academy-reference-guidance.mjs";
test("owner-supplied Academy snapshot has exact active roster and restricted additional illustrations",()=>{
 assert.equal(academyReferences.length,50);assert.equal(otherPrototypeImages.length,14);
 assert.equal(new Set(academyReferences.map(r=>r.referenceId)).size,50);
 assert.equal(new Set([...academyReferences,...otherPrototypeImages].map(r=>r.gitBlobSha)).size,58);
 for(const r of academyReferences){assert.equal(r.scope,"INTERNAL_ACADEMY_QUALITY_REFERENCE");assert.equal(r.providerImageUse,false);assert.match(r.gitBlobSha,/^[a-f0-9]{40}$/);assert.ok(r.learn&&r.doNotCopy);}
 for(const r of otherPrototypeImages)assert.equal(r.providerImageUse,false);
});
test("premium illustration applies original craft notes for selected niche without transmitting image references or identities",()=>{
 for(const [subject,id] of [["Fictional pizza restaurant campaign","ACA-014-V1"],["Fictional luxury hotel campaign","ACA-018-V1"],["Original cosmetics advertisement","ACA-049-V1"],["Fictional used car showroom","ACA-005-V1"],["Original coffee brand campaign","ACA-044-V1"]])assert.equal(selectAcademyReference(subject)?.referenceId,id);
 const subject="Original pizza campaign",guide=academyPromptGuidance(subject);assert.match(guide,/hero food realism and warm lighting/);assert.doesNotMatch(guide,/assets\/alpha-prototypes|data:image|ACA-014-V1/);
 assert.equal(academyPromptGuidance("abstract geometric illustration"),"");
 const p={...imagePayload,subject};assert.match(buildPremiumIllustrationPrompt(p),/ALPHA ACADEMY CRAFT GUIDANCE/);assert.doesNotMatch(buildIllustrationPrompt(p),/ALPHA ACADEMY CRAFT GUIDANCE/);
});

test("primary industry stays distinct from creator audience and tourism context",()=>{
 for(const [subject,id] of [
 ["Industry: retail. Original products for a travel creator","ACA-036-V1"],
 ["Industry: hotel. Luxury property for tourism promotion","ACA-018-V1"],
 ["Industry: new-car. Original showroom and automotive lifestyle","ACA-004-V1"],
 ["Original retail advertisement suitable for travel and tourism creators","ACA-036-V1"],
 ["Luxury hotel and tourism promotion","ACA-018-V1"],
 ["Industry: pizza. Original restaurant food","ACA-014-V1"]
 ])assert.equal(selectAcademyReference(subject)?.referenceId,id);
 assert.equal(selectAcademyReference("Industry: unknown. Travel promotion"),null);
});

 test("premium product art does not inherit broadcast chrome from intended channel",()=>{
 const p={...imagePayload,format:"Landscape",subject:"Premium sparkling water product photography for an outdoor adventure livestream sponsorship. No text."};
 const prompt=buildPremiumIllustrationPrompt(p);
 assert.match(prompt,/standalone commercial product or service artwork/);
 assert.match(prompt,/Do not introduce a presenter, split-screen, broadcast interface/);
 assert.doesNotMatch(prompt,/a LIVE indicator/);
 const overlay=buildPremiumIllustrationPrompt({...p,format:"Stream advertising placement",subject:"Fictional livestream sponsorship mockup for sparkling water"});
 assert.match(overlay,/distinct creator and advertising regions/);
 assert.match(overlay,/Do not render live status badges, viewer counts/);
 assert.doesNotMatch(overlay,/a LIVE indicator/);
 });
