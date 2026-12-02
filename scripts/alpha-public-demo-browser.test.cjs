"use strict";
// ALPHA fictional public demo: loopback-only browser proof. No Railway,
// production data, AI provider, account, payment or customer API calls.
const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const fs=require("node:fs/promises");
const path=require("node:path");
const http=require("node:http");
const {spawn}=require("node:child_process");
const {createHash}=require("node:crypto");
const root=path.resolve(__dirname,"..");
const output=path.join(root,"BrowserEvidence");
const port=Number(process.env.ALPHA_DEMO_TEST_PORT||8765);
const host="http://127.0.0.1:"+port;
async function ready(){
 for(let i=0;i<100;i++){
  try{
   const status=await new Promise((resolve,reject)=>{
    const req=http.get(host+"/real-estate-showcase.html",resp=>{resp.resume();resolve(resp.statusCode);});
    req.on("error",reject);req.setTimeout(800,()=>req.destroy(new Error("timeout")));
   });
   if(status===200)return;
  }catch{}
  await new Promise(resolve=>setTimeout(resolve,100));
 }
 throw new Error("Fixture-only local HTTP server did not start");
}
async function go(){
 await fs.mkdir(output,{recursive:true});
 const server=spawn("python3",["-m","http.server",String(port),"--bind","127.0.0.1","--directory",".vercel-portal"],{cwd:root,stdio:"ignore"});
 let browser;
 try{
  await ready();
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||"/usr/bin/google-chrome",headless:true,args:["--no-sandbox"]});
  const context=await browser.newContext({acceptDownloads:true});
  const page=await context.newPage();
  const errors=[],blocked=[];
  page.on("pageerror",err=>errors.push(err.message));
  await page.route("**/*",route=>{
   const url=route.request().url();
   if(url.startsWith(host+"/"))return route.continue();
   blocked.push(url);return route.abort();
  });
  const response=await page.goto(host+"/real-estate-showcase.html",{waitUntil:"load"});
  assert.equal(response.status(),200);
  await page.waitForFunction(()=>document.getElementById("status").textContent.includes("Existing ALPHA composer loaded"),{timeout:30000});
  const dimensions=await page.locator("#stage").evaluate(canvas=>[canvas.width,canvas.height]);
  assert.deepEqual(dimensions,[1920,1080]);
  const inv=await page.evaluate(()=>window.AlphaAdvertisingRealEstate.inventory);
  const native=await page.evaluate(async()=>{
   const report=[];
   for(const [width,height] of [[960,270],[960,180],[270,720]]){
    const blob=await window.AlphaTemplateComposer.renderShowcaseSlot({width,height,brandName:"Fictional fixture",headline:"Exact placement",colors:"#245A80 #FFD181"});
    const bitmap=await createImageBitmap(blob);
    report.push([bitmap.width,bitmap.height,blob.type]);
    bitmap.close();
   }
   let rejected=false;
   try{await window.AlphaTemplateComposer.renderShowcaseSlot({width:1280,height:720});}catch{rejected=true;}
   return {report,rejected};
  });
  assert.deepEqual(native.report,[[960,270,"image/png"],[960,180,"image/png"],[270,720,"image/png"]]);
  assert.equal(native.rejected,true);
  const professional=await page.evaluate(async()=>{
    const api=window.AlphaAdvertisingRealEstate;
    const briefs=api.professionalBriefs();
    const source=document.createElement("canvas");source.width=512;source.height=512;
    const ctx=source.getContext("2d");ctx.fillStyle="#17384B";ctx.fillRect(0,0,512,512);
    ctx.fillStyle="#E8C674";ctx.fillRect(160,80,192,352);
    const blob=await new Promise(resolve=>source.toBlob(resolve,"image/png"));
    const files=briefs.map(b=>new File([blob],b.filename,{type:"image/png"}));
    let missingBlocked=false,duplicateBlocked=false;
    try{await api.prepareProfessional(files.slice(1));}catch{missingBlocked=true;}
    try{await api.prepareProfessional([...files,files[0]]);}catch{duplicateBlocked=true;}
    const result=await api.prepareProfessional(files);
    const dimensions=Object.fromEntries(Object.entries(result).map(([name,img])=>[name,[img.width,img.height]]));
    const image=result.NovaFizz;
    const sample=document.createElement("canvas");sample.width=image.width;sample.height=image.height;
    const sc=sample.getContext("2d");
    function snapshot(time){
      sc.drawImage(image,0,0);
      window.AlphaTemplateComposer.paintProfessionalMotion(sc,image,0,0,time);
      return sc.getImageData(0,0,sample.width,sample.height).data;
    }
    const first=snapshot(0),middle=snapshot(4);
    let changed=0,outside=0;
    for(let y=0;y<sample.height;y++)for(let x=0;x<sample.width;x++){
      const i=(y*sample.width+x)*4;
      if(first[i]!==middle[i]||first[i+1]!==middle[i+1]||first[i+2]!==middle[i+2]){
        changed++;
        if(x<Math.round(sample.width*.56)||x>=sample.width-24||y<24||y>=sample.height-24)outside++;
      }
    }
    Object.values(result).forEach(img=>img.close());
    const encoded=await new Promise(resolve=>{const reader=new FileReader();reader.onload=()=>resolve(reader.result.split(",")[1]);reader.readAsDataURL(blob);});
    return {dimensions,missingBlocked,duplicateBlocked,briefCount:briefs.length,changed,outside,encoded,filenames:briefs.map(b=>b.filename)};
  });
  assert.equal(professional.briefCount,12);
  assert.equal(professional.missingBlocked,true);
  assert.equal(professional.duplicateBlocked,true);
  assert(professional.changed>0,"Professional motion changes product-region pixels");
  assert.equal(professional.outside,0,"Brand, copy, CTA and outside artwork are unchanged");
  for(const layout of Object.values(inv))for(const slot of layout.slots)
    assert.deepEqual(professional.dimensions[slot.advertiser],[slot.width,slot.height]);
  console.log("ALPHA_PROFESSIONAL_ARTWORK_IMPORT_PASS",JSON.stringify({assets:professional.briefCount,exactDimensions:true,syntheticTestInput:true,providerCalls:0}));
  const nativeImages=await page.evaluate(async()=>{
   const images=await window.AlphaAdvertisingRealEstate.prepare();
   try{return Object.fromEntries(Object.entries(images).map(([brand,img])=>[brand,[img.width,img.height]]));}
   finally{Object.values(images).forEach(img=>img.close());}
  });
  for(const layout of Object.values(inv))for(const slot of layout.slots)
   assert.deepEqual(nativeImages[slot.advertiser],[slot.width,slot.height]);
  console.log("ALPHA_NATIVE_SLOT_PNG_PASS",JSON.stringify({assets:Object.keys(nativeImages).length,exactDimensions:true,delivery:"NOT_SENT"}));

  for(const count of [2,4,6]){
   assert.equal(inv[String(count)].slots.length,count);
   assert.equal(inv[String(count)].campaignReady,false);
   assert.equal(inv[String(count)].delivery,"NOT_SENT");
   const layout=inv[String(count)],p=layout.protectedCreatorArea;
   assert.equal(layout.slots.reduce((sum,s)=>sum+s.width*s.height,0)+p.width*p.height,1920*1080);
   await page.locator("#layout").selectOption(String(count));
   await page.waitForFunction(expected=>document.querySelector("#stage").dataset.configuration===expected,String(count));
   const downloadPromise=page.waitForEvent("download");
   await page.locator("#png").click();
   const dl=await downloadPromise;
   const filename=path.join(output,"ALPHA-FICTIONAL-"+count+".png");
   await dl.saveAs(filename);
   const png=await fs.readFile(filename);
   assert.equal(png.subarray(0,8).toString("hex"),"89504e470d0a1a0a");
   assert.equal(png.readUInt32BE(16),1920);
   assert.equal(png.readUInt32BE(20),1080);
   assert(png.length>10000);
   console.log("ALPHA_FICTIONAL_PNG_PASS",JSON.stringify({slots:count,width:1920,height:1080,bytes:png.length,sha256:createHash("sha256").update(png).digest("hex"),delivery:"NOT_SENT"}));
  }
  await page.locator("#play").click();
  assert.equal(await page.locator("#webm").isDisabled(),true);
  await page.locator("#play").click();
  assert.equal(await page.locator("#webm").isDisabled(),false);
  await page.locator("#layout").selectOption("cycle");
  const videoPromise=page.waitForEvent("download",{timeout:25000});
  await page.locator("#webm").click();
  assert.equal(await page.locator("#play").isDisabled(),true);
  assert.equal(await page.locator("#layout").isDisabled(),true);
  const videoDownload=await videoPromise;
  const videoFile=path.join(output,"ALPHA-FICTIONAL-2-4-6.webm");
  await videoDownload.saveAs(videoFile);
  const webm=await fs.readFile(videoFile);
  assert.equal(webm.subarray(0,4).toString("hex"),"1a45dfa3");
  assert(webm.length>5000);
  await page.waitForFunction(()=>document.querySelector("#status").textContent.includes("NOT_SENT"),{timeout:20000});
  assert.deepEqual(errors,[]);
  assert.deepEqual(blocked,[]);
  console.log("ALPHA_FICTIONAL_VIDEO_PASS",JSON.stringify({bytes:webm.length,sha256:createHash("sha256").update(webm).digest("hex"),aiCalls:0,externalCalls:blocked.length,delivery:"NOT_SENT"}));
  await page.locator("#artwork-files").setInputFiles(professional.filenames.map(name=>({name,mimeType:"image/png",buffer:Buffer.from(professional.encoded,"base64")})));
  await page.locator("#artwork-apply").click();
  await page.waitForFunction(()=>document.querySelector("#stage").dataset.artworkMode==="professional");
  await page.locator("#layout").selectOption("6");
  await page.waitForFunction(()=>document.querySelector("#stage").dataset.configuration==="6");
  assert.equal(await page.locator("#webm").textContent(),"Record professional 8-second WebM");
  const professionalDownload=page.waitForEvent("download",{timeout:25000});
  await page.locator("#webm").click();
  const professionalFile=path.join(output,"ALPHA-PROFESSIONAL-8S-FIXTURE.webm");
  await (await professionalDownload).saveAs(professionalFile);
  const professionalVideo=await fs.readFile(professionalFile);
  assert.equal(professionalVideo.subarray(0,4).toString("hex"),"1a45dfa3");
  assert(professionalVideo.length>5000);
  await page.waitForFunction(()=>document.querySelector("#status").textContent.includes("NOT_SENT"));
  assert.deepEqual(errors,[]);assert.deepEqual(blocked,[]);
  console.log("ALPHA_PROFESSIONAL_MOTION_VIDEO_FIXTURE_PASS",JSON.stringify({changedArtworkPixels:professional.changed,changedOutsideArtworkPixels:professional.outside,bytes:professionalVideo.length,sha256:createHash("sha256").update(professionalVideo).digest("hex"),syntheticInput:true,providerCalls:0,delivery:"NOT_SENT"}));
  const privateRecording=await page.evaluate(async()=>{
    const source=document.createElement("canvas");source.width=512;source.height=512;
    const ctx=source.getContext("2d");ctx.fillStyle="#123047";ctx.fillRect(0,0,512,512);
    ctx.fillStyle="#D7BC7D";ctx.fillRect(150,70,212,372);
    const png=await window.AlphaTemplateComposer.renderProfessionalSlot({width:960,height:180,artwork:source,brandName:"Fictional product",headline:"Private video fixture",cta:"Discover more",privatePreview:true});
    const output=await window.AlphaTemplateComposer.recordProfessionalSlot(png);
    const url=URL.createObjectURL(output),video=document.createElement("video");video.preload="metadata";
    try{
      await new Promise((resolve,reject)=>{
        video.onloadedmetadata=resolve;video.onerror=()=>reject(Error("Private fixture video cannot be decoded"));video.src=url;
      });
      return {width:video.videoWidth,height:video.videoHeight,bytes:output.size};
    }finally{video.removeAttribute("src");video.load();URL.revokeObjectURL(url);}
  });
  assert.equal(privateRecording.width,960);
  assert.equal(privateRecording.height,180);
  assert(privateRecording.bytes>1000);
  console.log("ALPHA_PRIVATE_SLOT_VIDEO_FIXTURE_PASS",JSON.stringify({...privateRecording,syntheticInput:true,providerCalls:0,delivery:"NOT_SENT"}));
  await context.close();
 }finally{
  if(browser)await browser.close();
  server.kill("SIGTERM");
 }
}
go().catch(err=>{console.error(err);process.exitCode=1});
