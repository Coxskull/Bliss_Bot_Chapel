import test from "node:test";
import assert from "node:assert/strict";
import {createHash} from "node:crypto";
import {mkdtemp,mkdir,writeFile,readFile,rm,symlink} from "node:fs/promises";
import {tmpdir} from "node:os";
import {join} from "node:path";
import {verifyExport,buildGallery} from "./alpha346-factory-export-gallery.mjs";
const id="11111111-1111-4111-8111-111111111111";
const sha=b=>createHash("sha256").update(b).digest("hex");
const png=tag=>{const b=Buffer.alloc(64,tag);Buffer.from("89504e470d0a1a0a","hex").copy(b);b.writeUInt32BE(13,8);b.write("IHDR",12);b.writeUInt32BE(1024,16);b.writeUInt32BE(1024,20);return b;};
async function fixture(t){
 const root=await mkdtemp(join(tmpdir(),"factory-export-gallery-"));t.after(()=>rm(root,{recursive:true,force:true}));
 await mkdir(join(root,id));
 const original=png(1),branded=png(2),receipt={jobId:id,status:"COMPLETED",release:"HELD",delivery:"NOT_SENT",brand:"<script>bad</script>",createdAt:"2026-12-02T12:00:00Z",providerReceiptId:"fixture",actualCostMicroUsd:54610,receiptSha256:"a".repeat(64),artworkSha256:sha(original),branded:{artworkSha256:sha(branded)}};
 const files=[{file:id+"/artwork.png",sha256:sha(original),bytes:original.length},{file:id+"/branded.png",sha256:sha(branded),bytes:branded.length}];
 const manifest={schema:"alpha.owner-github-command/v1",command:"retrieve",jobs:[{jobId:id,status:"COMPLETED",providerReceiptId:"fixture",actualCostMicroUsd:54610,premiumReceiptSha256:receipt.receiptSha256,files}]};
 await writeFile(join(root,id,"artwork.png"),original);await writeFile(join(root,id,"branded.png"),branded);await writeFile(join(root,id,"receipt.json"),JSON.stringify(receipt));await writeFile(join(root,"manifest.json"),JSON.stringify(manifest));
 return {root,manifest,receipt};
}
test("private gallery preserves exact exported paths and escaped metadata; never requests generation",async t=>{
 const {root}=await fixture(t);const s=await buildGallery(root);assert.deepEqual(s,{verifiedJobs:1,unavailable:0,providerCalls:0});const html=await readFile(join(root,"factory-artwork-review.html"),"utf8");assert.match(html,/Download full-resolution PNG/);assert.ok(html.includes(id+"/branded.png"));assert.ok(html.includes("&lt;script&gt;bad&lt;/script&gt;"));assert.ok(!html.includes("https://"));assert.match(html,/connect-src/);await assert.rejects(buildGallery(root),/EEXIST/);
});
test("tampered bytes fail closed",async t=>{const {root}=await fixture(t);await writeFile(join(root,id,"branded.png"),png(3));await assert.rejects(verifyExport(root),/HASH_OR_PNG_INVALID/);});
test("explicit brand never silently substitutes original",async t=>{const {root,manifest}=await fixture(t);manifest.jobs[0].files.pop();await writeFile(join(root,"manifest.json"),JSON.stringify(manifest));await assert.rejects(verifyExport(root),/BRANDED_MISSING/);});
test("manifest traversal and symlink paths rejected",async t=>{const {root,manifest}=await fixture(t);await rm(join(root,id,"branded.png"));await symlink("artwork.png",join(root,id,"branded.png"));await assert.rejects(verifyExport(root),/PRIVATE_EXPORT_FILE_INVALID/);manifest.jobs[0].files[0].file="../artwork.png";await writeFile(join(root,"manifest.json"),JSON.stringify(manifest));await assert.rejects(verifyExport(root),/FACTORY_EXPORT_FILE_INVALID/);});
test("receipt mismatch fails closed",async t=>{const {root,receipt}=await fixture(t);receipt.delivery="SENT";await writeFile(join(root,id,"receipt.json"),JSON.stringify(receipt));await assert.rejects(verifyExport(root),/RECEIPT_INVALID/);});
test("private gallery exposes exact receipt-bound production cost, not a quote or margin",async t=>{
 const {root}=await fixture(t);
 const {assets}=await verifyExport(root);assert.equal(assets[0].actualCostMicroUsd,54610);
 await buildGallery(root);const html=await readFile(join(root,"factory-artwork-review.html"),"utf8");
 assert.match(html,/Recorded production cost: USD 0\.054610/);assert.match(html,/Not a customer quote or profit/);
});
test("zero is explicit; unknown cost stays unavailable; malformed matching cost is refused",async t=>{
 for(const value of [0,null,-1,1.5,Number.MAX_SAFE_INTEGER+1]){
  const {root,receipt,manifest}=await fixture(t);
  receipt.actualCostMicroUsd=manifest.jobs[0].actualCostMicroUsd=value;
  await writeFile(join(root,id,"receipt.json"),JSON.stringify(receipt));await writeFile(join(root,"manifest.json"),JSON.stringify(manifest));
  if(value===0||value===null){await buildGallery(root);const html=await readFile(join(root,"factory-artwork-review.html"),"utf8");assert.match(html,value===0?/Recorded production cost: USD 0\.000000/:/Recorded production cost: Unavailable/);}
  else await assert.rejects(verifyExport(root),/FACTORY_EXPORT_COST_INVALID/);
 }
});
test("private composition previews bind both outputs to the master and never grant approval",async t=>{
 const {root,manifest,receipt}=await fixture(t);
 const svg='<svg><image xlink:href="data:image/png;base64,'+png(1).toString("base64")+'"/></svg>';
 const e={plan:{schema:"alpha.internal.catalog.v1",mode:"FICTIONAL_PROTOTYPE",source:receipt.artworkSha256},
  stage:"AD_COMPOSITION_CANDIDATE",acceptedCount:0,release:"HELD",delivery:"NOT_SENT",incrementalProviderCostMicroUsd:0,
  outputs:["landscape.svg","mobile.svg"].map(file=>({file,sha256:sha(svg),review:"INDEPENDENT_VISUAL_REVIEW_REQUIRED"}))};
 manifest.creative=e;
 for(const out of e.outputs)await writeFile(join(root,id,out.file),svg);
 await writeFile(join(root,id,"creative.json"),JSON.stringify(e));
 await writeFile(join(root,"manifest.json"),JSON.stringify(manifest));
 await buildGallery(root);
 const html=await readFile(join(root,"factory-artwork-review.html"),"utf8");
 assert.match(html,/mobile.svg/);assert.match(html,/Held for independent review/);
 assert.doesNotMatch(html,/href="[^"]+\.svg"|<svg>/);
 await writeFile(join(root,id,"mobile.svg"),svg+" ");
 await assert.rejects(verifyExport(root),/COMPOSITION_INVALID/);
});

