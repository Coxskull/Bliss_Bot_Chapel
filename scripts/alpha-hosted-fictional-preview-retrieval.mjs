// Explicit operator-authorized one-shot retrieval of a synthetic fixture only.
// No public endpoint, customer DB writes, output persistence, provider spending or delivery.
import {createHash,createHmac} from "node:crypto";
const body="{\"handoffId\":\"cafe3000-0000-4000-8000-000000000001\",\"placementId\":\"cafe3000-0000-4000-8000-000000000002\",\"campaignId\":\"cafe3000-0000-4000-8000-000000000003\",\"creatorId\":\"cafe3000-0000-4000-8000-000000000004\",\"slotId\":\"cafe3000-0000-4000-8000-000000000005\",\"candidateId\":\"cafe3000-0000-4000-8000-000000000006\",\"reviewId\":\"cafe3000-0000-4000-8000-000000000007\",\"advertiserApprovalId\":\"cafe3000-0000-4000-8000-000000000008\",\"alphaQaApprovalId\":\"cafe3000-0000-4000-8000-000000000009\",\"inventoryFitId\":\"cafe3000-0000-4000-8000-000000000010\",\"quoteVersionId\":\"cafe3000-0000-4000-8000-000000000011\",\"quoteLineId\":\"cafe3000-0000-4000-8000-000000000012\",\"agreementEvidenceId\":\"cafe3000-0000-4000-8000-000000000013\",\"imageSha256\":\"e69276ac3d961f7c662ca5d52a855606c022fb1a1f672e311cd8b3c48bd82658\",\"handoffSha256\":\"23a4897e94954539db9c59fe5ac6dcf2a57f30a7302da01194422f8fd7588e41\",\"agreementEvidenceSha256\":\"1a94041c7f5758d08b6c56f9c15c13f365ae4af224f79fb511723a104ae9b8bc\",\"schema\":\"alpha-creator-fulfillment-preparation/v1\",\"status\":\"PREPARATION_ONLY\",\"delivery\":\"NOT_SENT\",\"fundingVerified\":false,\"bookingAuthorized\":false,\"paymentAuthorized\":false,\"deliveryAuthorized\":false,\"factoryDispatchAuthorized\":false,\"slotType\":\"PERIMETER_OVERLAY\",\"startSecond\":0,\"durationSeconds\":2,\"imageWidth\":960,\"imageHeight\":270}";
const sha=b=>createHash("sha256").update(b).digest("hex");
const manifestSha="a00be413c73167b98a801922b2020350a0cc885fdb74e362a202ab048df3b4f5";
const spec="40862f4c2afabeb0c00218e479fe21982fdffe8572e241f3d7dd933aa4754238";
const preview="cac4bba8da33e7dba83538de5334fadecea568e46adb7562483d0a2ff832997a";
const max=16*1024*1024;
async function main(){
 if(sha(body)!==manifestSha)throw Error("FIXTURE_HASH_MISMATCH");
 if(process.argv.length!==3)throw Error("EXPLICIT_MODE_REQUIRED");
 if(process.argv[2]==="--verify-fixture"){console.log("FICTIONAL_PREVIEW_FIXTURE_HASH_PASS");return;}
 if(process.argv[2]!=="--retrieve-approved-fixture"||
  process.env.BLISS_FICTIONAL_PREVIEW_RETRIEVAL!=="YES"||
  process.env.RAILWAY_PROJECT_ID!=="fb33c1b7-03fb-42c8-89b1-081951a738fd"||
  process.env.RAILWAY_ENVIRONMENT_ID!=="b67a9836-36bf-4083-93f7-00c867b13f39"||
  process.env.RAILWAY_SERVICE_ID!=="8b22ff53-ccf5-4341-a473-ff146ca497f1")throw Error("SCOPE_DENIED");
 const key=process.env.BLISS_FACTORY_CREATIVE_INTAKE_HMAC_KEY;
 if(typeof key!=="string"||!/^[a-f0-9]{64}$/.test(key))throw Error("KEY_UNAVAILABLE");
 const timestamp=String(Math.floor(Date.now()/1000));
 const signature=createHmac("sha256",Buffer.from(key,"hex"))
  .update("alpha-bliss-private-video-read-v1\n"+timestamp+"\n"+spec+"\n"+preview+"\n").update(body).digest("hex");
 const r=await fetch("https://alpha-hf-factory-engine-staging.up.railway.app/internal/bliss/held-creative-jobs/private-video",{
  method:"POST",redirect:"error",cache:"no-store",signal:AbortSignal.timeout(20000),body,
  headers:{"Content-Type":"application/json","X-Alpha-Timestamp":timestamp,"X-Alpha-Signature":signature,
   "X-Alpha-Spec-Sha256":spec,"X-Alpha-Preview-Sha256":preview}
 });
 const declared=r.headers.get("content-length"),len=Number(declared);
 if(r.status!==200||r.headers.get("content-type")!=="video/mp4"||
    !declared||!Number.isSafeInteger(len)||len<12||len>max||
    r.headers.get("x-alpha-preview-sha256")!==preview||!r.body){
  await r.body?.cancel();throw Error("RETRIEVAL_REFUSED");
 }
 const reader=r.body.getReader(),hash=createHash("sha256");
 let size=0,prefix=Buffer.alloc(0);
 try{
  for(;;){
   const {value,done}=await reader.read();if(done)break;
   size+=value.byteLength;if(size>len||size>max)throw Error("SIZE_LIMIT");
   if(prefix.length<12)prefix=Buffer.concat([prefix,Buffer.from(value.subarray(0,12-prefix.length))]);
   hash.update(value);
  }
 }finally{await reader.cancel().catch(()=>{});reader.releaseLock();}
 if(size!==len||prefix.subarray(4,8).toString("ascii")!=="ftyp"||hash.digest("hex")!==preview)throw Error("VIDEO_HASH_MISMATCH");
 console.log(JSON.stringify({marker:"BLISS_FICTIONAL_PREVIEW_RETRIEVED",manifestSha256:manifestSha,specSha256:spec,previewSha256:preview,bytes:size,release:"HELD",delivery:"NOT_SENT",visualQa:"HUMAN_REVIEW_PENDING"}));
}
main().catch(()=>{console.error("BLISS_FICTIONAL_PREVIEW_RETRIEVAL_REFUSED");process.exitCode=2;});
