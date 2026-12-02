import {test} from "node:test";
import assert from "node:assert/strict";
import vm from "node:vm";
import {readFileSync} from "node:fs";
import {webcrypto} from "node:crypto";
const source=readFileSync(new URL("../frontend/public/staff-factory-artwork.js",import.meta.url),"utf8");
const id="f63c329c-d45d-421b-a3f5-a02b0f842ccb";
const png=new Blob([Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jp1sAAAAASUVORK5CYII=","base64")],{type:"image/png"});
const sha=Buffer.from(await webcrypto.subtle.digest("SHA-256",await png.arrayBuffer())).toString("hex");
function fixture({badHash=false,badDecode=false}={}){
 const nodes=new Map(),calls=[],urls=new Map();let n=0,observer;
 function element(){return {hidden:false,disabled:false,value:"",children:[],listeners:{},append(...c){this.children.push(...c)},replaceChildren(){this.children=[]},removeAttribute(k){delete this[k]},addEventListener(k,f){this.listeners[k]=f}}}
 const el=k=>{if(!nodes.has(k))nodes.set(k,element());return nodes.get(k)};
 const panel=el("panel");panel.hidden=true;
 const window={addEventListener(){}};
 const ctx={document:{getElementById:el,createElement:element},window,Blob,URLSearchParams,AbortController,Date,crypto:webcrypto,Uint8Array,
 URL:{createObjectURL(b){const key="blob:"+(++n);urls.set(key,b);return key},revokeObjectURL(k){urls.delete(k)}},
 MutationObserver:class{constructor(fn){observer=fn}observe(){}},
 createImageBitmap:async()=>{if(badDecode)throw Error("decode failure");return {width:1,height:1,close(){}}},
 fetch:async(path,opts)=>{calls.push({path,opts});if(path.includes("?"))return {ok:true,json:async()=>({assets:[{assetId:id,brand:"Fictional",release:"HELD",delivery:"NOT_SENT"}],nextCursor:null})};return {ok:true,headers:{get:k=>k==="content-type"?"image/png":badHash?"0".repeat(64):sha},blob:async()=>png}}
 };
 vm.runInNewContext(source,ctx);
 return {el,panel,calls,urls,activate:()=>{panel.hidden=false;observer()},hide:()=>{panel.hidden=true;observer()}};
}
const settle=()=>new Promise(r=>setTimeout(r,30));
test("staff activation loads metadata; decoded exact artwork yields a receipt, cleared on hide",async()=>{
 const f=fixture();assert.equal(f.calls.length,0);
 f.activate();await settle();assert.equal(f.calls.length,1);
 const card=f.el("factory-library-results").children[0];await card.children[2].listeners.click();
 const link=f.el("factory-library-receipt"),file=f.el("factory-library-download");
 assert.ok(link.href&&file.href);const evidence=JSON.parse(await f.urls.get(link.href).text());
 assert.equal(evidence.sha256,sha);assert.equal(evidence.bytes,png.size);assert.equal(evidence.assetId,id);assert.equal(evidence.variant,"branded");
 assert.equal(evidence.width,1);assert.equal(evidence.height,1);assert.equal(evidence.delivery,"NOT_SENT");
 assert.deepEqual(f.calls.map(c=>c.opts.credentials),["same-origin","same-origin"]);
 f.hide();assert.equal(f.urls.size,0);assert.equal(link.href,undefined);assert.equal(file.href,undefined);
});
for(const config of [{badHash:true},{badDecode:true}]){
 test("invalid artwork never exposes a download or verification receipt "+JSON.stringify(config),async()=>{
 const f=fixture(config);f.activate();await settle();
 await f.el("factory-library-results").children[0].children[2].listeners.click();
 assert.equal(f.el("factory-library-preview").hidden,true);assert.equal(f.urls.size,0);
 });
}
