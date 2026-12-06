import {test} from "node:test";
import assert from "node:assert/strict";
import vm from "node:vm";
import {readFileSync} from "node:fs";
import {webcrypto} from "node:crypto";
// Task 4: internal Treatment C previews in the private gallery. Read-only list and verified playback; the page never
// requests a render (no POST), polls only while rendering, and refuses records that are not exact Treatment C or that
// claim order fulfillment, delivery or a provider call.
const source=readFileSync(new URL("../frontend/public/staff-factory-artwork.js",import.meta.url),"utf8");
assert.doesNotMatch(source,/method\s*:\s*["']POST/);
const id="f63c329c-d45d-421b-a3f5-a02b0f842ccb",T="6b2324319a305bebabb9b4c3b50548c4326d8db28dd1a10a17199b27fcdf2449",src="c".repeat(64);
const mp4=new Blob([Buffer.concat([Buffer.from([0,0,0,24]),Buffer.from("ftypisom"),Buffer.alloc(40,7)])],{type:"video/mp4"});
const vsha=Buffer.from(await webcrypto.subtle.digest("SHA-256",await mp4.arrayBuffer())).toString("hex");
const record={sourceSha256:src,sourceKind:"PARENT_ARTWORK",videoSha256:vsha,bytes:mp4.size,width:1080,height:1920,durationMilliseconds:10000,
 framesPerSecond:24,frameCount:240,codec:"h264",pixelFormat:"yuv420p",audio:"NONE",renderedAt:"2026-12-06T02:00:00.000Z",requestedBy:"owner"};
const list=(o={})=>({assetId:id,effectiveRights:"CLEARED_FOR_CLIENT",playable:true,treatmentSha256:T,previews:[record],rendering:[],failed:[],purpose:"INTERNAL_PREVIEW",
 release:"HELD",delivery:"NOT_SENT",customerDeliverable:false,orderFulfillment:false,providerCalls:0,requestFromBliss:false,requestChannel:"EXISTING_OWNER_ILLUSTRATE_CHANNEL",...o});
function fixture({lists=[list()],video=mp4,videoSha=vsha,treatment=T,quality=null,qualityOk=true,geometry=null,geometryOk=true}={}){
 const nodes=new Map(),calls=[],urls=new Map();let n=0,observer,listCalls=0;
 function element(tag){return {tag,hidden:false,disabled:false,value:"",children:[],listeners:{},append(...c){this.children.push(...c)},replaceChildren(...c){this.children=c},removeAttribute(k){delete this[k]},addEventListener(k,f){this.listeners[k]=f}}}
 const el=k=>{if(!nodes.has(k))nodes.set(k,element());return nodes.get(k)};
 const panel=el("panel");panel.hidden=true;
 const ctx={document:{getElementById:el,createElement:element},window:{addEventListener(){}},Blob,URLSearchParams,AbortController,Date,crypto:webcrypto,Uint8Array,Array,Number,Promise,
  setTimeout:f=>f(),
  URL:{createObjectURL(b){const key="blob:"+(++n);urls.set(key,b);return key},revokeObjectURL(k){urls.delete(k)}},
  MutationObserver:class{constructor(fn){observer=fn}observe(){}},createImageBitmap:async()=>({width:1,height:1,close(){}}),
  fetch:async(path,opts)=>{calls.push({path,opts});
   if(path.includes("?"))return {ok:true,json:async()=>({assets:[{assetId:id,brand:"Fictional",release:"HELD",delivery:"NOT_SENT"}],nextCursor:null})};
   if(path.endsWith("/quality"))return {ok:qualityOk,json:async()=>quality};
   if(path.endsWith("/real-estate-geometry"))return {ok:geometryOk,json:async()=>geometry};
   if(path.endsWith("/previews")){const d=lists[Math.min(listCalls++,lists.length-1)];return {ok:true,json:async()=>d};}
   if(path.endsWith(".mp4"))return {ok:true,headers:{get:k=>({"content-type":"video/mp4","X-Alpha-Video-Sha256":videoSha,"X-Alpha-Treatment-Sha256":treatment})[k]??null},blob:async()=>video};
   return {ok:false,headers:{get:()=>null}};}};
 vm.runInNewContext(source,ctx);
 const settle=()=>new Promise(r=>setImmediate(r));
 return {el,calls,urls,settle,activate:async()=>{panel.hidden=false;observer();for(let i=0;i<5;i++)await settle();},hide:()=>{panel.hidden=true;observer()}};
}
const card=f=>f.el("factory-library-results").children[0];
const buttons=c=>c.children.filter(x=>x.tag==="button");
// The preview box is the element right after the "Internal Treatment C previews" button.
const previewBox=c=>c.children[c.children.findIndex(x=>x.textContent==="Internal Treatment C previews")+1];
test("lists exact Treatment C previews and plays only checksum-verified bytes; hiding revokes",async()=>{
 const f=fixture();await f.activate();
 const c=card(f),read=buttons(c).find(b=>b.textContent==="Internal Treatment C previews"),box=previewBox(c);
 await read.listeners.click();
 assert.match(f.el("factory-library-status").textContent,/1 verified preview\(s\); 0 rendering; 0 failed .* read-only: request a preview through the existing owner illustrate channel/);
 await box.children[0].listeners.click();
 assert.equal(box.children[0].tag,"video");assert.ok(f.urls.has(box.children[0].src));
 assert.match(box.children[1].textContent,/1080 × 1920 · 10 s · 24 fps · H.264 · no audio .* not an order deliverable · not sent/);
 assert.ok(f.calls.every(x=>!x.opts.method||x.opts.method==="GET"));
 assert.deepEqual(f.calls.slice(1).map(x=>x.path),["/api/internal/factory-artwork/"+id+"/previews","/api/internal/factory-artwork/"+id+"/previews/"+src+".mp4"]);
 f.hide();assert.equal(f.urls.size,0);
});
test("polls read-only while rendering, never requests a render",async()=>{
 const f=fixture({lists:[list({previews:[],rendering:[src]}),list({previews:[],rendering:[src]}),list()]});await f.activate();
 const c=card(f);await buttons(c).find(b=>b.textContent==="Internal Treatment C previews").listeners.click();
 assert.equal(f.calls.filter(x=>x.path.endsWith("/previews")).length,3);
 assert.match(f.el("factory-library-status").textContent,/1 verified preview/);
});
for(const [name,cfg] of [["claims a deliverable",{lists:[list({customerDeliverable:true})]}],["wrong treatment",{lists:[list({treatmentSha256:"0".repeat(64)})]}],
 ["wrong dimensions",{lists:[list({previews:[{...record,width:1920,height:1080}]})]}],["audio present",{lists:[list({previews:[{...record,audio:"AAC"}]})]}],
 ["provider call",{lists:[list({providerCalls:1})]}]]){
 test("refuses a preview record that "+name,async()=>{
  const f=fixture(cfg);await f.activate();const c=card(f);
  await buttons(c).find(b=>b.textContent==="Internal Treatment C previews").listeners.click();
  assert.equal(previewBox(c).children.length,0);assert.match(f.el("factory-library-status").textContent,/unavailable\. No render was requested/);
 });
}
test("a restricted asset lists its previews but offers no playback",async()=>{
 const f=fixture({lists:[list({effectiveRights:"RESTRICTED",playable:false})]});await f.activate();const c=card(f);
 await buttons(c).find(b=>b.textContent==="Internal Treatment C previews").listeners.click();
 assert.equal(previewBox(c).children.length,0);assert.match(f.el("factory-library-status").textContent,/Rights: RESTRICTED/);
 assert.ok(!f.calls.some(x=>x.path.endsWith(".mp4")));
});
for(const [name,cfg] of [["altered bytes",{video:new Blob([Buffer.alloc(mp4.size,1)])}],["mismatched digest header",{videoSha:"0".repeat(64)}],["other treatment header",{treatment:"0".repeat(64)}]]){
 test("never plays a preview with "+name,async()=>{
  const f=fixture(cfg);await f.activate();const c=card(f),box=previewBox(c);
  await buttons(c).find(b=>b.textContent==="Internal Treatment C previews").listeners.click();
  await box.children[0].listeners.click();
  assert.equal(box.children.length,0);assert.equal(f.urls.size,0);assert.match(f.el("factory-library-status").textContent,/failed verification/);
 });
}
// Task 5: Factory quality reviews are shown as owner assertions; unavailable or owner-only fields are never shown.
const S="a".repeat(64),D="b".repeat(64);
const qualityBody=(o={})=>({assetId:id,academyReferenceId:"ACA-006-V1",
 taxonomy:{codesSha256:"58c9992a2f4e770efd31816049bc735db7b13f4060faaedb5f8a88e3e1121cc3",codesMatchBliss:true,statedCommit:"300c2c64cd04e245a5fc2a02503598ae95fe6bd9",commitVerified:false},
 subjects:[{sha256:S,kind:"PARENT_ARTWORK",decision:"REVISE",reviews:1,correctsReview:null},{sha256:D,kind:"CORRECTED_DERIVATIVE",decision:"NOT_REVIEWED",reviews:0,correctsReview:1}],
 reviews:[{sequence:1,subjectSha256:S,subjectKind:"PARENT_ARTWORK",decision:"REVISE",customization:"PASS",qualityParity:"PASS",originality:"PASS",geographicAuthenticity:"FAIL",criticalDefect:false,rejectionCodes:["REFERENCE_TOO_SIMILAR"],at:"2026-12-06T02:40:00.000Z"}],
 brandDnaBinding:"NOT_VERIFIED",reviewAuthority:"OWNER_CHANNEL_ASSERTION",reviewerPrincipal:"UNKNOWN",independentVerification:false,observations:"HUMAN_OWNER_ASSERTION_NO_PIXEL_INSPECTION",
 rationale:"OWNER_ONLY_NOT_EXPOSED",release:"HELD",delivery:"NOT_SENT",providerCalls:0,...o});
const readQuality=async cfg=>{const f=fixture(cfg);await f.activate();const c=card(f),i=c.children.findIndex(x=>x.textContent==="Quality reviews");
 await c.children[i].listeners.click();return {f,box:c.children[i+1],text:c.children[i+1].children.map(x=>x.textContent).join("\n")};};
test("Factory quality reviews render as owner assertions, never as independent verification",async()=>{
 const r=await readQuality({quality:qualityBody()});
 assert.match(r.text,/Parent artwork aaaaaaaaaaaa: REVISE \(1 review\(s\)\)/);
 assert.match(r.text,/Corrected derivative bbbbbbbbbbbb: NOT_REVIEWED \(0 review\(s\); corrects review #1\)/);
 assert.match(r.text,/#1 REVISE of aaaaaaaaaaaa · gates PASS\/PASS\/PASS\/FAIL · REFERENCE_TOO_SIMILAR/);
 assert.match(r.text,/Owner-channel assertions; reviewer unknown; not independently verified; no pixel inspection\. Brand DNA not verified\. Academy reference: ACA-006-V1\. Rejection taxonomy matches Bliss \(codes SHA-256 58c9992a2f4e\); source commit stated, not verified/);
 assert.ok(r.f.calls.every(x=>!x.opts.method||x.opts.method==="GET"));
});
for(const [name,cfg] of [["unavailable",{quality:{},qualityOk:false}],["claims independent verification",{quality:qualityBody({independentVerification:true})}],
 ["claims Brand DNA verified",{quality:qualityBody({brandDnaBinding:"VERIFIED"})}],["leaks a rationale",{quality:qualityBody({reviews:[{...qualityBody().reviews[0],rationale:"x"}]})}],
 ["claims a verified taxonomy commit",{quality:qualityBody({taxonomy:{codesSha256:"5".repeat(64),codesMatchBliss:true,commitVerified:true}})}],
 ["has an unknown decision",{quality:qualityBody({subjects:[{...qualityBody().subjects[0],decision:"APPROVED"}]})}]]){
 test("quality reviews that are "+name+" are never shown",async()=>{
  const r=await readQuality(cfg);assert.equal(r.box.children.length,0);assert.match(r.f.el("factory-library-status").textContent,/unavailable — unknown, not NOT_REVIEWED/);
 });
}
// Task 6: geometry parity is shown as stated by the server; never a match when unavailable, and the commit is never verified.
const parityBody=(o={})=>({status:"MATCH",differences:[],comparedSlots:7,factoryVersion:"ARE-GEO-V1",localFileSha256:"bbe1520cc9aa"+"0".repeat(52),
 factoryFileSha256:"bbe1520cc9aa"+"0".repeat(52),statedSourceCommit:"993c009ba9e296e0be81b9de8b21531a404e9a83",sourceCommitVerified:false,scope:"GEOMETRY_ONLY",
 stock:"NOT_IMPLIED",availability:"NOT_IMPLIED",pricing:"NOT_IMPLIED",providerCalls:0,...o});
const readParity=async cfg=>{const f=fixture(cfg);await f.activate();await f.el("factory-geometry-parity").listeners.click();
 return {f,text:f.el("factory-geometry-result").children.map(x=>x.textContent).join("\n")};};
test("geometry parity shows a match with the stated, unverified source commit",async()=>{
 const r=await readParity({geometry:parityBody()});
 assert.match(r.text,/Geometry MATCH: 7 Factory rectangles, canvas, creator-safe region and package configurations equal the owner geometry file \(bbe1520cc9aa\)/);
 assert.match(r.text,/commit 993c009ba9e296e0be81b9de8b21531a404e9a83 \(stated, not verified\)\. Geometry only: no stock, availability or price/);
 assert.ok(r.f.calls.some(x=>x.path==="/api/internal/factory-artwork/real-estate-geometry"));
});
test("geometry mismatch lists every difference",async()=>{
 const r=await readParity({geometry:parityBody({status:"MISMATCH",differences:["TOP_LEFT: 320,0 640x180 here, 320,0 600x180 at the Factory."]})});
 assert.match(r.text,/Geometry MISMATCH — 1 difference\(s\):\n· TOP_LEFT: 320,0 640x180 here/);
});
for(const [name,cfg] of [["unavailable",{geometry:{status:"FACTORY_UNAVAILABLE"},geometryOk:false}],["claims a verified commit",{geometry:parityBody({sourceCommitVerified:true})}],
 ["implies pricing",{geometry:parityBody({pricing:"USD"})}],["reports MATCH with differences",{geometry:parityBody({differences:["x"]})}]]){
 test("geometry parity that "+name+" is never shown as a match",async()=>{
  const r=await readParity(cfg);assert.doesNotMatch(r.text,/MATCH:/);assert.match(r.text,/parity unknown, not matched/);
 });
}
test("local geometry file unavailable is unknown, not matched",async()=>{
 const r=await readParity({geometry:parityBody({status:"LOCAL_GEOMETRY_UNAVAILABLE",differences:["The owner geometry file is not present on this host; nothing was compared."],comparedSlots:0})});
 assert.match(r.text,/Owner geometry file unavailable on this host — parity unknown, not matched/);
});
