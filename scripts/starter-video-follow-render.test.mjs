import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// Starter video queued lifecycle: bounded status polling of the one authorized render, then checksum-verified
// private preview. It never sends a render request, retries a failure, releases or delivers anything.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const a=js.indexOf("        const followRender=async()=>{"),b=js.indexOf("        button(video,\"Follow render until ready\"",a);
assert.ok(a>0&&b>a);const source=js.slice(a,b);
assert.doesNotMatch(source,/render-dispatch|render-authorization|ADMIT_STARTER_VIDEO_SOURCE|fetch\(/);
const run=async(states,{change=-1}={})=>{
  const calls=[],ctx={videoManifest:{},videoManifestSha256:"m",notice:{textContent:""},previews:0,
    payload:action=>({action}),still:()=>true,setTimeout:(f)=>f(),
    call:async p=>{calls.push(p.action);const i=calls.length-1;if(i===change)ctx.videoManifestSha256="other";
      const state=states[Math.min(i,states.length-1)];return {json:async()=>({manifestSha256:"m",release:"HELD",delivery:"NOT_SENT",state})};}};
  ctx.previewMp4=async()=>{ctx.previews++;};
  vm.createContext(ctx);vm.runInContext(source.replace("const followRender","this.followRender=undefined;var followRender"),ctx);
  let error=null;try{await ctx.followRender();}catch(e){error=e.message;}
  return {calls,previews:ctx.previews,error};
};
let r=await run(["RENDER_QUEUED","RENDER_QUEUED","RENDERED"]);
assert.deepEqual([r.calls.length,r.previews,r.error],[3,1,null]);
assert.ok(r.calls.every(c=>c==="READ_STARTER_VIDEO_STATUS"));
r=await run(["RENDER_QUEUED","RENDER_FAILED"]);
assert.equal(r.previews,0);assert.match(r.error,/No automatic retry/);
r=await run(["RENDER_QUEUED"]);
assert.equal(r.calls.length,36);assert.equal(r.previews,0);assert.match(r.error,/still queued/);
r=await run(["SOURCE_HELD"]);
assert.equal(r.calls.length,1);assert.match(r.error,/no render is in progress/);
r=await run(["RENDER_QUEUED","RENDERED"],{change:0});
assert.equal(r.previews,0);assert.match(r.error,/source changed/);
// Dispatch hands off to the follower; preview stays checksum-bound to the Factory receipt.
assert.match(js,/if\(receipt\.state!=="RENDER_FAILED"\)await followRender\(\);/);
const preview=js.slice(js.indexOf("const previewMp4=async()=>{"),a);
assert.match(preview,/digest!==state\.videoSha256/);assert.match(preview,/state\.qaReceipt\?\.frameCount!==240/);
console.log("STARTER_VIDEO_FOLLOW_RENDER_PASS: bounded polling, no re-dispatch or retry, checksum-verified preview");
