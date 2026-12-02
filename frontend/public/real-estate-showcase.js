"use strict";
/* ALPHA Advertising Real Estate — offline adapter for the EXISTING AlphaTemplateComposer.
   Fictional briefs only. No quotes, creator consent, reservations or network calls. */
(function () {
  const W = 1920, H = 1080;
  const fixtures = {
    2: {
      protected: [0, 0, 1920, 810],
      slots: [
        ["BOTTOM_BLUE", 0, 810, 960, 270, "#0863D5", "LumaWater", "Refresh every moment", "PURE WATER"],
        ["BOTTOM_ORANGE", 960, 810, 960, 270, "#EB7821", "RoastVale", "Made for your mornings", "COFFEE"]
      ]
    },
    4: {
      protected: [0, 180, 1920, 720],
      slots: [
        ["TOP_BLUE", 0, 0, 960, 180, "#0863D5", "NovaFizz", "Make a little sparkle", "SOFT DRINK"],
        ["TOP_ORANGE", 960, 0, 960, 180, "#EB7821", "CitrusBloom", "A brighter sip", "FRUIT DRINK"],
        ["BOTTOM_GREEN", 0, 900, 960, 180, "#15904B", "TropiLeaf", "Bright fruit moments", "JUICE"],
        ["BOTTOM_PURPLE", 960, 900, 960, 180, "#8027B8", "VelvetScoop", "A scoop of delight", "DESSERT"]
      ]
    },
    6: {
      protected: [270, 180, 1380, 720],
      slots: [
        ["TOP_BLUE", 0, 0, 960, 180, "#0863D5", "SparkHome", "New ways to live", "APPLIANCES"],
        ["TOP_ORANGE", 960, 0, 960, 180, "#EB7821", "CraftBolt", "Make what matters", "TOOLS"],
        ["LEFT_PURPLE", 0, 180, 270, 720, "#8027B8", "BloomNails", "Color your day", "NAILS"],
        ["RIGHT_GREEN", 1650, 180, 270, 720, "#15904B", "SonicGear", "Hear every detail", "AUDIO"],
        ["BOTTOM_BLUE", 0, 900, 960, 180, "#0863D5", "MediVale", "Care for today", "PHARMACY"],
        ["BOTTOM_PURPLE", 960, 900, 960, 180, "#8027B8", "JellyJoy", "Share a little joy", "SNACKS"]
      ]
    }
  };
  function overlaps(a, b) {
    return a[1] < b[1] + b[3] && b[1] < a[1] + a[3]
      && a[2] < b[2] + b[4] && b[2] < a[2] + a[4];
  }
  function check(layout) {
    const p = ["PROTECTED", ...layout.protected];
    if (p[1] < 0 || p[2] < 0 || p[3] < 1 || p[4] < 1 || p[1] + p[3] > W || p[2] + p[4] > H) throw Error("Invalid protected area");
    layout.slots.forEach((slot, i) => {
      if (slot[1] < 0 || slot[2] < 0 || slot[3] < 1 || slot[4] < 1 || slot[1] + slot[3] > W || slot[2] + slot[4] > H) throw Error("Invalid slot geometry");
      if (overlaps(slot, p) || layout.slots.some((next, j) => j !== i && overlaps(slot, next))) throw Error("Slots overlap protected content or each other");
    });
    const area=p[3]*p[4]+layout.slots.reduce((sum,s)=>sum+s[3]*s[4],0);
    if(area!==W*H)throw Error("Advertising and protected content must partition the full canvas");
    return true;
  }
  Object.values(fixtures).forEach(check);
  const inventory = Object.freeze(Object.fromEntries(Object.entries(fixtures).map(([id, layout]) => [id, Object.freeze({
    configurationId: `ALPHA-ARE-DEMO-${id}-V1`, geometryVersion: "ALPHA-ARE-1920x1080-QUALITY-TRIAL-20261119", canvasWidth: W, canvasHeight: H,
    advertiserCapacity: layout.slots.length, protectedCreatorArea: { x: layout.protected[0], y: layout.protected[1], width: layout.protected[2], height: layout.protected[3] },
    durationSeconds: 15, occurrenceCount: null, exclusivity: "SHARED_DEMO_ONLY", creatorAuthorization: "NOT_RECORDED",
    availability: "UNVERIFIED", deviceCompatibility: "UNVERIFIED", economicsQuoteReference: null, campaignReady: false,
    delivery: "NOT_SENT", source: "Existing AlphaTemplateComposer.renderShowcaseSlot; exact-size fictional offline fixtures",
    slots: layout.slots.map(s => ({ id: s[0], x: s[1], y: s[2], width: s[3], height: s[4], advertiser: s[6], color: s[5] }))
  })])));
  async function prepare() {
    if (typeof window.AlphaTemplateComposer?.renderShowcaseSlot !== "function") throw Error("Existing ALPHA native slot composer is not loaded");
    const images = {};
    try {
      for (const layout of Object.values(fixtures)) {
        for (const slot of layout.slots) {
          const name = slot[6];
          if (images[name]) continue;
          const blob = await window.AlphaTemplateComposer.renderShowcaseSlot({ width:slot[3],height:slot[4],brandName:name,headline:slot[7],colors:`${slot[5]} #F7D79D` });
          const image=await createImageBitmap(blob);
          if(image.width!==slot[3]||image.height!==slot[4]){image.close();throw Error("Native slot artwork dimensions do not match inventory.");}
          images[name]=image;
        }
      }
      return images;
    }catch(error){Object.values(images).forEach(image=>image.close());throw error;}
  }
  // The existing controlled OpenAI image workflow can consume these fictional
  // briefs. Exporting a brief never calls a provider or asserts usage approval.
  function professionalBriefs() {
    return Object.values(fixtures).flatMap(layout=>layout.slots.map(slot=>({
      filename:slot[6]+".png",brand:slot[6],outputWidth:slot[3],outputHeight:slot[4],
      prompt:"Original fictional "+slot[8].toLowerCase()+" product advertising photography for "+slot[6]+
        ". One clearly recognizable hero product or category-specific still life, premium studio lighting, clean commercial styling, deliberate composition, strong contrast, complete product visible with generous safe margins. No extra headline, CTA, fake prices, certifications, claims, people, QR codes or real brands. The compositor adds reviewed brand copy separately. Fictional private review only.",
      source:"Existing controlled OpenAI Images workflow; operator-approved generation and rights review required."
    })));
  }
  const professionalSets=new WeakSet();
  async function prepareProfessional(files) {
    const supplied=new Map(), images={};
    const briefs=professionalBriefs();
    for(const file of files) {
      if(supplied.has(file.name)||file.type!=="image/png"||file.size<24||file.size>8*1024*1024||
          !briefs.some(brief=>brief.filename===file.name))throw Error("Unexpected, duplicate or oversized fictional PNG.");
      supplied.set(file.name,file);
    }
    if(supplied.size!==briefs.length)throw Error("All "+briefs.length+" fictional artwork files are required; export the brief manifest for filenames.");
    try {
      for(const layout of Object.values(fixtures))for(const slot of layout.slots){
        const artwork=await createImageBitmap(supplied.get(slot[6]+".png"));
        try {
          const blob=await window.AlphaTemplateComposer.renderProfessionalSlot({
            width:slot[3],height:slot[4],brandName:slot[6],headline:slot[7],cta:"Discover more",
            colors:slot[5]+" #F7D79D",artwork
          });
          const rendered=await createImageBitmap(blob);
          if(rendered.width!==slot[3]||rendered.height!==slot[4]){rendered.close();throw Error("Professional artwork dimensions mismatch.");}
          images[slot[6]]=rendered;
        }finally{artwork.close();}
      }
      professionalSets.add(images);
      return images;
    }catch(e){Object.values(images).forEach(image=>image.close());throw e;}
  }
  function fitText(ctx,value,x,y,maxWidth,weight,initial,minimum) {
    for(let size=initial;size>=minimum;size--){
      ctx.font=weight+" "+size+"px system-ui,sans-serif";
      if(ctx.measureText(value).width<=maxWidth){ctx.fillText(value,x,y);return;}
    }
    throw Error("Fictional panel text does not fit");
  }
  function draw(ctx, id, images, seconds) {
    const layout = fixtures[id];
    if (!layout) throw Error("Unknown advertising configuration");
    check(layout);
    const [px, py, pw, ph] = layout.protected;
    const bg = ctx.createLinearGradient(0, 0, 0, H); bg.addColorStop(0, "#101D35"); bg.addColorStop(1, "#050B19");
    ctx.fillStyle = bg; ctx.fillRect(0, 0, W, H);
    const glow = ctx.createRadialGradient(W / 2, H / 2, 90, W / 2, H / 2, 1000);
    glow.addColorStop(0, "#254A6D"); glow.addColorStop(1, "#071323");
    ctx.fillStyle = glow; ctx.fillRect(px, py, pw, ph);
    // Animated, original, fictional podcast program visualization. No stock footage.
    ctx.save(); ctx.beginPath(); ctx.rect(px, py, pw, ph); ctx.clip();
    const cx = px + pw / 2, cy = py + ph / 2;
    for (let i = 0; i < 5; i++) {
      ctx.strokeStyle = `rgba(91,195,241,${0.25-i*.033})`;
      ctx.lineWidth = 4; ctx.beginPath(); ctx.arc(cx, cy, 125 + i * 56 + Math.sin(seconds + i) * 6, 0, 2 * Math.PI); ctx.stroke();
    }
    ctx.fillStyle = "#0A1828";ctx.beginPath();ctx.ellipse(cx, cy+65, 85, 135, 0, 0, 2*Math.PI);ctx.fill();
    ctx.strokeStyle = "#CBEFFF";ctx.lineWidth = 10;
    ctx.beginPath();ctx.roundRect(cx-43,cy-105,86,150,42);ctx.stroke();
    ctx.beginPath();ctx.arc(cx,cy-20,95,0,Math.PI);ctx.stroke();
    ctx.beginPath();ctx.moveTo(cx,cy+75);ctx.lineTo(cx,cy+145);ctx.stroke();
    ctx.beginPath();ctx.moveTo(cx-65,cy+145);ctx.lineTo(cx+65,cy+145);ctx.stroke();
    for (let i=0;i<17;i++) {
      const height=16+Math.abs(Math.sin(seconds*3+i*.77))*72;
      ctx.fillStyle=i%2?"#37CCF2":"#F6B951";
      ctx.fillRect(cx-240+i*29,cy+165-height/2,12,height);
    }
    ctx.textAlign="center";ctx.fillStyle="#E8F4FE";ctx.font="700 38px system-ui,sans-serif";
    ctx.fillText("ALPHA PODCAST • FICTIONAL PROGRAM", cx, py+Math.min(90,ph*.16), pw-40);
    ctx.restore();
    layout.slots.forEach(slot => {
      const [slotId,x,y,w,h,color,brand,headline,category]=slot;
      ctx.save();ctx.beginPath();ctx.rect(x,y,w,h);ctx.clip();
      ctx.fillStyle=color;ctx.fillRect(x,y,w,h);
      const img=images[brand];
      if(!img||img.width!==w||img.height!==h)throw Error("Exact slot artwork required.");
      ctx.drawImage(img,x,y);
      if(professionalSets.has(images))window.AlphaTemplateComposer.paintProfessionalMotion(ctx,img,x,y,seconds);
      ctx.restore();
    });
    // A single divider is painted on each shared advertiser boundary, never in the protected program.
    ctx.fillStyle="rgba(255,255,255,.86)";
    for(let i=0;i<layout.slots.length;i++)for(let j=i+1;j<layout.slots.length;j++){
      const a=layout.slots[i],b=layout.slots[j];
      const top=Math.max(a[2],b[2]),bottom=Math.min(a[2]+a[4],b[2]+b[4]);
      const left=Math.max(a[1],b[1]),right=Math.min(a[1]+a[3],b[1]+b[3]);
      if(bottom>top&&(a[1]+a[3]===b[1]||b[1]+b[3]===a[1])){
        const edge=Math.max(a[1],b[1]);ctx.fillRect(edge-2,top,4,bottom-top);
      }
      if(right>left&&(a[2]+a[4]===b[2]||b[2]+b[4]===a[2])){
        const edge=Math.max(a[2],b[2]);ctx.fillRect(left,edge-2,right-left,4);
      }
    }
  }
  function start(canvas, images, selected) {
    if (!canvas || canvas.tagName !== "CANVAS") throw Error("Canvas required");
    canvas.width=W;canvas.height=H;
    const ctx=canvas.getContext("2d",{alpha:false});if(!ctx)throw Error("Canvas unavailable");
    let enabled=true, recording=false, fixed=selected==="cycle"?null:String(selected), startTime=performance.now(), timer=0;
    const keys=["2","4","6"];
    function frame() {
      if(!enabled)return;
      const sec=(performance.now()-startTime)/1000;
      const id=fixed??keys[Math.floor(sec/3)%3];
      draw(ctx,id,images,sec);
      canvas.dataset.configuration=id;
      canvas.dataset.artworkMode=professionalSets.has(images)?"professional":"geometry-fixture";
      timer=requestAnimationFrame(frame);
    }
    frame();
    return {
      choose(id){if(!fixtures[id] && id!=="cycle")throw Error("Unknown configuration");fixed=id==="cycle"?null:String(id);startTime=performance.now();/* Preserve the single scheduled animation loop; an extra frame() here multiplies requestAnimationFrame chains on every layout selection. */},
      stop(){enabled=false;cancelAnimationFrame(timer);},
      capture(){return new Promise((resolve,reject)=>canvas.toBlob(b=>b?resolve(b):reject(Error("Capture failed")),"image/png"));},
      async record(milliseconds=9400){
        if(!enabled||recording)throw Error("Resume playback before recording; only one recording at a time");
        if(typeof MediaRecorder!=="function"||typeof canvas.captureStream!=="function")throw Error("WebM capture unsupported by this browser");
        const prior=fixed;let stream,recorder,timeout;
        const professional=professionalSets.has(images);
        recording=true;fixed=professional?(prior??"6"):null;startTime=performance.now();
        try {
          stream=canvas.captureStream(15);
          const type=MediaRecorder.isTypeSupported("video/webm;codecs=vp9")?"video/webm;codecs=vp9":"video/webm";
          recorder=new MediaRecorder(stream,{mimeType:type});const parts=[];
          return await new Promise((resolve,reject)=>{
            recorder.ondataavailable=e=>{if(e.data.size)parts.push(e.data);};
            recorder.onerror=e=>reject(e.error||Error("Recording failed"));
            recorder.onstop=()=>{const blob=new Blob(parts,{type});blob.size?resolve(blob):reject(Error("Empty recording"));};
            recorder.start();timeout=setTimeout(()=>{if(recorder.state!=="inactive")recorder.stop();},professional?8000:Math.min(Math.max(milliseconds,500),15000));
          });
        } finally {
          clearTimeout(timeout);
          if(recorder&&recorder.state!=="inactive")try{recorder.stop();}catch{}
          stream?.getTracks().forEach(t=>t.stop());fixed=prior;startTime=performance.now();recording=false;
        }
      }
    };
  }
  window.AlphaAdvertisingRealEstate=Object.freeze({inventory,prepare,prepareProfessional,professionalBriefs,start,validate:()=>Object.values(fixtures).every(check)});
})();
