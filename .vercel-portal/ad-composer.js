"use strict";
// Original deterministic artwork from a confirmed advertiser brief. No images,
// remote resources, provider APIs, fonts, external templates or model calls.
(function () {
  const FALLBACK = ["#22133D", "#E4B96C"];
  const clean = (value, limit) => String(value ?? "").replace(/[\u0000-\u001f\u007f]/g, " ").trim().slice(0, limit);
  function colors(palette) {
    const matches = String(palette ?? "").match(/#[0-9a-fA-F]{6}\b/g) || [];
    return [matches[0] || FALLBACK[0], matches[1] || FALLBACK[1]];
  }
  function roundRect(ctx, x, y, w, h, r, color) {
    const radius = Math.min(r, w / 2, h / 2);
    ctx.fillStyle = color;
    ctx.beginPath();
    ctx.roundRect(x, y, w, h, radius);
    ctx.fill();
  }
  function drawWrapped(ctx, value, x, y, width, options) {
    const { fontWeight = 700, maxLines = 3, initialSize = 72, minSize = 30, lineHeight = 1.18, color = "#FFFFFF" } = options;
    const input = clean(value, 500).replace(/\s+/g, " ") || "Your next story begins here";
    function linesFor(size) {
      ctx.font = `${fontWeight} ${size}px system-ui, sans-serif`;
      const tokens = input.split(" ");
      const lines = [];
      let line = "";
      for (const token of tokens) {
        const attempt = line ? line + " " + token : token;
        if (line && ctx.measureText(attempt).width > width) { lines.push(line); line = token; }
        else line = attempt;
      }
      if (line) lines.push(line);
      return lines;
    }
    let size = initialSize, lines = linesFor(size);
    while (lines.length > maxLines && size > minSize) {
      size -= 2;
      lines = linesFor(size);
    }
    if (lines.length > maxLines) {
      lines = lines.slice(0, maxLines);
      let last = lines[maxLines - 1];
      ctx.font = `${fontWeight} ${size}px system-ui, sans-serif`;
      while (last.length > 1 && ctx.measureText(last + "…").width > width) last = last.slice(0, -1);
      lines[maxLines - 1] = last.trimEnd() + "…";
    }
    ctx.fillStyle = color;
    ctx.font = `${fontWeight} ${size}px system-ui, sans-serif`;
    ctx.textBaseline = "alphabetic";
    lines.forEach((line, index) => ctx.fillText(line, x, y + index * size * lineHeight, width));
    return y + (lines.length - 1) * size * lineHeight;
  }
  function render(input) {
    const square = input?.format === "square";
    const width = square ? 1080 : 1280, height = square ? 1080 : 720;
    const canvas = document.createElement("canvas");
    canvas.width = width;
    canvas.height = height;
    const ctx = canvas.getContext("2d", { alpha: false });
    if (!ctx) throw new Error("Canvas artwork is not available in this browser.");
    const [brandColor, accent] = colors(input?.colors);
    const brand = clean(input?.brandName, 120) || "YOUR BRAND";
    const headline = clean(input?.headline, 500);
    const callToAction = clean(input?.cta, 120) || "Discover more";
    const market = clean(input?.market, 80);
    const margin = square ? 84 : 86;
    // Original template: brand-led, geometrical, no photography or copied reference art.
    const gradient = ctx.createLinearGradient(0, 0, width, height);
    gradient.addColorStop(0, "#120E29");
    gradient.addColorStop(.55, brandColor);
    gradient.addColorStop(1, "#0D1025");
    ctx.fillStyle = gradient; ctx.fillRect(0, 0, width, height);
    ctx.save();
    ctx.globalAlpha = 0.11;
    ctx.strokeStyle = accent;
    for (let i = 0; i < 6; i++) {
      ctx.lineWidth = 2;
      ctx.beginPath();
      ctx.arc(width * .87, height * .25, 100 + i * 74, 0, Math.PI * 2);
      ctx.stroke();
    }
    ctx.restore();
    roundRect(ctx, margin, square ? 88 : 65, 66, 7, 3, accent);
    drawWrapped(ctx, brand.toUpperCase(), margin, square ? 155 : 130, width - 2 * margin,
      { fontWeight: 750, initialSize: square ? 32 : 27, minSize: 20, maxLines: 1, color: "#FFF2D9" });
    ctx.font = "600 17px system-ui, sans-serif";
    ctx.fillStyle = "#CDC7DE";
    ctx.fillText("ORIGINAL BRAND CONCEPT", margin, square ? 225 : 192);
    const baseline = square ? 405 : 302;
    const last = drawWrapped(ctx, headline, margin, baseline, square ? width - 2 * margin : 850,
      { initialSize: square ? 86 : 76, minSize: 38, maxLines: square ? 4 : 3, color: "#FFFFFF" });
    const ctaY = Math.min(Math.max(last + 76, square ? 775 : 520), height - 174);
    const ctaWidth = Math.min(square ? 720 : 690, width - margin * 2);
    roundRect(ctx, margin, ctaY, ctaWidth, square ? 92 : 82, 18, accent);
    drawWrapped(ctx, callToAction, margin + 25, ctaY + (square ? 61 : 55), ctaWidth - 50,
      { fontWeight: 700, initialSize: 29, minSize: 20, maxLines: 1, color: "#131021" });
    ctx.fillStyle = "#FFFFFF";
    ctx.globalAlpha = .82;
    ctx.fillRect(margin, height - 92, width - 2 * margin, 1);
    ctx.globalAlpha = 1;
    ctx.font = "500 15px system-ui, sans-serif";
    ctx.fillStyle = "#E4DDEB";
    ctx.fillText("DRAFT CREATIVE • HUMAN REVIEW REQUIRED • NOT A LIVE AD", margin, height - 54);
    if (market && ctx.measureText(market).width < 220) {
      ctx.textAlign = "right";
      ctx.fillText(market, width - margin, height - 54);
      ctx.textAlign = "left";
    }
    return new Promise((resolve, reject) => {
      canvas.toBlob(blob => blob && blob.size ? resolve(blob) : reject(new Error("Unable to render PNG.")), "image/png");
    });
  }
  // Native dimensions from the existing 1920x1080 fictional showcase.
  // Not a production inventory/rights grant. Do not stretch source artwork.
  function renderShowcaseSlot(input) {
    const {width,height}=input||{};
    if (![[960,270],[960,180],[270,720]].some(([w,h])=>width===w&&height===h))
      throw Error("Unsupported fictional showcase slot size.");
    const canvas=document.createElement("canvas");canvas.width=width;canvas.height=height;
    const ctx=canvas.getContext("2d",{alpha:false});if(!ctx)throw Error("Canvas unavailable.");
    const [base,accent]=colors(input.colors),vertical=width<height;
    const gradient=ctx.createLinearGradient(0,0,width,height);
    gradient.addColorStop(0,"#101629");gradient.addColorStop(.65,base);gradient.addColorStop(1,"#101629");
    ctx.fillStyle=gradient;ctx.fillRect(0,0,width,height);
    ctx.save();ctx.globalAlpha=.18;ctx.strokeStyle=accent;
    for(let i=0;i<5;i++){ctx.lineWidth=2;ctx.beginPath();ctx.arc(width*.84,height*.38,35+i*(vertical?25:42),0,Math.PI*2);ctx.stroke();}
    ctx.restore();
    const pad=vertical?20:32,max=width-pad*2;
    roundRect(ctx,pad,pad,vertical?44:64,5,2,accent);
    const brand=clean(input.brandName,120)||"FICTIONAL BRAND";
    drawWrapped(ctx,brand,pad,vertical?105:65,max,{fontWeight:800,initialSize:vertical?31:42,minSize:16,maxLines:vertical?2:1,color:"#FFFFFF"});
    drawWrapped(ctx,clean(input.headline,160),pad,vertical?218:height*.58,max,{initialSize:vertical?26:24,minSize:14,maxLines:vertical?5:1,color:"#FFF2D9"});
    drawWrapped(ctx,"FICTIONAL DEMO • NOT SENT",pad,height-24,max,{fontWeight:700,initialSize:vertical?12:15,minSize:10,maxLines:1,color:"#FFFFFF"});
    return new Promise((resolve,reject)=>canvas.toBlob(blob=>blob&&blob.size?resolve(blob):reject(Error("Slot PNG unavailable.")),"image/png"));
  }
  // Artwork-based advertising mode: require a decoded approved product image.
  // Exact native output; contain the entire source, never stretch or crop product details.
  function professionalArtworkBounds(width,height){
    const vertical=width<height,pad=vertical?18:24,x=vertical?pad:Math.round(width*.56),y=pad;
    return {x,y,width:width-x-pad,height:vertical?365:height-2*pad};
  }
  // Motion stays entirely inside the artwork well. Copy and CTA never move,
  // and the entire original product image remains visible throughout.
  function paintProfessionalMotion(ctx,image,x,y,seconds){
    if(!Number.isFinite(seconds))throw Error("Invalid animation clock.");
    const a=professionalArtworkBounds(image.width,image.height);
    const phase=((seconds%8)+8)%8/8;
    const scale=0.94+0.06*(0.5-0.5*Math.cos(phase*Math.PI*2));
    const w=a.width*scale,h=a.height*scale;
    ctx.save();ctx.beginPath();ctx.rect(x+a.x,y+a.y,a.width,a.height);ctx.clip();
    ctx.fillStyle="#101629";ctx.fillRect(x+a.x,y+a.y,a.width,a.height);
    ctx.drawImage(image,a.x,a.y,a.width,a.height,x+a.x+(a.width-w)/2,y+a.y+(a.height-h)/2,w,h);
    // A restrained accent along the artwork edge, never over product or copy.
    const edge=ctx.createLinearGradient(x+a.x,y+a.y,x+a.x+a.width,y+a.y);
    edge.addColorStop(0,"rgba(247,215,157,0)");
    edge.addColorStop(0.5,"rgba(247,215,157,0.55)");
    edge.addColorStop(1,"rgba(247,215,157,0)");
    ctx.fillStyle=edge;ctx.fillRect(x+a.x,y+a.y+a.height-2,a.width,2);
    ctx.restore();
  }
  function renderProfessionalSlot(input) {
    const {width,height,artwork}=input||{};
    if(![[960,270],[960,180],[270,720]].some(([w,h])=>width===w&&height===h))
      throw Error("Unsupported professional slot size.");
    if(!artwork||!Number.isInteger(artwork.width)||!Number.isInteger(artwork.height)||
      artwork.width<256||artwork.height<256||artwork.width>4096||artwork.height>4096)
      throw Error("Professional placement requires bounded product artwork.");
    const brand=clean(input.brandName,120),headline=clean(input.headline,160),cta=clean(input.cta,80);
    if(!brand||!headline||!cta)throw Error("Approved brand, headline and CTA required.");
    const canvas=document.createElement("canvas");canvas.width=width;canvas.height=height;
    const ctx=canvas.getContext("2d",{alpha:false});if(!ctx)throw Error("Canvas unavailable.");
    const [base,accent]=colors(input.colors),vertical=width<height;
    const pad=vertical?18:24;
    const {x:artX,y:artY,width:artW,height:artH}=professionalArtworkBounds(width,height);
    ctx.fillStyle="#101629";ctx.fillRect(0,0,width,height);
    roundRect(ctx,artX,artY,artW,artH,12,base);
    const scale=Math.min(artW/artwork.width,artH/artwork.height);
    const iw=artwork.width*scale,ih=artwork.height*scale;
    ctx.drawImage(artwork,artX+(artW-iw)/2,artY+(artH-ih)/2,iw,ih);
    const textW=vertical?width-pad*2:artX-pad*2;
    const brandY=vertical?430:height===180?49:73;
    drawWrapped(ctx,brand,pad,brandY,textW,{fontWeight:800,initialSize:vertical?30:36,minSize:20,maxLines:1,color:"#FFFFFF"});
    drawWrapped(ctx,headline,pad,vertical?482:height===180?84:119,textW,
      {fontWeight:600,initialSize:vertical?23:25,minSize:16,maxLines:vertical?3:1,color:"#FFF2D9"});
    const ctaY=vertical?592:height-76;
    roundRect(ctx,pad,ctaY,textW,vertical?48:36,8,"#F7D79D");
    drawWrapped(ctx,cta,pad+12,ctaY+(vertical?31:24),textW-24,{initialSize:vertical?18:20,minSize:12,maxLines:1,color:"#101629"});
    drawWrapped(ctx,input.privatePreview===true?"PRIVATE PREVIEW • NOT SENT":"FICTIONAL DEMO • NOT SENT",pad,height-18,textW,{initialSize:vertical?12:14,minSize:10,maxLines:1,color:"#FFFFFF"});
    return new Promise((resolve,reject)=>canvas.toBlob(blob=>blob&&blob.size?resolve(blob):reject(Error("Professional slot PNG unavailable.")),"image/png"));
  }
  // Private native-slot preview: browser-only, no upload or provider requests.
  async function recordProfessionalSlot(png){
    if(!(png instanceof Blob)||png.type!=="image/png"||typeof MediaRecorder!=="function")
      throw Error("A local PNG and supported video recorder are required.");
    const image=await createImageBitmap(png);
    let stream,recorder,frame=0,timer=0,hidden;
    try{
      const canvas=document.createElement("canvas");canvas.width=image.width;canvas.height=image.height;
      if(![[960,270],[960,180],[270,720]].some(([w,h])=>w===image.width&&h===image.height)||
         typeof canvas.captureStream!=="function"||document.hidden)throw Error("Open a supported, visible native-slot preview.");
      const ctx=canvas.getContext("2d",{alpha:false});if(!ctx)throw Error("Canvas unavailable.");
      const start=performance.now();
      const paint=()=>{ctx.drawImage(image,0,0);paintProfessionalMotion(ctx,image,0,0,(performance.now()-start)/1000);frame=requestAnimationFrame(paint);};
      paint();
      stream=canvas.captureStream(24);
      const type=["video/webm;codecs=vp9","video/webm;codecs=vp8","video/webm"].find(t=>MediaRecorder.isTypeSupported(t));
      if(!type)throw Error("WebM recording is unavailable.");
      recorder=new MediaRecorder(stream,{mimeType:type,videoBitsPerSecond:2000000});
      return await new Promise((resolve,reject)=>{
        const parts=[];
        hidden=()=>{if(document.hidden)reject(Error("Keep the private preview visible while recording."));};
        document.addEventListener("visibilitychange",hidden);
        recorder.ondataavailable=e=>{if(e.data.size)parts.push(e.data);};
        recorder.onerror=e=>reject(e.error||Error("Video recording failed."));
        recorder.onstop=()=>{const output=new Blob(parts,{type:"video/webm"});output.size?resolve(output):reject(Error("Empty video preview."));};
        recorder.start();
        timer=setTimeout(()=>{if(recorder.state!=="inactive")recorder.stop();},8000);
      });
    }finally{
      clearTimeout(timer);cancelAnimationFrame(frame);if(hidden)document.removeEventListener("visibilitychange",hidden);
      if(recorder&&recorder.state!=="inactive")try{recorder.stop();}catch{}
      stream?.getTracks().forEach(t=>t.stop());image.close();
    }
  }
  window.AlphaTemplateComposer = Object.freeze({ render,renderShowcaseSlot,renderProfessionalSlot,paintProfessionalMotion,recordProfessionalSlot });
})();
