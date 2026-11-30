(() => {
  "use strict";
  const status = document.getElementById("review-status"), queue = document.getElementById("queue"), load = document.getElementById("load");
  const node = (tag, text) => { const e = document.createElement(tag); e.textContent = text; return e; };
  const privateMp4Header = bytes => bytes.byteLength >= 12 && new Uint8Array(bytes,4,4).every((v,i)=>v===[102,116,121,112][i]);
  // Bound the hosted response before buffering; never trust a length header alone.
  async function readPrivateHostedVideo(response, stillCurrent) {
    const max=16*1024*1024;
    const rawLength=response.headers.get("content-length");
    const declared=rawLength===null?null:Number(rawLength);
    if(!response.ok||response.headers.get("content-type")?.split(";")[0]!=="video/mp4"||!response.body
      ||(declared!==null&&(!Number.isSafeInteger(declared)||declared<12||declared>max))){
      await response.body?.cancel();throw Error("Invalid video response");
    }
    const reader=response.body.getReader(),parts=[];let total=0;
    try{
      while(true){
        if(!stillCurrent())throw Error("Selection changed");
        const {done,value}=await reader.read();
        if(done)break;
        total+=value.byteLength;
        if(total>max||(declared!==null&&total>declared))throw Error("Video size exceeded");
        parts.push(value);
      }
      if(total<12||(declared!==null&&total!==declared)||!stillCurrent())throw Error("Incomplete video");
      const bytes=new Uint8Array(total);let offset=0;
      for(const part of parts){bytes.set(part,offset);offset+=part.byteLength;}
      if(!privateMp4Header(bytes.buffer))throw Error("Invalid MP4 header");
      return bytes;
    }catch(e){await reader.cancel().catch(()=>{});throw e;}
    finally{reader.releaseLock();}
  }
  // Fixed fixture playback: only authenticated explicit operator action.
  const fictionalConfirm=document.getElementById("fictional-review-confirm"),fictionalLoad=document.getElementById("fictional-preview-load"),fictionalClear=document.getElementById("fictional-preview-clear"),fictionalPlayer=document.getElementById("fictional-preview-player"),fictionalStatus=document.getElementById("fictional-preview-status");
  if(fictionalConfirm&&fictionalLoad&&fictionalClear&&fictionalPlayer&&fictionalStatus){
    let url=null,epoch=0,loading=false;
    const expected="cac4bba8da33e7dba83538de5334fadecea568e46adb7562483d0a2ff832997a";
    function clear(){
      epoch++;fictionalPlayer.pause();fictionalPlayer.removeAttribute("src");fictionalPlayer.load();fictionalPlayer.hidden=true;
      if(url){URL.revokeObjectURL(url);url=null;}
      fictionalStatus.textContent="Private video cleared.";
    }
    const update=()=>{fictionalLoad.disabled=loading||!fictionalConfirm.checked;};
    fictionalConfirm.addEventListener("change",()=>{if(!fictionalConfirm.checked)clear();update();});
    fictionalClear.addEventListener("click",()=>{clear();update();});
    fictionalPlayer.addEventListener("loadedmetadata",()=>{
      if(url&&fictionalPlayer.currentSrc===url)fictionalStatus.textContent="Exact video verified and playable. Human visual review pending. HELD / NOT_SENT.";
    });
    fictionalPlayer.addEventListener("error",()=>{
      if(url&&fictionalPlayer.currentSrc===url){
        clear();fictionalStatus.textContent="Video verified, but the browser could not decode or play it. No delivery authorized.";
      }
    });
    window.addEventListener("pagehide",clear);
    fictionalLoad.addEventListener("click",async()=>{
      if(loading||!fictionalConfirm.checked)return;
      clear();const current=epoch;loading=true;update();
      const active=()=>epoch===current&&fictionalConfirm.checked;
      fictionalStatus.textContent="Retrieving and verifying the private hosted preview…";
      try{
        const s=await session();if(!active())return;
        const r=await fetch("/api/creators/operator-review/fictional-preview",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",signal:AbortSignal.timeout(60000),headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:"true"});
        if(r.headers.get("x-alpha-preview-sha256")!==expected){await r.body?.cancel();throw Error("Preview unavailable");}
        const bytes=await readPrivateHostedVideo(r,active);
        const hash=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes))).map(x=>x.toString(16).padStart(2,"0")).join("");
        if(hash!==expected||!active())throw Error("Preview mismatch");
        url=URL.createObjectURL(new Blob([bytes],{type:"video/mp4"}));fictionalPlayer.src=url;fictionalPlayer.hidden=false;
        fictionalStatus.textContent="Exact video verified; loading playback metadata. HELD / NOT_SENT.";fictionalPlayer.load();
      }catch{if(active()){clear();fictionalStatus.textContent="Preview unavailable or verification failed. No delivery authorized.";}}
      finally{loading=false;update();}
    });
    update();
  }
  // Review the exact CI artifact in memory. No upload or storage.
  const designedConfirm=document.getElementById("designed-review-confirm"),designedFile=document.getElementById("designed-review-file"),designedStore=document.getElementById("designed-review-store"),designedHosted=document.getElementById("designed-review-hosted"),designedClear=document.getElementById("designed-review-clear"),designedPlayer=document.getElementById("designed-review-player"),designedStatus=document.getElementById("designed-review-status");
  if(designedConfirm&&designedFile&&designedStore&&designedHosted&&designedClear&&designedPlayer&&designedStatus){
    const expected="46505cfd59e6a9a8cc0f09388196bfcb91e6e7fb44240a20987cafd359d2a3a4",expectedSize=88810;
    let url=null,epoch=0,loading=false,verifiedBytes=null,metadataVerified=false;
    function clearDesigned(){
      epoch++;verifiedBytes=null;metadataVerified=false;designedPlayer.pause();designedPlayer.removeAttribute("src");designedPlayer.load();designedPlayer.hidden=true;designedFile.value="";
      if(url){URL.revokeObjectURL(url);url=null;}
      designedStatus.textContent="Private preview cleared.";update();
    }
    const update=()=>{designedFile.disabled=loading||!designedConfirm.checked;designedHosted.disabled=loading||!designedConfirm.checked;designedStore.disabled=loading||!designedConfirm.checked||!verifiedBytes||!metadataVerified;};
    designedConfirm.addEventListener("change",()=>{if(!designedConfirm.checked)clearDesigned();update();});
    designedClear.addEventListener("click",()=>{clearDesigned();update();});
    window.addEventListener("pagehide",clearDesigned);
    designedPlayer.addEventListener("loadedmetadata",()=>{
      if(url&&designedPlayer.currentSrc===url){
        if(!Number.isFinite(designedPlayer.duration)||designedPlayer.videoWidth!==1920||designedPlayer.videoHeight!==1080||Math.abs(designedPlayer.duration-8)>0.1){clearDesigned();designedStatus.textContent="Unexpected video metadata.";return;}
        metadataVerified=true;update();designedStatus.textContent="Exact enhanced video verified. 1920 × 1080, 8 seconds. Human review pending. HELD / NOT_SENT.";
      }
    });
    designedPlayer.addEventListener("error",()=>{if(url){clearDesigned();designedStatus.textContent="Browser playback failed."; }});
    designedStore.addEventListener("click",async()=>{
      if(loading||!designedConfirm.checked||!verifiedBytes||!metadataVerified)return;
      const bytes=verifiedBytes,current=epoch;loading=true;update();
      const active=()=>epoch===current&&designedConfirm.checked&&metadataVerified;
      try{
        const s=await session();if(!active())return;
        const r=await fetch("/api/creators/operator-review/designed-preview-custody",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",signal:AbortSignal.timeout(15000),headers:{"Content-Type":"video/mp4","X-CSRF-TOKEN":s.csrfToken},body:bytes});
        if(!r.ok)throw Error("Private custody unavailable");
        const v=await r.json();
        if(v.previewSha256!==expected||v.bytes!==expectedSize||v.release!=="HELD"||v.delivery!=="NOT_SENT")throw Error("Custody mismatch");
        if(active())designedStatus.textContent="Exact fictional video stored privately. Load hosted demo to retrieve. HELD / NOT_SENT.";
      }catch{if(active())designedStatus.textContent="Private custody refused or not enabled; local review is still available.";}
      finally{loading=false;update();}
    });
    designedHosted.addEventListener("click",async()=>{
      if(loading||!designedConfirm.checked)return;
      clearDesigned();const current=epoch;loading=true;update();
      const active=()=>epoch===current&&designedConfirm.checked;
      try{
        const s=await session();if(!active())return;
        const r=await fetch("/api/creators/operator-review/designed-preview-hosted",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",signal:AbortSignal.timeout(15000),headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:"true"});
        if(!r.ok||r.headers.get("x-alpha-preview-sha256")!==expected||r.headers.get("content-length")!==String(expectedSize)){await r.body?.cancel();throw Error("Exact custody unavailable");}
        const bytes=await readPrivateHostedVideo(r,active);
        const hash=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes))).map(x=>x.toString(16).padStart(2,"0")).join("");
        if(bytes.byteLength!==expectedSize||hash!==expected||!active())throw Error("Video mismatch");
        verifiedBytes=bytes;metadataVerified=false;url=URL.createObjectURL(new Blob([bytes],{type:"video/mp4"}));designedPlayer.src=url;designedPlayer.hidden=false;designedStatus.textContent="Exact video fingerprint verified; checking playback metadata…";designedPlayer.load();
      }catch{if(active()){clearDesigned();designedStatus.textContent="Hosted preview unavailable. Use local verified review or seed private custody once.";}}
      finally{loading=false;update();}
    });
    designedFile.addEventListener("change",async()=>{
      if(loading||!designedConfirm.checked)return;
      const file=designedFile.files?.[0];clearDesigned();if(!file)return;
      const current=epoch;loading=true;update();
      const active=()=>epoch===current&&designedConfirm.checked;
      designedStatus.textContent="Checking operator access and exact file fingerprint…";
      try{
        await session();if(!active())return;
        const response=await fetch("/api/creators/operator-review/designed-preview-review",{credentials:"same-origin",cache:"no-store",redirect:"error",signal:AbortSignal.timeout(10000)});
        if(!response.ok)throw Error("Operator review unavailable.");
        const packet=await response.json();
        if(packet.previewSha256!==expected||packet.bytes!==expectedSize||packet.fictionalOnly!==true||packet.delivery!=="NOT_SENT"||packet.visualReview!=="PENDING"||file.size!==expectedSize||!active())throw Error("Exact review file required.");
        const bytes=await file.arrayBuffer();
        if(!privateMp4Header(bytes))throw Error("Invalid MP4.");
        const hash=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes))).map(x=>x.toString(16).padStart(2,"0")).join("");
        if(hash!==expected||!active())throw Error("Fingerprint mismatch.");
        verifiedBytes=bytes;metadataVerified=false;url=URL.createObjectURL(new Blob([bytes],{type:"video/mp4"}));designedPlayer.src=url;designedPlayer.hidden=false;designedStatus.textContent="Exact video fingerprint verified; checking playback metadata…";designedPlayer.load();
      }catch{if(active()){clearDesigned();designedStatus.textContent="Review refused: sign in as an authorized operator and select the exact verified demonstration MP4.";}}
      finally{loading=false;update();}
    });
    update();
  }
  let busy = false;
  async function session() {
    const r = await fetch("/api/auth/session", { credentials: "same-origin", cache: "no-store" });
    if (!r.ok) throw Error("Operator session unavailable.");
    const s = await r.json();
    if (!s.isAuthenticated || !s.csrfToken) throw Error("Sign in as an approved operator.");
    return s;
  }
  async function refresh() {
    if (busy) return;
    busy = true; load.disabled = true; queue.replaceChildren();
    try {
      await session();
      const r = await fetch("/api/creators/operator-review", { credentials: "same-origin", cache: "no-store" });
      if (!r.ok) throw Error("Creator review unavailable or operator access denied.");
      const rows = await r.json();
      if (!Array.isArray(rows)) throw Error("Invalid queue response.");
      status.textContent = rows.length + " application(s) awaiting registration or channel review.";
      for (const item of rows) {
        const section = document.createElement("section"); section.className = "profile";
        for (const [label, value] of [["Creator", item.displayName], ["Country", item.countryCode], ["Submitted channel", item.channelUrl], ["Receipt", item.receiptId], ["Privacy", item.privacyNoticeVersion], ["Terms", item.termsVersion], ["Authority", item.authorityStatus]]) section.append(node("p", label + ": " + String(value ?? "")));
        const check = label => { const wrap = node("label", label); const input = document.createElement("input"); input.type = "checkbox"; wrap.prepend(input); section.append(wrap, document.createElement("br")); return input; };
        if (item.status === "ACTIVE" && item.authorityStatus === "UNVERIFIED") {
          section.append(node("p", "Open the exact submitted channel on the legitimate platform. Independently observe the current ALPHA proof in the channel description. Do not accept a screenshot, password, or proof on another channel."));
          const label = node("label", "Observed ALPHA channel proof"); const code = document.createElement("input");
          code.type = "text"; code.maxLength = 38; code.autocomplete = "off"; label.append(code); section.append(label, document.createElement("br"));
          const control = check("I independently observed the current proof on the exact submitted channel and checked for duplicate channel claims.");
          const consent = check("I reviewed the current recorded privacy and terms consent.");
          const verify = node("button", "Verify channel control"); verify.type = "button"; verify.disabled = true;
          const update = () => { verify.disabled = !control.checked || !consent.checked || !/^ALPHA-[0-9A-F]{32}$/.test(code.value.trim()) || item.processingConsent !== true || item.termsAccepted !== true; };
          for (const element of [control, consent]) element.addEventListener("change", update);
          code.addEventListener("input", update);
          verify.addEventListener("click", async () => {
            if (busy || verify.disabled) return;
            busy = true; load.disabled = true; verify.disabled = true;
            try {
              const s = await session();
              const r = await fetch("/api/creators/operator-review/verify-channel", { method: "POST", credentials: "same-origin",
                headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": s.csrfToken },
                body: JSON.stringify({ receiptId: item.receiptId, creatorId: item.creatorId, observedCode: code.value.trim(), channelControlReviewed: control.checked, consentReviewed: consent.checked }) });
              if (!r.ok) throw Error("Verification refused. Check the exact channel, current proof and approval status.");
              const result = await r.json();
              if (result.authorityStatus !== "VERIFIED" || result.workspaceAuthorized !== true || result.commercialAuthorized !== false) throw Error("Unexpected verification result. Refresh.");
              section.remove(); status.textContent = "Channel control verified. Private profile is enabled; commercial rights remain unavailable.";
            } catch (e) { status.textContent = e.message; update(); }
            finally { busy = false; load.disabled = false; }
          });
          section.append(verify); queue.append(section); continue;
        }
        const profile = check("I have manually reviewed this creator profile.");
        const consent = check("I have reviewed the recorded required consent and terms.");
        const approve = node("button", "Approve registration only"); approve.type = "button"; approve.disabled = true;
        const update = () => { approve.disabled = !profile.checked || !consent.checked || item.processingConsent !== true || item.termsAccepted !== true; };
        profile.addEventListener("change", update); consent.addEventListener("change", update);
        approve.addEventListener("click", async () => {
          if (busy || approve.disabled) return;
          busy = true; load.disabled = true; approve.disabled = true;
          try {
            const s = await session();
            const r = await fetch("/api/creators/operator-review", { method: "POST", credentials: "same-origin",
              headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": s.csrfToken },
              body: JSON.stringify({ receiptId: item.receiptId, creatorId: item.creatorId, profileReviewed: profile.checked, consentReviewed: consent.checked }) });
            if (!r.ok) throw Error("Approval refused. Refresh and review the exact receipt.");
            const result = await r.json();
            if (result.status !== "ACTIVE" || result.workspaceAuthorized !== false) throw Error("Unexpected review result. Refresh.");
            section.remove(); status.textContent = "Registration approved. Channel verification and workspace access remain separate.";
          } catch (e) { status.textContent = e.message; update(); }
          finally { busy = false; load.disabled = false; }
        });
        section.append(approve); queue.append(section);
      }
    } catch (e) { status.textContent = e.message; }
    finally { busy = false; load.disabled = false; }
  }
  const inventoryLoad = document.getElementById("load-inventory");
  const inventoryQueue = document.getElementById("inventory-review-queue");
  const inventoryStatus = document.getElementById("inventory-review-status");
  const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const types = ["PRE_ROLL","MID_ROLL","POST_ROLL","LOWER_THIRD","PERIMETER_OVERLAY","CORNER_OVERLAY","ROTATING_OVERLAY","SPONSORED_SEGMENT"];
  function clearInventory() { inventoryQueue.replaceChildren(); }
  async function loadInventory() {
    if (busy) return;
    busy = true; load.disabled = true; inventoryLoad.disabled = true; clearInventory();
    try {
      await session();
      const response = await fetch("/api/creators/operator-review/inventory",{credentials:"same-origin",cache:"no-store",redirect:"error"});
      if (!response.ok) throw Error("Inventory review unavailable or access denied.");
      const result = await response.json();
      if (result.bookingAuthorized !== false || result.paymentAuthorized !== false || result.deliveryAuthorized !== false
          || !Array.isArray(result.items) || result.items.length > 50
          || new Set(result.items.map(x => x?.slotId)).size !== result.items.length
          || result.items.some(x => !x || ![x.slotId,x.creatorId,x.contentItemId,x.receiptId].every(v => guid.test(v))
              || x.isAvailable !== false || ![x.creatorName,x.channelUrl,x.contentTitle,x.contentType,x.slotType].every(v => typeof v === "string")
              || ![x.startSecond,x.durationSeconds].every(v => v === null || Number.isSafeInteger(v))))
        throw Error("Invalid inventory review response.");
      inventoryStatus.textContent = result.items.length + " unavailable slot(s) returned. No automatic activation.";
      for (const row of result.items) {
        const card = document.createElement("section"); card.className = "profile";
        for (const [label,value] of [["Creator",row.creatorName],["Channel",row.channelUrl],["Content",row.contentTitle],
          ["Format",row.slotType],["Start (seconds)",row.startSecond],["Duration (seconds)",row.durationSeconds],["Slot reference",row.slotId]])
          card.append(node("p",label+": "+String(value??"Not recorded")));
        const eligible = types.includes(row.slotType) && Number.isSafeInteger(row.startSecond) && row.startSecond>=0 && row.startSecond<=86400
          && Number.isSafeInteger(row.durationSeconds) && row.durationSeconds>=1 && row.durationSeconds<=3600;
        if (!eligible) {card.append(node("p","Incomplete or unsupported slot. Keep unavailable; request correction."));inventoryQueue.append(card);continue;}
        const checks = ["I independently confirmed the creator currently wants this exact slot available.",
          "I reviewed commercial content and placement rights.","I reviewed this slot's format, timing and capacity.",
          "I reviewed current consent and terms."].map(label=>{
            const wrap=node("label",label), input=document.createElement("input");input.type="checkbox";wrap.prepend(input);card.append(wrap,document.createElement("br"));return input;
          });
        const approve=node("button","Approve availability for future matching");approve.type="button";approve.disabled=true;
        const update=()=>{approve.disabled=!checks.every(x=>x.checked);};
        for(const input of checks)input.addEventListener("change",update);
        approve.addEventListener("click",async()=>{
          if(busy||approve.disabled||!card.isConnected)return;
          if(!window.confirm("Mark this reviewed slot available for future matching? No booking, payment or campaign delivery will be authorized."))return;
          busy=true;load.disabled=true;inventoryLoad.disabled=true;approve.disabled=true;
          try{
            const s=await session();
            const payload={slotId:row.slotId,creatorId:row.creatorId,contentItemId:row.contentItemId,receiptId:row.receiptId,
              contentTitle:row.contentTitle,channelUrl:row.channelUrl,slotType:row.slotType,startSecond:row.startSecond,durationSeconds:row.durationSeconds,
              creatorPermissionReviewed:checks[0].checked,rightsReviewed:checks[1].checked,inventoryFitReviewed:checks[2].checked,currentConsentReviewed:checks[3].checked};
            const r=await fetch("/api/creators/operator-review/inventory",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
              headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:JSON.stringify(payload)});
            if(!r.ok)throw Error("Review refused or no longer current.");
            const v=await r.json();
            if(v.slotId!==row.slotId||v.isAvailable!==true||v.existingPlacementsChanged!==false||v.bookingAuthorized!==false||v.paymentAuthorized!==false||v.deliveryAuthorized!==false)
              throw Error("Unexpected review receipt.");
            clearInventory();inventoryStatus.textContent="Availability reviewed and recorded. Reload the current queue before another decision.";
          }catch{clearInventory();inventoryStatus.textContent="Availability change not confirmed. Reload and review current records.";}
          finally{busy=false;load.disabled=false;inventoryLoad.disabled=false;}
        });
        card.append(approve);inventoryQueue.append(card);
      }
    }catch(e){clearInventory();inventoryStatus.textContent=e.message;}
    finally{busy=false;load.disabled=false;inventoryLoad.disabled=false;}
  }
  const placementInput=document.getElementById("invitation-placement"),previewButton=document.getElementById("invitation-preview");
  const invitationReview=document.getElementById("invitation-review"),invitationStatus=document.getElementById("invitation-review-status");
  placementInput?.addEventListener("input",()=>invitationReview.replaceChildren());
  previewButton?.addEventListener("click",async()=>{
    if(busy||!guid.test(placementInput.value.trim()))return;
    busy=true;previewButton.disabled=true;placementInput.disabled=true;invitationReview.replaceChildren();
    const placementId=placementInput.value.trim().toLowerCase();
    try{
      await session();
      const response=await fetch("/api/creators/operator-review/campaign-invitation?placementId="+encodeURIComponent(placementId),{credentials:"same-origin",cache:"no-store",redirect:"error"});
      if(!response.ok)throw Error("No currently eligible placement.");
      const result=await response.json(),row=result.placement;
      if(!row||row.placementId!==placementId||!/^[a-f0-9]{64}$/.test(result.digest)||result.bookingAuthorized!==false||result.paymentAuthorized!==false||result.deliveryAuthorized!==false)
        throw Error("Unexpected placement response.");
      const card=document.createElement("section");
      for(const [label,value] of [["Campaign",row.campaignName],["Content",row.contentTitle],["Slot",row.slotType],["Creator ID",row.creatorId],["Advertiser ID",row.advertiserId],["Start",row.startSecond],["Duration",row.durationSeconds]])
        card.append(node("p",label+": "+String(value??"Not recorded")));
      const checks=["I independently confirmed the advertiser permits sharing this exact invitation.","I confirmed permission to contact this creator through their workspace.","I reviewed this exact planned placement and its availability."].map(label=>{
        const wrap=node("label",label),input=document.createElement("input");input.type="checkbox";wrap.prepend(input);card.append(wrap,document.createElement("br"));return input;});
      const issue=node("button","Issue planning invitation");issue.type="button";issue.disabled=true;
      for(const input of checks)input.addEventListener("change",()=>{issue.disabled=!checks.every(x=>x.checked);});
      issue.addEventListener("click",async()=>{
        if(busy||!card.isConnected||issue.disabled||placementInput.value.trim().toLowerCase()!==placementId)return;
        if(!window.confirm("Issue this non-binding invitation to the verified creator's private workspace?"))return;
        busy=true;issue.disabled=true;previewButton.disabled=true;placementInput.disabled=true;
        try{
          const s=await session();
          const r=await fetch("/api/creators/operator-review/campaign-invitation",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:JSON.stringify({placementId,digest:result.digest,advertiserPermissionReviewed:checks[0].checked,creatorContactPermissionReviewed:checks[1].checked,placementReviewed:checks[2].checked})});
          if(!r.ok)throw Error("Invitation refused");
          const receipt=await r.json();
          if(receipt.placementId!==placementId||!guid.test(receipt.invitationId)||receipt.invitationRecorded!==true||receipt.bookingAuthorized!==false||receipt.paymentAuthorized!==false||receipt.deliveryAuthorized!==false)throw Error("Invalid receipt");
          invitationStatus.textContent="Invitation recorded: "+receipt.invitationId;
        }catch{invitationStatus.textContent="Invitation not confirmed. Reload exact placement before acting.";}
        finally{invitationReview.replaceChildren();busy=false;previewButton.disabled=false;placementInput.disabled=false;}
      });
      card.append(issue);invitationReview.append(card);invitationStatus.textContent="Review current placement and permissions.";
    }catch(e){invitationReview.replaceChildren();invitationStatus.textContent=e.message;}
    finally{busy=false;previewButton.disabled=false;placementInput.disabled=false;}
  });
  const compInvitation=document.getElementById("compensation-invitation"),compIllustration=document.getElementById("compensation-illustration");
  const compPreview=document.getElementById("compensation-preview"),compReview=document.getElementById("compensation-review"),compStatus=document.getElementById("compensation-status");
  const clearComp=()=>compReview?.replaceChildren();
  for(const input of [compInvitation,compIllustration])input?.addEventListener("input",clearComp);
  compPreview?.addEventListener("click",async()=>{
    if(busy||!guid.test(compInvitation.value.trim())||!guid.test(compIllustration.value.trim()))return;
    const invitationId=compInvitation.value.trim().toLowerCase(),illustrationId=compIllustration.value.trim().toLowerCase();
    const lock=locked=>{compPreview.disabled=locked;compInvitation.disabled=locked;compIllustration.disabled=locked;};
    busy=true;lock(true);clearComp();
    try{
      await session();
      const url="/api/creators/operator-review/compensation-proposal?invitationId="+encodeURIComponent(invitationId)+"&illustrationId="+encodeURIComponent(illustrationId);
      const r=await fetch(url,{credentials:"same-origin",cache:"no-store",redirect:"error"});
      if(!r.ok)throw Error("No current eligible compensation proposal.");
      const v=await r.json(),row=v.proposal;
      if(!row||row.invitationId!==invitationId||row.illustrationId!==illustrationId||!guid.test(row.creatorId)||
        !guid.test(row.placementId)||!guid.test(row.quoteVersionId)||!Number.isFinite(row.creatorAmount)||row.creatorAmount<=0||
        !/^[A-Z]{3}$/.test(row.currencyCode)||!/^[a-f0-9]{64}$/.test(v.digest)||v.paymentAuthorized!==false||v.deliveryAuthorized!==false)
        throw Error("Unexpected compensation response.");
      const card=document.createElement("section");
      for(const [label,value] of [["Creator",row.creatorId],["Placement",row.placementId],["Accepted quote version",row.quoteVersionId],["Proposed creator allocation",row.currencyCode+" "+String(row.creatorAmount)]])card.append(node("p",label+": "+value));
      const checks=["I reviewed the exact current Economics allocation and its currency.","I independently confirmed permission to share this proposal with the creator."].map(label=>{
        const wrap=node("label",label),input=document.createElement("input");input.type="checkbox";wrap.prepend(input);card.append(wrap,document.createElement("br"));return input;});
      const publish=node("button","Publish private compensation proposal");publish.type="button";publish.disabled=true;
      for(const input of checks)input.addEventListener("change",()=>{publish.disabled=!checks.every(x=>x.checked);});
      publish.addEventListener("click",async()=>{
        if(busy||publish.disabled||!card.isConnected||compInvitation.value.trim().toLowerCase()!==invitationId||compIllustration.value.trim().toLowerCase()!==illustrationId)return;
        if(!window.confirm("Publish this non-binding allocation? No payment, contract or delivery will be authorized."))return;
        busy=true;lock(true);publish.disabled=true;
        try{
          const s=await session();
          const response=await fetch("/api/creators/operator-review/compensation-proposal",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},
            body:JSON.stringify({invitationId,illustrationId,digest:v.digest,allocationReviewed:checks[0].checked,permissionToShareReviewed:checks[1].checked})});
          if(!response.ok)throw Error("Publication refused");
          const receipt=await response.json();
          if(receipt.invitationId!==invitationId||!guid.test(receipt.proposalId)||receipt.proposalRecorded!==true||receipt.paymentAuthorized!==false||receipt.deliveryAuthorized!==false)throw Error("Invalid receipt");
          compStatus.textContent="Compensation proposal recorded: "+receipt.proposalId;
        }catch{compStatus.textContent="Publication not confirmed. Reload the exact proposal before acting.";}
        finally{clearComp();busy=false;lock(false);}
      });
      card.append(publish);
      if(v.canRecordAgreementEvidence===true && v.allocationAcknowledged===true){
        const area=document.createElement("section");
        area.append(node("h3","Record separately signed agreement evidence"),node("p","Review the signed agreement outside this workspace. Record only its SHA-256 fingerprint. This is a human attestation, not electronic signature verification or payment authorization."));
        const label=node("label","Signed document SHA-256");const hash=document.createElement("input");hash.maxLength=64;hash.autocomplete="off";label.append(hash);area.append(label,document.createElement("br"));
        const reviewChecks=["I reviewed the signed agreement.","I reviewed the parties and exact placement scope.","I reviewed compensation and payment terms against this allocation.","I reviewed cancellation and commercial rights."].map(t=>{
          const wrap=node("label",t),input=document.createElement("input");input.type="checkbox";wrap.prepend(input);area.append(wrap,document.createElement("br"));return input;});
        const record=node("button","Record agreement evidence");record.type="button";record.disabled=true;
        const update=()=>{record.disabled=!/^[a-f0-9]{64}$/.test(hash.value.trim())||!reviewChecks.every(x=>x.checked);};
        hash.addEventListener("input",update);for(const input of reviewChecks)input.addEventListener("change",update);
        record.addEventListener("click",async()=>{
          if(busy||record.disabled||!card.isConnected||compInvitation.value.trim().toLowerCase()!==invitationId||compIllustration.value.trim().toLowerCase()!==illustrationId)return;
          if(!window.confirm("Record this human-reviewed signed document fingerprint? No payment or delivery is authorized."))return;
          busy=true;lock(true);record.disabled=true;
          try{
            const s=await session();
            const r=await fetch("/api/creators/operator-review/agreement-evidence",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
              headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},
              body:JSON.stringify({invitationId,illustrationId,digest:v.digest,documentSha256:hash.value.trim(),signedAgreementReviewed:reviewChecks[0].checked,partiesAndScopeReviewed:reviewChecks[1].checked,compensationAndPaymentTermsReviewed:reviewChecks[2].checked,cancellationAndRightsReviewed:reviewChecks[3].checked})});
            if(!r.ok)throw Error("Agreement evidence refused");
            const receipt=await r.json();
            if(!guid.test(receipt.agreementEvidenceId)||!guid.test(receipt.proposalId)||receipt.agreementEvidenceRecorded!==true||receipt.signatureVerifiedBySystem!==false||receipt.payable!==false||receipt.bookingAuthorized!==false||receipt.paymentAuthorized!==false||receipt.deliveryAuthorized!==false)throw Error("Unexpected receipt");
            compStatus.textContent="Agreement evidence recorded: "+receipt.agreementEvidenceId;
          }catch{compStatus.textContent="Evidence not confirmed. Reload the current allocation before acting.";}
          finally{clearComp();busy=false;lock(false);}
        });area.append(record);card.append(area);
      }
      compReview.append(card);compStatus.textContent="Review the proposed allocation.";
    }catch(e){clearComp();compStatus.textContent=e.message;}
    finally{busy=false;lock(false);}
  });
  window.addEventListener("pagehide",clearComp);
  const historyInput=document.getElementById("allocation-history-id"),historyPreview=document.getElementById("allocation-history-preview");
  const historyReview=document.getElementById("allocation-history-review"),historyStatus=document.getElementById("allocation-history-review-status");
  const clearHistory=()=>historyReview?.replaceChildren();
  historyInput?.addEventListener("input",clearHistory);
  historyPreview?.addEventListener("click",async()=>{
    if(busy||!guid.test(historyInput.value.trim()))return;
    const historyId=historyInput.value.trim().toLowerCase(),lock=locked=>{historyPreview.disabled=locked;historyInput.disabled=locked;};
    busy=true;lock(true);clearHistory();
    try{
      await session();
      const r=await fetch("/api/creators/operator-review/allocation-history?historyId="+encodeURIComponent(historyId),{credentials:"same-origin",cache:"no-store",redirect:"error"});
      if(!r.ok)throw Error("No current eligible allocation record.");
      const v=await r.json(),row=v.allocation;
      if(!row||row.historyId!==historyId||!guid.test(row.creatorId)||!guid.test(row.placementId)||!/^[A-Z]{3}$/.test(row.currencyCode)||
        ![row.contractedAmount,row.creatorAllocation,row.alphaAllocation,row.otherAllocation].every(n=>Number.isFinite(n)&&n>=0)||
        row.creatorAllocation<=0||! /^[a-f0-9]{64}$/.test(v.digest)||v.payable!==false||v.settlementVerified!==false)throw Error("Invalid allocation response.");
      const card=document.createElement("section"),money=n=>row.currencyCode+" "+String(n);
      for(const [label,value] of [["Campaign",row.campaignName],["Placement",row.placementId],["Creator",row.creatorId],["Historical contracted amount",money(row.contractedAmount)],
        ["Creator allocation",money(row.creatorAllocation)],["ALPHA allocation",money(row.alphaAllocation)],["Other authorized allocation",money(row.otherAllocation)],["Measurement as of",row.measurementAsOf]])
        card.append(node("p",label+": "+String(value)));
      const checks=["I reviewed the exact historical allocation and its lineage.","I confirmed permission to disclose the creator's allocation privately."].map(t=>{
        const wrap=node("label",t),input=document.createElement("input");input.type="checkbox";wrap.prepend(input);card.append(wrap,document.createElement("br"));return input;});
      const publish=node("button","Share creator allocation history");publish.type="button";publish.disabled=true;
      for(const input of checks)input.addEventListener("change",()=>{publish.disabled=!checks.every(x=>x.checked);});
      publish.addEventListener("click",async()=>{
        if(busy||!card.isConnected||publish.disabled||historyInput.value.trim().toLowerCase()!==historyId)return;
        if(!window.confirm("Share this historical creator allocation? No settlement or payable will be created."))return;
        busy=true;lock(true);publish.disabled=true;
        try{
          const s=await session();
          const r=await fetch("/api/creators/operator-review/allocation-history",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},
            body:JSON.stringify({historyId,digest:v.digest,allocationReviewed:checks[0].checked,permissionToShareReviewed:checks[1].checked})});
          if(!r.ok)throw Error("Sharing refused.");
          const receipt=await r.json();
          if(receipt.historyId!==historyId||!guid.test(receipt.publicationId)||receipt.shared!==true||receipt.payable!==false||receipt.settlementVerified!==false)throw Error("Unexpected receipt.");
          historyStatus.textContent="Historical allocation shared: "+receipt.publicationId;
        }catch{historyStatus.textContent="Sharing not confirmed. Reload the exact record before acting.";}
        finally{clearHistory();busy=false;lock(false);}
      });
      card.append(publish);historyReview.append(card);historyStatus.textContent="Review the current historical allocation.";
    }catch(e){clearHistory();historyStatus.textContent=e.message;}
    finally{busy=false;lock(false);}
  });
  window.addEventListener("pagehide",clearHistory);
  const settlementInput=document.getElementById("settlement-history-id"),settlementPreview=document.getElementById("settlement-preview");
  const settlementReview=document.getElementById("settlement-review"),settlementStatus=document.getElementById("settlement-status");
  const clearSettlement=()=>settlementReview?.replaceChildren();
  settlementInput?.addEventListener("input",clearSettlement);
  settlementPreview?.addEventListener("click",async()=>{
    if(busy||!guid.test(settlementInput.value.trim()))return;
    const historyId=settlementInput.value.trim().toLowerCase(),lock=locked=>{settlementInput.disabled=locked;settlementPreview.disabled=locked;};
    busy=true;lock(true);clearSettlement();
    try{
      await session();
      const response=await fetch("/api/creators/operator-review/settlement-evidence?historyId="+encodeURIComponent(historyId),{credentials:"same-origin",cache:"no-store",redirect:"error"});
      if(!response.ok)throw Error("No eligible current settlement record. Review the allocation and agreement evidence.");
      const v=await response.json(),row=v.settlement?.allocation;
      if(!row||row.historyId!==historyId||!guid.test(row.placementId)||!guid.test(v.settlement.agreementEvidenceId)||
        !Number.isFinite(row.creatorAllocation)||row.creatorAllocation<=0||!/^[A-Z]{3}$/.test(row.currencyCode)||
        !/^[a-f0-9]{64}$/.test(v.digest)||v.transferAuthorized!==false||v.providerVerified!==false||v.payable!==false||
        typeof v.existingEvidence!=="boolean")throw Error("Unexpected settlement response.");
      const card=document.createElement("section");for(const [label,value] of [["Campaign",row.campaignName],["Placement",row.placementId],
        ["Exact creator allocation",row.currencyCode+" "+String(row.creatorAllocation)],["Agreement evidence",v.settlement.agreementEvidenceId]])
        card.append(node("p",label+": "+String(value)));
      if(v.fulfillmentReview!=null){
        const evidence=v.fulfillmentReview;
        if(v.payableReviewRecorded!==true||!guid.test(evidence.reviewId)||!Number.isFinite(Date.parse(evidence.fulfilledAt))
          ||!Number.isFinite(Date.parse(evidence.recordedAt))||evidence.status!=="OPERATOR_REVIEW_RECORDED"
          ||evidence.deliveryIndependentlyVerified!==false)throw Error("Invalid fulfillment review evidence.");
        card.append(node("p","Operator-reviewed fulfillment date: "+new Date(evidence.fulfilledAt).toLocaleString()),
          node("p","Review recorded: "+new Date(evidence.recordedAt).toLocaleString()+" · "+evidence.reviewId),
          node("p","Human-reviewed evidence only; delivery is not independently verified."));
      }
      if(v.existingEvidence){card.append(node("p","A settlement evidence record already exists. Do not record or pay again; review any discrepancies separately."));
        if(guid.test(v.settlementEvidenceId))card.append(node("p","Original settlement evidence ID: "+v.settlementEvidenceId));
        settlementReview.append(card);settlementStatus.textContent="Existing evidence found.";return;}
      if(v.payableReviewEnabled===true && v.payableReviewRecorded!==true){
        if(v.payableReviewExists===true){
          card.append(node("p","Existing payable review evidence no longer matches. Resolve the discrepancy separately."));
          settlementReview.append(card);settlementStatus.textContent="Payable review requires correction.";return;
        }
        card.append(node("h3","Fulfillment and funding review"),node("p","Record reviewed evidence before settlement. This does not establish an accounting liability or authorize a transfer."));
        const field=(label,type,max)=>{const wrap=node("label",label),input=document.createElement("input");input.type=type;input.autocomplete="off";if(max)input.maxLength=max;wrap.append(input);card.append(wrap,document.createElement("br"));return input;};
        const fulfillment=field("Accepted fulfillment evidence SHA-256","text",64),funding=field("Received funding evidence SHA-256","text",64),fulfilled=field("Fulfillment date and time (local time)","datetime-local");
        fulfilled.step="1";
        const localHash=(label,target)=>{
          const wrap=node("label",label),file=document.createElement("input"),message=node("p","");
          file.type="file";wrap.append(file);card.append(wrap,message);
          let revision=0;
          target.addEventListener("input",()=>{revision++;});
          file.addEventListener("change",async()=>{
            const current=++revision,selected=file.files?.[0];
            if(!selected)return;
            if(busy||!card.isConnected||settlementInput.value.trim().toLowerCase()!==historyId){file.value="";return;}
            if(selected.size<1||selected.size>20*1024*1024){message.textContent="Choose a nonempty document no larger than 20 MiB.";file.value="";return;}
            message.textContent="Computing SHA-256 locally…";
            try{
              const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await selected.arrayBuffer())),x=>x.toString(16).padStart(2,"0")).join("");
              if(current!==revision||busy||!card.isConnected||settlementInput.value.trim().toLowerCase()!==historyId)return;
              target.value=digest;target.dispatchEvent(new Event("input"));
              message.textContent="Fingerprint prepared locally. No document uploaded; review the evidence before recording.";
            }catch{if(current===revision&&card.isConnected)message.textContent="Fingerprint unavailable. Enter the verified SHA-256 manually.";}
            finally{if(current===revision||file.files?.[0]===selected)file.value="";}
          });
        };
        localHash("Compute fingerprint of fulfillment evidence on this device (optional)",fulfillment);
        localHash("Compute fingerprint of funding evidence on this device (optional)",funding);
        const checks=["I reviewed completed and accepted fulfillment for this exact placement.","I reviewed receipt of the advertiser funds for this agreement.","I reviewed the agreed payment terms and exact creator allocation.","I checked for unresolved disputes, cancellations or refunds.","I checked that no prior payment has been made for this placement."].map(label=>{
          const wrap=node("label",label),input=document.createElement("input");input.type="checkbox";wrap.prepend(input);card.append(wrap,document.createElement("br"));return input;});
        const review=node("button","Record payable review evidence");review.type="button";review.disabled=true;
        const update=()=>{review.disabled=!/^[a-f0-9]{64}$/.test(fulfillment.value.trim())||!/^[a-f0-9]{64}$/.test(funding.value.trim())||!Number.isFinite(Date.parse(fulfilled.value))||Date.parse(fulfilled.value)>Date.now()||!checks.every(x=>x.checked);};
        for(const input of [fulfillment,funding,fulfilled])input.addEventListener("input",update);
        for(const input of checks)input.addEventListener("change",update);
        let evidenceRevision=0;for(const input of [fulfillment,funding,fulfilled,...checks]){input.addEventListener("input",()=>evidenceRevision++);input.addEventListener("change",()=>evidenceRevision++);}
        const reviewPayload=()=>({historyId,digest:v.digest,amount:row.creatorAllocation,currencyCode:row.currencyCode,fulfillmentSha256:fulfillment.value.trim(),fundingSha256:funding.value.trim(),fulfilledAt:new Date(fulfilled.value).toISOString(),fulfillmentAcceptedReviewed:checks[0].checked,fundingReceivedReviewed:checks[1].checked,paymentTermsReviewed:checks[2].checked,noDisputeReviewed:checks[3].checked,noPriorPaymentReviewed:checks[4].checked});
        review.addEventListener("click",async()=>{
          if(busy||review.disabled||!card.isConnected||settlementInput.value.trim().toLowerCase()!==historyId)return;
          if(!window.confirm("Record the human-reviewed fulfillment and funding evidence? This does not authorize payment."))return;
          const confirmed=JSON.stringify(reviewPayload()),revision=evidenceRevision;
          busy=true;lock(true);review.disabled=true;
          try{
            const s=await session();
            if(!card.isConnected||settlementInput.value.trim().toLowerCase()!==historyId||revision!==evidenceRevision||confirmed!==JSON.stringify(reviewPayload()))throw Error("Confirmed evidence changed.");
            const r=await fetch("/api/creators/operator-review/payable-review",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
              headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},
              body:confirmed});
            if(!r.ok)throw Error("Payable review refused.");
            const receipt=await r.json();
            if(receipt.historyId!==historyId||!guid.test(receipt.payableReviewId)||receipt.reviewRecorded!==true||receipt.liabilityVerified!==false||
              receipt.payable!==false||receipt.transferAuthorized!==false||receipt.providerVerified!==false)throw Error("Unexpected receipt.");
            settlementStatus.textContent="Payable review evidence recorded: "+receipt.payableReviewId+". Reload the current placement to continue.";
          }catch{settlementStatus.textContent="Payable review not confirmed. Reload the current record before acting.";}
          finally{clearSettlement();busy=false;lock(false);}
        });
        card.append(review);settlementReview.append(card);settlementStatus.textContent="Fulfillment and funding review required.";return;
      }
      if(v.payableReviewRecorded===true)card.append(node("p","Current payable review evidence recorded. No transfer is authorized."));
      const field=(label,type,max)=>{const wrap=node("label",label),input=document.createElement("input");input.type=type;input.autocomplete="off";if(max)input.maxLength=max;wrap.append(input);card.append(wrap,document.createElement("br"));return input;};
      const transfer=field("Provider-qualified transfer reference SHA-256","text",64),documentHash=field("Transfer evidence document SHA-256","text",64),completed=field("Completed transfer date and time (local time)","datetime-local");
      completed.step="1";
      const checks=["I independently reviewed completed campaign fulfillment.","I independently verified the correct creator recipient.","I reviewed an actual completed external transfer for the exact full amount and currency shown.","I checked the transfer has not been reversed or refunded.","I checked that this transfer and placement have not already been reconciled."].map(label=>{
        const wrap=node("label",label),input=document.createElement("input");input.type="checkbox";wrap.prepend(input);card.append(wrap,document.createElement("br"));return input;});
      const record=node("button","Record completed-transfer evidence");record.type="button";record.disabled=true;
      const update=()=>{record.disabled=!/^[a-f0-9]{64}$/.test(transfer.value.trim())||!/^[a-f0-9]{64}$/.test(documentHash.value.trim())||!Number.isFinite(Date.parse(completed.value))||Date.parse(completed.value)>Date.now()||!checks.every(x=>x.checked);};
      for(const input of [transfer,documentHash,completed])input.addEventListener("input",update);
      for(const input of checks)input.addEventListener("change",update);
      let evidenceRevision=0;for(const input of [transfer,documentHash,completed,...checks]){input.addEventListener("input",()=>evidenceRevision++);input.addEventListener("change",()=>evidenceRevision++);}
        const transferPayload=()=>({historyId,digest:v.digest,amount:row.creatorAllocation,currencyCode:row.currencyCode,transferReferenceSha256:transfer.value.trim(),evidenceDocumentSha256:documentHash.value.trim(),completedAt:new Date(completed.value).toISOString(),fulfillmentReviewed:checks[0].checked,recipientReviewed:checks[1].checked,completedTransferReviewed:checks[2].checked,noReversalReviewed:checks[3].checked,noDuplicateReviewed:checks[4].checked});
      record.addEventListener("click",async()=>{
        if(busy||record.disabled||!card.isConnected||settlementInput.value.trim().toLowerCase()!==historyId)return;
        if(!window.confirm("Record evidence of the external transfer already completed? This does not send money or independently verify the provider."))return;
        const confirmed=JSON.stringify(transferPayload()),revision=evidenceRevision;
        busy=true;lock(true);record.disabled=true;
        try{
          const s=await session();
          if(!card.isConnected||settlementInput.value.trim().toLowerCase()!==historyId||revision!==evidenceRevision||confirmed!==JSON.stringify(transferPayload()))throw Error("Confirmed evidence changed.");
          const r=await fetch("/api/creators/operator-review/settlement-evidence",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},
            body:confirmed});
          if(!r.ok)throw Error("Settlement evidence refused.");
          const receipt=await r.json();
          if(receipt.historyId!==historyId||!guid.test(receipt.settlementEvidenceId)||receipt.evidenceRecorded!==true||receipt.providerVerified!==false||
            receipt.transferAuthorized!==false||receipt.payable!==false)throw Error("Unexpected receipt.");
          settlementStatus.textContent="Operator-reviewed external transfer evidence recorded: "+receipt.settlementEvidenceId;
        }catch{settlementStatus.textContent="Evidence not confirmed. Do not send money or retry until the current record is reviewed.";}
        finally{clearSettlement();busy=false;lock(false);}
      });card.append(record);settlementReview.append(card);settlementStatus.textContent="Review exact settlement evidence.";
    }catch(e){clearSettlement();settlementStatus.textContent=e.message;}
    finally{busy=false;lock(false);}
  });
  window.addEventListener("pagehide",clearSettlement);
  const exceptionInput=document.getElementById("settlement-exception-id"),exceptionPreview=document.getElementById("settlement-exception-preview");
  const exceptionReview=document.getElementById("settlement-exception-review"),exceptionStatus=document.getElementById("settlement-exception-status");
  const clearException=()=>exceptionReview?.replaceChildren();
  exceptionInput?.addEventListener("input",clearException);
  exceptionPreview?.addEventListener("click",async()=>{
    if(busy||!guid.test(exceptionInput.value.trim()))return;
    const evidenceId=exceptionInput.value.trim().toLowerCase(),lock=locked=>{exceptionInput.disabled=locked;exceptionPreview.disabled=locked;};
    busy=true;lock(true);clearException();
    try{
      await session();
      const response=await fetch("/api/creators/operator-review/settlement-exception?evidenceId="+encodeURIComponent(evidenceId),{credentials:"same-origin",cache:"no-store",redirect:"error"});
      if(!response.ok)throw Error("Original settlement evidence unavailable.");
      const v=await response.json(),row=v.original;
      if(!row||row.evidenceId!==evidenceId||!guid.test(row.placementId)||!Number.isFinite(row.amount)||row.amount<=0||!/^[A-Z]{3}$/.test(row.currencyCode)||
        !/^[a-f0-9]{64}$/.test(row.originalDigest)||!Number.isFinite(Date.parse(row.transferAt))||typeof v.exceptionExists!=="boolean"||
        v.providerVerified!==false||v.refundAuthorized!==false||v.transferAuthorized!==false||v.payable!==false)throw Error("Unexpected original settlement response.");
      const card=document.createElement("section");
      for(const [label,value] of [["Original settlement evidence",row.evidenceId],["Placement",row.placementId],["Original allocation",row.currencyCode+" "+String(row.amount)],["Recorded transfer time",row.transferAt]])
        card.append(node("p",label+": "+String(value)));
      if(v.exceptionExists){card.append(node("p","Existing exception: "+String(v.exceptionStatus)+". Original record remains under review; no repeat payment or refund is authorized."));exceptionReview.append(card);exceptionStatus.textContent="Exception already recorded.";return;}
      if(v.exceptionStatus!=="NONE")throw Error("Unexpected exception status.");
      const reason=document.createElement("select");
      for(const [value,label] of [["FULL_REVERSAL_REPORTED","Reported full reversal"],["DISPUTE_REPORTED","Reported dispute"],["RECORD_CORRECTION_REQUIRED","Record correction required"]]){
        const opt=document.createElement("option");opt.value=value;opt.textContent=label;reason.append(opt);}
      const reasonLabel=node("label","Exception category");reasonLabel.append(reason);card.append(reasonLabel,document.createElement("br"));
      const field=(label,type,max)=>{const wrap=node("label",label),input=document.createElement("input");input.type=type;input.autocomplete="off";if(max)input.maxLength=max;wrap.append(input);card.append(wrap,document.createElement("br"));return input;};
      const hash=field("Exception evidence document SHA-256","text",64),observed=field("Observed date and time (local time)","datetime-local");observed.step="1";
      const checks=["I reviewed the exact original transfer evidence.","I independently reviewed supporting evidence for this reported exception.","I confirm the record must remain under review without authorizing a refund, repeat payment or payable balance."].map(label=>{
        const wrap=node("label",label),input=document.createElement("input");input.type="checkbox";wrap.prepend(input);card.append(wrap,document.createElement("br"));return input;});
      const record=node("button","Record settlement exception");record.type="button";record.disabled=true;
      const update=()=>{record.disabled=!/^[a-f0-9]{64}$/.test(hash.value.trim())||!Number.isFinite(Date.parse(observed.value))||Date.parse(observed.value)<Date.parse(row.transferAt)||Date.parse(observed.value)>Date.now()||!checks.every(x=>x.checked);};
      for(const input of [hash,observed])input.addEventListener("input",update);
      for(const input of checks)input.addEventListener("change",update);
      record.addEventListener("click",async()=>{
        if(busy||record.disabled||!card.isConnected||exceptionInput.value.trim().toLowerCase()!==evidenceId)return;
        if(!window.confirm("Record this exception against the original settlement? No refund or payment will be initiated."))return;
        busy=true;lock(true);record.disabled=true;
        try{
          const s=await session();
          const r=await fetch("/api/creators/operator-review/settlement-exception",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:JSON.stringify({evidenceId,originalDigest:row.originalDigest,
              documentSha256:hash.value.trim(),reason:reason.value,observedAt:new Date(observed.value).toISOString(),originalTransferReviewed:checks[0].checked,
              exceptionEvidenceReviewed:checks[1].checked,confirmHold:checks[2].checked})});
          if(!r.ok)throw Error("Exception refused.");
          const receipt=await r.json();
          if(receipt.evidenceId!==evidenceId||!guid.test(receipt.exceptionId)||receipt.status!==reason.value||receipt.holdRecorded!==true||receipt.providerVerified!==false||
            receipt.refundAuthorized!==false||receipt.transferAuthorized!==false||receipt.payable!==false)throw Error("Unexpected receipt.");
          exceptionStatus.textContent="Settlement exception recorded: "+receipt.exceptionId+". No repeat payment or refund authorized.";
        }catch{exceptionStatus.textContent="Exception not confirmed. Reload original evidence before acting.";}
        finally{clearException();busy=false;lock(false);}
      });
      card.append(record);exceptionReview.append(card);exceptionStatus.textContent="Review the original settlement and exception evidence.";
    }catch(e){clearException();exceptionStatus.textContent=e.message;}
    finally{busy=false;lock(false);}
  });
  window.addEventListener("pagehide",clearException);
  const fulfillHandoff=document.getElementById("fulfillment-handoff"),fulfillIllustration=document.getElementById("fulfillment-illustration");
  const fulfillPreview=document.getElementById("fulfillment-preview"),fulfillReview=document.getElementById("fulfillment-review"),fulfillStatus=document.getElementById("fulfillment-status");
  let stopFulfillmentSync=()=>{};
  const privateVideoUrls=new Set();
  const clearPrivateVideos=()=>{for(const url of privateVideoUrls)URL.revokeObjectURL(url);privateVideoUrls.clear();};
  const clearFulfill=()=>{stopFulfillmentSync();stopFulfillmentSync=()=>{};clearPrivateVideos();fulfillReview?.replaceChildren();};
  const fulfillmentLoad=document.getElementById("fulfillment-load"),fulfillmentJobs=document.getElementById("fulfillment-jobs");
  const queueSearch=node("input", "");queueSearch.type="search";queueSearch.maxLength=80;queueSearch.placeholder="Find handoff or placement reference";queueSearch.setAttribute("aria-label","Find planned fulfillment job");
  const queueFilter=node("select", "");queueFilter.setAttribute("aria-label","Filter compensation reference status");
  for(const [value,label] of [["ALL","All planned jobs"],["PROPOSAL_REFERENCE_RECORDED","Compensation reference recorded"],["PROPOSAL_REFERENCE_NOT_FOUND","Compensation reference missing"]]){const option=node("option",label);option.value=value;queueFilter.append(option);}
  const queueCount=node("p", "");queueCount.setAttribute("role","status");
  const queueControls=node("div", "");queueControls.hidden=true;queueControls.append(queueSearch,queueFilter,queueCount);fulfillmentJobs?.before(queueControls);
  const filterFulfillmentJobs=()=>{const q=queueSearch.value.trim().toLowerCase();const cards=Array.from(fulfillmentJobs.children);let visible=0;for(const card of cards){card.hidden=!(card.dataset.reference||"").includes(q)||(queueFilter.value!=="ALL"&&card.dataset.proposalStatus!==queueFilter.value);if(!card.hidden)visible++;}queueCount.textContent=visible+" of "+cards.length+" loaded jobs shown"+(cards.length===50?" (latest 50 only).":".");};
  queueSearch.addEventListener("input",filterFulfillmentJobs);queueFilter.addEventListener("change",filterFulfillmentJobs);
  let queueEpoch=0;
  const resetFulfillmentJobs=()=>{queueEpoch++;fulfillmentJobs?.replaceChildren();queueControls.hidden=true;queueSearch.value="";queueFilter.value="ALL";queueCount.textContent="";};
  fulfillmentLoad?.addEventListener("click",async()=>{
    if(busy)return;
    busy=true;fulfillmentLoad.disabled=true;resetFulfillmentJobs();clearFulfill();const current=queueEpoch;
    try{
      await session();if(current!==queueEpoch)return;
      const zero="00000000-0000-0000-0000-000000000000";
      const response=await fetch("/api/creators/operator-review/fulfillment-manifest?queue=true&handoffId="+zero+"&illustrationId="+zero,{credentials:"same-origin",cache:"no-store",redirect:"error"});
      if(!response.ok)throw Error("Planned fulfillment queue unavailable.");
      const data=await response.json();if(current!==queueEpoch)return;
      if(!Array.isArray(data.jobs)||data.jobs.length>50||data.release!=="HELD"||data.delivery!=="NOT_SENT"||data.dispatchAuthorized!==false||data.paymentAuthorized!==false)throw Error("Invalid fulfillment queue.");
      for(const job of data.jobs){
        if(!job||!guid.test(job.handoffId)||!guid.test(job.placementId)||!Number.isFinite(Date.parse(job.recordedAt))
            ||!["PROPOSAL_REFERENCE_RECORDED","PROPOSAL_REFERENCE_NOT_FOUND"].includes(job.status)
            ||(job.status==="PROPOSAL_REFERENCE_RECORDED"?!guid.test(job.illustrationId):job.illustrationId!=null))throw Error("Invalid planned handoff.");
      }
      if(new Set(data.jobs.map(job=>job.handoffId.toLowerCase())).size!==data.jobs.length)throw Error("Duplicate planned handoff.");
      for(const job of data.jobs){
        const item=node("section","");item.dataset.reference=(job.handoffId+" "+job.placementId+" "+(job.illustrationId||"")).toLowerCase();item.dataset.proposalStatus=job.status;
        item.append(node("p","Placement "+job.placementId+" · "+new Date(job.recordedAt).toLocaleString()),node("p","Handoff "+job.handoffId));
        item.append(node("p",job.illustrationId?"Compensation reference recorded — current eligibility not yet verified.":"Compensation reference not found."));
        const select=node("button","Select for fulfillment review");select.type="button";select.disabled=!job.illustrationId;
        select.addEventListener("click",()=>{
          if(busy||!item.isConnected||!job.illustrationId)return;
          clearFulfill();fulfillHandoff.value=job.handoffId;fulfillIllustration.value=job.illustrationId;
          fulfillStatus.textContent="Planned references selected. Prepare the manifest to verify current eligibility.";
          fulfillPreview.focus();
        });item.append(select);fulfillmentJobs.append(item);
      }
      queueControls.hidden=false;filterFulfillmentJobs();
      const missing=data.jobs.filter(job=>job.status==="PROPOSAL_REFERENCE_NOT_FOUND").length;
      fulfillStatus.textContent=data.jobs.length+" planned handoff(s); "+missing+" without a recorded compensation reference. Select a recorded reference for current verification.";
    }catch(e){if(current===queueEpoch){resetFulfillmentJobs();fulfillStatus.textContent=e.message;}}
    finally{busy=false;fulfillmentLoad.disabled=false;}
  });
  window.addEventListener("pagehide",resetFulfillmentJobs);
  for(const input of [fulfillHandoff,fulfillIllustration])input?.addEventListener("input",clearFulfill);
  fulfillPreview?.addEventListener("click",async()=>{
    if(busy||!guid.test(fulfillHandoff.value.trim())||!guid.test(fulfillIllustration.value.trim()))return;
    const handoffId=fulfillHandoff.value.trim().toLowerCase(),illustrationId=fulfillIllustration.value.trim().toLowerCase();
    busy=true;fulfillPreview.disabled=true;fulfillHandoff.disabled=true;fulfillIllustration.disabled=true;clearFulfill();
    try{
      await session();
      const r=await fetch("/api/creators/operator-review/fulfillment-manifest?handoffId="+encodeURIComponent(handoffId)+"&illustrationId="+encodeURIComponent(illustrationId),{credentials:"same-origin",cache:"no-store",redirect:"error"});
      if(!r.ok)throw Error("Current handoff or agreement evidence unavailable.");
      const packet=await r.json(),m=packet.manifest;
      if(!m||!/^[a-f0-9]{64}$/.test(packet.manifestSha256)||typeof packet.factorySubmissionEnabled!=="boolean"||typeof packet.factoryArtworkEnabled!=="boolean"||typeof packet.factoryArtworkTransferEnabled!=="boolean"||m.schema!=="alpha-creator-fulfillment-preparation/v1"||m.handoffId!==handoffId||m.status!=="PREPARATION_ONLY"||m.delivery!=="NOT_SENT"||
        m.fundingVerified!==false||m.bookingAuthorized!==false||m.paymentAuthorized!==false||m.deliveryAuthorized!==false||m.factoryDispatchAuthorized!==false||
        ![m.placementId,m.campaignId,m.creatorId,m.slotId,m.candidateId,m.agreementEvidenceId].every(x=>guid.test(x))||
        ![m.imageSha256,m.handoffSha256,m.agreementEvidenceSha256].every(x=>/^[a-f0-9]{64}$/.test(x)))throw Error("Invalid preparation manifest.");
      const card=document.createElement("section");
      for(const [label,value] of [["Placement",m.placementId],["Creator",m.creatorId],["Artwork fingerprint",m.imageSha256],["Agreement evidence",m.agreementEvidenceId],["Delivery",m.delivery]])
        card.append(node("p",label+": "+value));
      const download=node("button","Export private preparation JSON");download.type="button";
      download.addEventListener("click",()=>{
        if(busy||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
        const url=URL.createObjectURL(new Blob([JSON.stringify(m,null,2)+"\n"],{type:"application/json"}));
        const a=document.createElement("a");a.href=url;a.download="alpha-fulfillment-"+handoffId+".json";a.click();URL.revokeObjectURL(url);
        clearFulfill();fulfillStatus.textContent="Preparation manifest export requested. No delivery or dispatch authorized.";
      });
      const wireDownload=node("button","Export exact Factory manifest wire");wireDownload.type="button";
      wireDownload.addEventListener("click",async()=>{
        if(busy||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
        busy=true;wireDownload.disabled=true;
        try{
          const bytes=new TextEncoder().encode(JSON.stringify(m));
          const actual=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),v=>v.toString(16).padStart(2,"0")).join("");
          if(actual!==packet.manifestSha256||!card.isConnected)throw Error("Wire mismatch");
          const url=URL.createObjectURL(new Blob([bytes],{type:"application/json"}));
          const link=document.createElement("a");link.href=url;link.download="alpha-factory-wire-"+handoffId+".json";link.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
          fulfillStatus.textContent="Exact verified manifest export requested for private operator custody.";
        }catch{fulfillStatus.textContent="Exact wire export refused; manifest fingerprint could not be reproduced.";}
        finally{busy=false;wireDownload.disabled=false;}
      });
      card.append(download,wireDownload);
      if(packet.factorySubmissionEnabled){
        const submit=node("button","Submit held job metadata to Factory");submit.type="button";
        const admission=node("button","Check existing Factory admission (read only)");admission.type="button";
        const admissionStatus=node("p","");admissionStatus.setAttribute("role","status");
        admission.addEventListener("click",async()=>{
          if(busy||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
          busy=true;admission.disabled=true;submit.disabled=true;fulfillPreview.disabled=true;fulfillHandoff.disabled=true;fulfillIllustration.disabled=true;
          admissionStatus.textContent="Checking existing held admission…";
          try{
            const s=await session();
            const response=await fetch("/api/creators/operator-review/factory-submission",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
              headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},
              body:JSON.stringify({handoffId,illustrationId,manifestSha256:packet.manifestSha256,confirmHeldMetadataOnly:true,readOnlyAdmission:true})});
            if(!response.ok)throw Error("Existing admission not confirmed.");
            const a=await response.json();
            if(a.schema!=="alpha.henry-ford.held-job-admission.v1"||a.handoffId!==handoffId||a.placementId!==m.placementId||
              a.manifestSha256!==packet.manifestSha256||a.status!=="HELD_METADATA_ONLY"||a.release!=="HELD"||a.delivery!=="NOT_SENT"||
              a.renderAuthorized!==false||a.dispatchAuthorized!==false||a.paymentAuthorized!==false||!Number.isFinite(Date.parse(a.admittedAt)))throw Error("Unexpected admission receipt.");
            if(card.isConnected){admissionStatus.textContent="Existing exact held admission confirmed: "+new Date(a.admittedAt).toLocaleString()+". Continue private artwork handling. No render or delivery authorized.";submit.textContent="Held metadata already admitted";submit.disabled=true;}
          }catch{if(card.isConnected)admissionStatus.textContent="Existing admission could not be confirmed. No new submission was requested. Review current manifest and Factory availability.";submit.disabled=false;}
          finally{busy=false;admission.disabled=false;fulfillPreview.disabled=false;fulfillHandoff.disabled=false;fulfillIllustration.disabled=false;}
        });
        submit.addEventListener("click",async()=>{
          if(submit.disabled||busy||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
          if(!window.confirm("Send only this exact preparation metadata to the existing staging Factory? No artwork, rendering, payment or delivery is authorized."))return;
          busy=true;submit.disabled=true;download.disabled=true;fulfillPreview.disabled=true;fulfillHandoff.disabled=true;fulfillIllustration.disabled=true;
          try{
            const s=await session();
            const response=await fetch("/api/creators/operator-review/factory-submission",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
              headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:JSON.stringify({handoffId,illustrationId,manifestSha256:packet.manifestSha256,confirmHeldMetadataOnly:true})});
            if(!response.ok)throw Error("Admission not confirmed.");
            const a=await response.json();
            if(a.schema!=="alpha.henry-ford.held-job-admission.v1"||a.handoffId!==handoffId||a.placementId!==m.placementId||
              a.manifestSha256!==packet.manifestSha256||a.status!=="HELD_METADATA_ONLY"||a.release!=="HELD"||a.delivery!=="NOT_SENT"||
              a.renderAuthorized!==false||a.dispatchAuthorized!==false||a.paymentAuthorized!==false)throw Error("Unexpected admission receipt.");
            fulfillStatus.textContent="Factory metadata admission confirmed: "+a.placementId+". HELD / NOT_SENT.";
          }catch{fulfillStatus.textContent="Factory admission not confirmed. Reload the exact manifest before retrying.";}
          finally{clearFulfill();busy=false;fulfillPreview.disabled=false;fulfillHandoff.disabled=false;fulfillIllustration.disabled=false;}
        });
        card.append(admission,admissionStatus,submit);
      }
      if(packet.factoryArtworkEnabled){
        const artwork=node("button","Retrieve admitted private PNG");artwork.type="button";
        artwork.addEventListener("click",async()=>{
          if(busy||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
          if(!window.confirm("Retrieve the exact admitted artwork for authorized private handling only? Do not upload or distribute it publicly."))return;
          busy=true;artwork.disabled=true;download.disabled=true;fulfillPreview.disabled=true;fulfillHandoff.disabled=true;fulfillIllustration.disabled=true;
          try{
            const s=await session();
            const response=await fetch("/api/creators/operator-review/factory-artwork",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
              headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:JSON.stringify({handoffId,illustrationId,manifestSha256:packet.manifestSha256,confirmPrivateArtworkHandling:true})});
            if(!response.ok||response.headers.get("content-type")!=="image/png")throw Error("Artwork unavailable.");
            const blob=await response.blob();
            if(blob.size<33||blob.size>16000000||!card.isConnected)throw Error("Artwork unavailable.");
            const actual=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await blob.arrayBuffer())),b=>b.toString(16).padStart(2,"0")).join("");
            if(actual!==m.imageSha256||!card.isConnected)throw Error("Artwork fingerprint mismatch.");
            const url=URL.createObjectURL(blob),a=document.createElement("a");a.href=url;a.download="alpha-private-"+m.candidateId+".png";a.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
            fulfillStatus.textContent="Private artwork export requested. No rendering or distribution authorized.";
          }catch{fulfillStatus.textContent="Artwork retrieval refused or unavailable. Confirm current admission and approval.";}
          finally{clearFulfill();busy=false;fulfillPreview.disabled=false;fulfillHandoff.disabled=false;fulfillIllustration.disabled=false;}
        });
        card.append(artwork);
      }
      if(packet.factoryArtworkTransferEnabled){
        const transfer=node("button","Transfer exact private PNG to Factory");transfer.type="button";
        transfer.addEventListener("click",async()=>{
          if(busy||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
          if(!window.confirm("Store this exact admitted PNG in the separately authorized private staging Factory custody ledger? No rendering, publishing, or payment is authorized."))return;
          busy=true;transfer.disabled=true;download.disabled=true;fulfillPreview.disabled=true;fulfillHandoff.disabled=true;fulfillIllustration.disabled=true;
          try{
            const s=await session();
            const response=await fetch("/api/creators/operator-review/factory-artwork",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
              headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:JSON.stringify({handoffId,illustrationId,manifestSha256:packet.manifestSha256,confirmPrivateArtworkHandling:true,transferToFactory:true})});
            if(!response.ok)throw Error("Custody not confirmed.");
            const r=await response.json();
            if(r.schema!=="alpha.henry-ford.held-artwork-custody.v1"||r.placementId!==m.placementId||r.handoffId!==handoffId||
              r.manifestSha256!==packet.manifestSha256||r.imageSha256!==m.imageSha256||r.imageWidth!==m.imageWidth||r.imageHeight!==m.imageHeight||
              r.status!=="HELD_ARTWORK_STORED"||r.release!=="HELD"||r.delivery!=="NOT_SENT"||
              r.renderAuthorized!==false||r.dispatchAuthorized!==false||r.paymentAuthorized!==false)throw Error("Unexpected custody receipt.");
            fulfillStatus.textContent="Private Factory artwork custody confirmed. HELD / NOT_SENT.";
          }catch{fulfillStatus.textContent="Factory custody not confirmed. Review the exact current admission before retrying.";}
          finally{clearFulfill();busy=false;fulfillPreview.disabled=false;fulfillHandoff.disabled=false;fulfillIllustration.disabled=false;}
        });
        card.append(transfer);
      }
      if(packet.factorySubmissionEnabled){
        const refresh=node("button","Refresh private render status");refresh.type="button";
        const results=node("div","");
        const watch=node("button","Synchronize scheduled render status");watch.type="button";
        const stopWatch=node("button","Stop synchronization");stopWatch.type="button";stopWatch.disabled=true;
        const syncStatus=node("p","");syncStatus.setAttribute("role","status");
        const autoLabel=node("label",""),autoRetrieve=document.createElement("input");autoRetrieve.type="checkbox";
        autoLabel.append(autoRetrieve,document.createTextNode(" Automatically retrieve one exact newly ready single-placement video during this synchronization (private operator review only)."));
        autoLabel.hidden=packet.factoryPrivateVideoEnabled!==true||packet.factoryVisualReviewEnabled!==true;
        let remaining=0,timer=null,watching=false,autoAttempted=false,syncEpoch=0,autoAbort=null,statusAbort=null;
        const current=()=>card.isConnected&&fulfillHandoff.value.trim().toLowerCase()===handoffId&&fulfillIllustration.value.trim().toLowerCase()===illustrationId;
        const stop=message=>{watching=false;remaining=0;syncEpoch++;if(statusAbort){statusAbort.abort();statusAbort=null;}if(autoAbort){autoAbort.abort();autoAbort=null;}if(timer!==null)clearTimeout(timer);timer=null;watch.disabled=false;stopWatch.disabled=true;autoRetrieve.disabled=false;if(message)syncStatus.textContent=message;};
        stopFulfillmentSync=()=>stop("");
        stopWatch.addEventListener("click",()=>stop("Synchronization stopped."));
        const readStatus=async()=>{
          if(busy||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
          busy=true;refresh.disabled=true;watch.disabled=true;clearPrivateVideos();results.replaceChildren();
          let pending=false,automaticTask=null;const readEpoch=syncEpoch;
          const controller=new AbortController();statusAbort=controller;
          const statusActive=()=>current()&&syncEpoch===readEpoch&&!controller.signal.aborted;
          try{
            const s=await session();if(!statusActive())return;
            const response=await fetch("/api/creators/operator-review/factory-render-status",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",signal:AbortSignal.any([controller.signal,AbortSignal.timeout(30000)]),
              headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:JSON.stringify({handoffId,illustrationId,manifestSha256:packet.manifestSha256,confirmHeldMetadataOnly:true})});
            if(!response.ok)throw Error("Status unavailable.");
            const r=await response.json();
            if(!statusActive())return;
            if(r.schema!=="alpha.henry-ford.held-render-status.v1"||r.placementId!==m.placementId||r.handoffId!==handoffId||
              r.manifestSha256!==packet.manifestSha256||r.release!=="HELD"||r.delivery!=="NOT_SENT"||r.dispatchAuthorized!==false||
              r.visualQa!=="HUMAN_REVIEW_PENDING"||!Array.isArray(r.results)||r.results.length>20)throw Error("Status invalid.");
            for(const row of r.results){
              if(!["SCHEDULE_RECORDED","CLAIMED_OUTCOME_UNCONFIRMED","PRIVATE_PREVIEW_READY","REVIEW_REQUIRED","FAILED_OR_INCOMPLETE"].includes(row.status)||!/^[a-f0-9]{64}$/.test(row.specSha256))throw Error("Status invalid.");
            }
            pending=r.results.length>0&&r.results.every(row=>["SCHEDULE_RECORDED","CLAIMED_OUTCOME_UNCONFIRMED"].includes(row.status));
            const savedReviews=new Map();
            if(packet.factoryVisualReviewEnabled===true && r.recordedVisualReviews!==undefined){
              if(!Array.isArray(r.recordedVisualReviews)||r.recordedVisualReviews.length>20)throw Error("Invalid saved visual review records.");
              for(const saved of r.recordedVisualReviews){
                const exact=r.results.filter(row=>row.specSha256===saved.specSha256&&row.previewSha256===saved.previewSha256);
                if(!guid.test(saved.reviewId)||!Number.isFinite(Date.parse(saved.recordedAt))||savedReviews.has(saved.specSha256)
                    ||exact.length!==1||!["VISUAL_ACCEPTED","REVISION_REQUESTED"].includes(saved.decision)
                    ||(saved.decision==="VISUAL_ACCEPTED"&&exact[0].status!=="PRIVATE_PREVIEW_READY"))throw Error("Invalid saved visual review record.");
                savedReviews.set(saved.specSha256,saved);
              }
            }
            results.append(node("p",r.results.length? "Stored private Factory status — "+savedReviews.size+" matching human review record(s).":"No private render schedule recorded."));
            for(const row of r.results){
              const item=node("div","");
              item.append(node("p",row.status+" · "+row.specSha256.slice(0,16)+"… · HELD / NOT_SENT"));
              const saved=savedReviews.get(row.specSha256);
              if(saved){
                item.append(node("p","Recorded human decision: "+saved.decision+" · "+new Date(saved.recordedAt).toLocaleString()));
                item.append(node("p","Review reference: "+saved.reviewId+". This exact preview remains HELD / NOT_SENT."));
                if(saved.decision==="REVISION_REQUESTED")item.append(node("p","A new preview is required before another review."));
              }
              if(packet.factoryVisualReviewEnabled===true&&["PRIVATE_PREVIEW_READY","REVIEW_REQUIRED"].includes(row.status)&&/^[a-f0-9]{64}$/.test(row.previewSha256)){
                item.append(node("p","Exact preview SHA-256: "+row.previewSha256));
                const videoFile=document.createElement("input");videoFile.type="file";videoFile.accept="video/mp4,.mp4";
                const videoLabel=node("label","Open an authorized private Factory MP4 copy locally (optional; no upload)");videoLabel.append(videoFile);
                const video=document.createElement("video");video.controls=true;video.preload="metadata";video.hidden=true;video.style.maxWidth="100%";
                const videoStatus=node("p","");videoStatus.setAttribute("role","status");
                let videoUrl=null,videoEpoch=0;
                const clearVideo=()=>{video.pause();video.removeAttribute("src");video.load();video.hidden=true;if(videoUrl){URL.revokeObjectURL(videoUrl);privateVideoUrls.delete(videoUrl);videoUrl=null;}};
                video.addEventListener("loadedmetadata",()=>{
                  if(!videoUrl||!item.isConnected||!current())return;
                  if(!Number.isFinite(video.duration)||video.duration<=0||video.videoWidth<1||video.videoHeight<1){clearVideo();videoStatus.textContent="Verified video has invalid playback metadata.";return;}
                  videoStatus.textContent="Exact private preview fingerprint matched; browser metadata loaded ("+video.videoWidth+" × "+video.videoHeight+", "+video.duration.toFixed(2)+" s). Play to review; delivery remains held.";
                });
                video.addEventListener("error",()=>{if(videoUrl){clearVideo();videoStatus.textContent="Verified video could not be decoded by this browser.";}});
                videoFile.addEventListener("change",async()=>{
                  const version=++videoEpoch,selected=videoFile.files?.[0];clearVideo();
                  if(!selected)return;
                  if(busy||!item.isConnected||!current()||selected.size<12||selected.size>128*1024*1024){videoStatus.textContent="Select an authorized nonempty MP4 no larger than 128 MiB.";videoFile.value="";return;}
                  busy=true;videoFile.disabled=true;videoStatus.textContent="Verifying exact local video…";
                  try{
                    const bytes=await selected.arrayBuffer();
                    if(!privateMp4Header(bytes))throw Error("Invalid MP4 header");
                    const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),v=>v.toString(16).padStart(2,"0")).join("");
                    if(version!==videoEpoch||!item.isConnected||!current()||digest!==row.previewSha256)throw Error("Preview mismatch");
                    videoUrl=URL.createObjectURL(new Blob([bytes],{type:"video/mp4"}));privateVideoUrls.add(videoUrl);
                    video.src=videoUrl;video.hidden=false;videoStatus.textContent="Exact Factory preview fingerprint matched. Loading playback metadata…";video.load();
                  }catch{clearVideo();videoStatus.textContent="Local preview refused or fingerprint mismatch.";}
                  finally{busy=false;videoFile.disabled=false;videoFile.value="";}
                });
                item.append(videoLabel,videoStatus,video);
                if(packet.factoryPrivateVideoEnabled===true&&row.status==="PRIVATE_PREVIEW_READY"){
                  const hosted=node("button","Retrieve verified private video from Factory");hosted.type="button";
                  const retrieveHosted=async(automatic=false)=>{
                    if(!item.isConnected||!current()||(!automatic&&busy))return;
                    if(!automatic&&!window.confirm("Retrieve this exact single-placement preview for private operator review only? No customer delivery is authorized."))return;
                    const controller=new AbortController();
                    if(automatic)autoAbort=controller;else busy=true;
                    const active=()=>item.isConnected&&current()&&!controller.signal.aborted&&(!automatic||(watching&&syncEpoch===readEpoch));
                    hosted.disabled=true;clearVideo();videoStatus.textContent="Retrieving exact private Factory video…";
                    try{
                      const s=await session();if(!active())throw Error("Selection changed");
                      const response=await fetch("/api/creators/operator-review/factory-private-video",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
                        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},signal:AbortSignal.any([controller.signal,AbortSignal.timeout(60000)]),body:JSON.stringify({handoffId,illustrationId,manifestSha256:packet.manifestSha256,specSha256:row.specSha256,previewSha256:row.previewSha256,confirmPrivateHandling:true})});
                      const bytes=await readPrivateHostedVideo(response,active);
                      const blob=new Blob([bytes],{type:"video/mp4"});
                      const actual=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),v=>v.toString(16).padStart(2,"0")).join("");
                      if(actual!==row.previewSha256||!active())throw Error("Mismatch");
                      videoUrl=URL.createObjectURL(blob);privateVideoUrls.add(videoUrl);video.src=videoUrl;video.hidden=false;
                      videoStatus.textContent="Exact hosted private video fingerprint matched. Loading playback metadata…";
                      video.load();
                    }catch{clearVideo();videoStatus.textContent="Hosted preview unavailable, cancelled or verification failed. Use the authorized local export for composites or larger files.";}
                    finally{if(automatic){if(autoAbort===controller)autoAbort=null;}else busy=false;hosted.disabled=false;}
                  };
                  hosted.addEventListener("click",()=>void retrieveHosted());

                  item.append(hosted);
                  // Only one unambiguous current result, once per explicit opt-in.
                  // Existing server still denies composites and revalidates authorization.
                  if(!saved&&watching&&syncEpoch===readEpoch&&autoRetrieve.checked&&!autoLabel.hidden&&!autoAttempted
                     &&r.results.length===1&&/^[a-f0-9]{64}$/.test(row.previewSha256)&&/^[a-f0-9]{64}$/.test(row.specSha256)){
                    automaticTask=()=>retrieveHosted(true);
                  }
                }
                if(saved){results.append(item);continue;} // Reopen exact reviewed preview without offering a duplicate review.
                const hash=node("input","");hash.type="text";hash.maxLength=64;hash.placeholder="Review document SHA-256";hash.setAttribute("aria-label","Review document SHA-256");
                const labels=["I reviewed the exact private video","Brand readability checked","Creator safe area checked","Audio and timing checked","Keep this output held"];
                const checks=labels.map(label=>{const wrapper=node("label",""),input=node("input","");input.type="checkbox";wrapper.append(input,document.createTextNode(" "+label));item.append(wrapper);return input;});
                item.append(hash);
                const notes=node("textarea","");notes.maxLength=2000;notes.rows=3;notes.placeholder="Private visual review observations; do not include personal data";notes.setAttribute("aria-label","Private visual review observations");
                const exportReview=node("button","Prepare and download review evidence");exportReview.type="button";
                const status=node("p","");status.setAttribute("role","status");
                let prepared=null,reviewEpoch=0;
                const invalidate=()=>{reviewEpoch++;if(prepared){prepared=null;hash.value="";status.textContent="Review observations changed. Prepare fresh evidence before recording."; }};
                for(const check of checks)check.addEventListener("change",invalidate);
                notes.addEventListener("input",invalidate);
                hash.addEventListener("input",()=>{reviewEpoch++;prepared=null;});
                exportReview.addEventListener("click",async()=>{
                  if(busy||!item.isConnected||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
                  if(!checks[0].checked||!checks[4].checked||!notes.value.trim()){status.textContent="Review the exact private video, confirm it remains held, and enter your observations.";return;}
                  const epoch=++reviewEpoch,observations=notes.value.trim(),confirmed=checks.map(x=>x.checked);
                  const stillCurrent=()=>epoch===reviewEpoch&&item.isConnected&&current()&&notes.value.trim()===observations&&checks.every((x,i)=>x.checked===confirmed[i]);
                  busy=true;exportReview.disabled=true;prepared=null;hash.value="";
                  try{
                    await session();
                    if(!stillCurrent())throw Error("Review changed");
                    const evidence={schema:"alpha.bliss.private-visual-review-evidence.v1",handoffId,placementId:m.placementId,manifestSha256:packet.manifestSha256,
                      specSha256:row.specSha256,previewSha256:row.previewSha256,observations,
                      exactPreviewReviewed:confirmed[0],brandReadabilityReviewed:confirmed[1],creatorSafeAreaReviewed:confirmed[2],audioTimingReviewed:confirmed[3],
                      confirmHeld:confirmed[4],release:"HELD",delivery:"NOT_SENT",dispatchAuthorized:false,paymentAuthorized:false};
                    const bytes=new TextEncoder().encode(JSON.stringify(evidence,null,2)+"\n");
                    const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),v=>v.toString(16).padStart(2,"0")).join("");
                    if(!stillCurrent())throw Error("Review changed");
                    const url=URL.createObjectURL(new Blob([bytes],{type:"application/json"}));
                    const link=document.createElement("a");link.href=url;link.download="alpha-visual-review-"+row.specSha256.slice(0,16)+".json";link.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
                    prepared={digest,epoch};hash.value=digest;status.textContent="Private review document download requested. Its exact SHA-256 is ready to record; no release authorized.";
                  }catch{status.textContent="Review evidence preparation failed. Refresh and retry."; }
                  finally{busy=false;exportReview.disabled=false;}
                });
                item.append(notes,exportReview);
                for(const decision of ["VISUAL_ACCEPTED","REVISION_REQUESTED"]){
                  if(decision==="VISUAL_ACCEPTED"&&row.status!=="PRIVATE_PREVIEW_READY")continue;
                  const b=node("button",decision==="VISUAL_ACCEPTED"?"Record visual acceptance":"Request revision");b.type="button";
                  b.addEventListener("click",async()=>{
                    if(busy||!item.isConnected||!card.isConnected||fulfillHandoff.value.trim().toLowerCase()!==handoffId||fulfillIllustration.value.trim().toLowerCase()!==illustrationId)return;
                    const reviewDocumentSha256=hash.value.trim();
                    const confirmedChecks=checks.map(x=>x.checked);
                    const submittedEpoch=reviewEpoch;
                    const reviewStillCurrent=()=>submittedEpoch===reviewEpoch&&item.isConnected&&current()&&hash.value.trim()===reviewDocumentSha256&&checks.every((x,i)=>x.checked===confirmedChecks[i]);
                    if(prepared&&(prepared.digest!==reviewDocumentSha256||prepared.epoch!==reviewEpoch)){status.textContent="Review evidence changed. Prepare a fresh document.";return;}
                    if(!/^[a-f0-9]{64}$/.test(reviewDocumentSha256)||!checks[0].checked||!checks[4].checked||(decision==="VISUAL_ACCEPTED"&&!checks.slice(1,4).every(x=>x.checked))){status.textContent="Complete the required review evidence and confirmations.";return;}
                    if(!window.confirm("Record this immutable review for the exact preview? No campaign release, delivery or payment is authorized."))return;
                    busy=true;b.disabled=true;
                    try{
                      const s=await session();
                      if(!reviewStillCurrent())throw Error("Review changed before recording.");
                      const res=await fetch("/api/creators/operator-review/factory-visual-review",{method:"POST",credentials:"same-origin",cache:"no-store",redirect:"error",
                        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":s.csrfToken},body:JSON.stringify({handoffId,illustrationId,manifestSha256:packet.manifestSha256,
                          specSha256:row.specSha256,previewSha256:row.previewSha256,reviewDocumentSha256,decision,exactPreviewReviewed:confirmedChecks[0],
                          brandReadabilityReviewed:confirmedChecks[1],creatorSafeAreaReviewed:confirmedChecks[2],audioTimingReviewed:confirmedChecks[3],confirmHeld:confirmedChecks[4]})});
                      if(!res.ok)throw Error("Review not confirmed.");
                      const a=await res.json();
                      if(!guid.test(a.reviewId)||a.placementId!==m.placementId||a.specSha256!==row.specSha256||a.previewSha256!==row.previewSha256||a.decision!==decision||a.reviewRecorded!==true||a.release!=="HELD"||a.delivery!=="NOT_SENT"||a.dispatchAuthorized!==false||a.paymentAuthorized!==false)throw Error("Receipt invalid.");
                      if(item.isConnected&&current()){clearVideo();item.replaceChildren(node("p","Review recorded: "+decision+" · HELD / NOT_SENT."),node("p","Review reference: "+a.reviewId));}
                    }catch{if(item.isConnected)status.textContent="Review not confirmed. Reload current preview evidence.";}
                    finally{busy=false;b.disabled=false;}
                  });
                  item.append(b);
                }
                item.append(status);
              }
              results.append(item);
            }
            if(automaticTask&&watching&&syncEpoch===readEpoch&&current()&&!autoAttempted){autoAttempted=true;syncStatus.textContent="Retrieving the exact held video once…";await automaticTask();}
          }catch{if(statusActive()){results.replaceChildren(node("p","Private render status unavailable."));}pending=false;}
          finally{
            if(statusAbort===controller)statusAbort=null;
            busy=false;refresh.disabled=false;
            if(watching&&statusActive()&&pending&&remaining>0){
              syncStatus.textContent="Waiting for held render output. "+remaining+" refresh(es) remaining.";
              timer=setTimeout(()=>{timer=null;if(!watching||!current()||busy){stop("Synchronization stopped.");return;}remaining--;void readStatus();},30000);
            }else if(watching)stop("Synchronization finished. Review the current status; no job was dispatched.");
            else watch.disabled=false;
          }
        };
        refresh.addEventListener("click",()=>{stop("");void readStatus();});
        watch.addEventListener("click",()=>{
          if(busy||!current()||watching)return;
          if(!window.confirm("Read existing held render status now and up to four more times at 30-second intervals?"+(autoRetrieve.checked&&!autoLabel.hidden?" If exactly one ready result exists, retrieve its verified private video once.":"")+" No execution or delivery is authorized."))return;
          watching=true;autoAttempted=false;syncEpoch++;autoRetrieve.disabled=true;remaining=4;watch.disabled=true;stopWatch.disabled=false;syncStatus.textContent="Synchronizing recorded held render status…";void readStatus();
        });
        card.append(refresh,autoLabel,watch,stopWatch,syncStatus,results);
      }
      fulfillReview.append(card);fulfillStatus.textContent="Current preparation manifest generated.";
    }catch(e){clearFulfill();fulfillStatus.textContent=e.message;}
    finally{busy=false;fulfillPreview.disabled=false;fulfillHandoff.disabled=false;fulfillIllustration.disabled=false;}
  });
  window.addEventListener("pagehide",clearFulfill);
  inventoryLoad.addEventListener("click",loadInventory);
  window.addEventListener("pagehide",clearInventory);
  load.addEventListener("click", refresh);
})();
