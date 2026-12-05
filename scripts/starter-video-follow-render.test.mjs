import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
// Starter video queued lifecycle: bounded status polling of the one authorized render, then checksum-verified
// private preview. It never sends a render request, retries a failure, releases or delivers anything.
const js=readFileSync("frontend/public/staff-creative-preparation.js","utf8");
const a=js.indexOf("        let following=null;"),b=js.indexOf("        button(video,\"Follow render until ready\"",a);
assert.ok(a>0&&b>a);const source=js.slice(a,b);
assert.doesNotMatch(source,/render-dispatch|render-authorization|ADMIT_STARTER_VIDEO_SOURCE|fetch\(/);
const run=async(states,{change=-1}={})=>{
  const calls=[],ctx={videoManifest:{},videoManifestSha256:"m",selected:{runId:"r1"},notice:{textContent:""},previews:0,
    payload:action=>({action}),still:()=>true,setTimeout:(f)=>f(),
    call:async p=>{calls.push(p.action);const i=calls.length-1;if(i===change)ctx.videoManifestSha256="other";
      const state=states[Math.min(i,states.length-1)];return {json:async()=>({manifestSha256:"m",release:"HELD",delivery:"NOT_SENT",state})};}};
  ctx.previewMp4=async()=>{ctx.previews++;};
  vm.createContext(ctx);vm.runInContext(source.replace("let following","var following").replace("const followRender","var followRender"),ctx);
  let error=null;try{await ctx.followRender();}catch(e){error=e.message;}
  return {calls,previews:ctx.previews,error,notice:ctx.notice.textContent,following:ctx.following};
};
let r=await run(["RENDER_QUEUED","RENDER_QUEUED","RENDERED"]);
assert.deepEqual([r.calls.length,r.previews,r.error],[3,1,null]);
assert.ok(r.calls.every(c=>c==="READ_STARTER_VIDEO_STATUS"));
r=await run(["RENDER_QUEUED","RENDER_FAILED"]);
assert.equal(r.previews,0);assert.match(r.error,/No automatic retry/);
r=await run(["RENDER_QUEUED"]);
// A long queue is normal: the window ends without an error and the follower is released for an explicit resume.
assert.equal(r.calls.length,36);assert.equal(r.previews,0);assert.equal(r.error,null);
assert.match(r.notice,/Still rendering/);assert.match(r.notice,/Not a failure/);assert.equal(r.following,null);
r=await run(["SOURCE_HELD"]);
assert.equal(r.calls.length,1);assert.match(r.error,/no render is in progress/);
r=await run(["RENDER_QUEUED","RENDERED"],{change:0});
assert.equal(r.previews,0);assert.match(r.error,/Selection changed/);assert.equal(r.calls.length,1);
// Run selection change stops before the next status request.
{
  const calls=[],ctx={videoManifest:{},videoManifestSha256:"m",selected:{runId:"r1"},notice:{textContent:""},previewMp4:async()=>{},
    payload:action=>({action}),still:()=>true,setTimeout:f=>{ctx.selected={runId:"r2"};f();},
    call:async p=>{calls.push(p.action);return {json:async()=>({manifestSha256:"m",release:"HELD",delivery:"NOT_SENT",state:"RENDER_QUEUED"})};}};
  vm.createContext(ctx);vm.runInContext(source.replace("let following","var following").replace("const followRender","var followRender"),ctx);
  await assert.rejects(ctx.followRender(),/Selection changed/);assert.equal(calls.length,1);assert.equal(ctx.following,null);
}
// Overlapping follow requests: the second returns without any status request.
{
  let release;const calls=[],ctx={videoManifest:{},videoManifestSha256:"m",selected:{runId:"r1"},notice:{textContent:""},previewMp4:async()=>{},
    payload:action=>({action}),still:()=>true,setTimeout:f=>f(),
    call:async p=>{calls.push(p.action);await new Promise(r=>{release=r;});return {json:async()=>({manifestSha256:"m",release:"HELD",delivery:"NOT_SENT",state:"RENDERED"})};}};
  vm.createContext(ctx);vm.runInContext(source.replace("let following","var following").replace("const followRender","var followRender"),ctx);
  const first=ctx.followRender();await new Promise(r=>setImmediate(r));
  await ctx.followRender();assert.equal(calls.length,1);assert.match(ctx.notice.textContent,/Already following/);
  release();await first;assert.equal(ctx.following,null);
}
// Dispatch hands off to the follower; preview stays checksum-bound to the Factory receipt.
assert.match(js,/if\(receipt\.state!=="RENDER_FAILED"\)await followRender\(\);/);
const preview=js.slice(js.indexOf("const previewMp4=async()=>{"),a);
assert.match(preview,/digest!==state\.videoSha256/);assert.match(preview,/state\.qaReceipt\?\.frameCount!==240/);
console.log("STARTER_VIDEO_FOLLOW_RENDER_PASS: bounded polling, no re-dispatch or retry, checksum-verified preview");
