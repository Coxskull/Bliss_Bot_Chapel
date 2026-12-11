(() => {
  "use strict";
  const el = id => document.getElementById(id);
  const panel = el("draft-panel"), form = el("draft-form"), list = el("draft-list");
  const status = el("draft-status"), save = el("draft-save");
  const name = el("draft-name"), brief = el("draft-brief");
  const endpoint = "/api/advertisers/my-campaign-drafts";
  let generation = 0, csrf = null, busy = false, retry = null;
  let previewUrls = [], loadSequence = 0;
  const tools = el("draft-tools"), search = el("draft-search"), refresh = el("draft-refresh");
  const count = el("draft-count"), readback = el("draft-readback");
  const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const assetFilter=document.createElement("select");
  assetFilter.setAttribute("aria-label","Filter private artwork library");
  for(const [value,label] of [["ALL","All campaigns"],["RELEASED","Verified available artwork"],["ACKNOWLEDGED","Verified receipt acknowledged"],["REVIEW","Verified artwork pending release"],["UNCHECKED","Artwork not checked"]]){
    const option=document.createElement("option");option.value=value;option.textContent=label;assetFilter.appendChild(option);
  }
  tools.appendChild(assetFilter);
  const orderFilter=document.createElement("select");
  orderFilter.setAttribute("aria-label","Filter recorded order progress");
  const orderOptions=[["ALL","All order stages"],["UNCHECKED","Order progress not checked"],["AWAITING_ACCEPTANCE","Awaiting acceptance"],["AWAITING_PAYMENT_INSTRUCTIONS","Awaiting payment instructions"],["PAYMENT_INSTRUCTIONS_RECORDED","Payment instructions recorded"],["RECONCILIATION_RECORDED","Reconciliation recorded"],["REVIEW_REQUIRED","Manual review required"]];
  for(const [value,label] of orderOptions){const option=document.createElement("option");option.value=value;option.textContent=label;orderFilter.appendChild(option);}
  tools.appendChild(orderFilter);
  orderFilter.addEventListener("change",filterCampaigns);
  assetFilter.addEventListener("change",()=>filterCampaigns());
  function filterCampaigns() {
    const q = search.value.trim().toLowerCase();
    const cards = Array.from(list.querySelectorAll("article[data-campaign-search]"));
    let visible = 0;
    for (const card of cards) {
      card.hidden = !card.dataset.campaignSearch.includes(q) || (assetFilter.value!=="ALL" && card.dataset.assetState!==assetFilter.value) || (orderFilter.value!=="ALL" && card.dataset.orderState!==orderFilter.value);
      if (!card.hidden) visible++;
    }
    count.textContent = visible + " of " + cards.length + " saved campaigns shown" +
      (cards.length === 50 ? " (latest 50 only)." : ".");
  }
  function validRows(rows) {
    return Array.isArray(rows) && rows.length <= 50 &&
      rows.every(row => row && uuid.test(row.campaignId || "") &&
        typeof row.name === "string" && row.name.length > 0 && row.name.length <= 256 &&
        typeof row.brief === "string" && row.brief.length <= 4000 &&
        row.status === "DRAFT" && typeof row.createdAt === "string" &&
        Number.isFinite(Date.parse(row.createdAt))) &&
      new Set(rows.map(row => row.campaignId)).size === rows.length;
  }
  function disposePreviews() {
    for (const url of previewUrls) URL.revokeObjectURL(url);
    previewUrls = [];
  }
  function clear() {
    generation++; loadSequence++; csrf = null; busy = false; retry = null;
    assetFilter.value="ALL";orderFilter.value="ALL";tools.hidden = true; search.value = ""; count.textContent = ""; readback.textContent = ""; refresh.disabled = true;
    disposePreviews();
    panel.hidden = true; form.reset(); list.replaceChildren(); status.textContent = "";
    save.disabled = true;
  }
  function render(rows) {
    disposePreviews(); list.replaceChildren();
    if (!rows.length) { list.textContent = "No campaign drafts yet."; filterCampaigns(); return; }
    for (const row of rows) {
      const card = document.createElement("article");
      card.dataset.campaignSearch = (row.name + " " + row.campaignId).toLowerCase();
      card.dataset.assetState="UNCHECKED";card.dataset.orderState="UNCHECKED";
      for (const [tag, text] of [["h3",row.name],["p","Campaign reference: "+row.campaignId],
        ["p","Created: "+new Date(row.createdAt).toLocaleString()],["p",row.brief],["p","Status: "+row.status]]) {
        const node = document.createElement(tag); node.textContent = text; card.appendChild(node);
      }
      const preview = document.createElement("button");
      preview.type = "button"; preview.textContent = "Prepare creative QA preview";
      card.appendChild(preview);
      preview.addEventListener("click", async () => {
        if (!csrf || panel.hidden || busy || preview.disabled) return;
        const current = generation; preview.disabled = true;
        status.textContent = "Preparing read-only QA manifest. No AI model will be called.";
        try {
          const response = await fetch(endpoint + "/creative-handoff-preview", {
            method:"POST",credentials:"same-origin",cache:"no-store",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},
            body:JSON.stringify({campaignId:row.campaignId})
          });
          if (current !== generation) return;
          if (!response.ok) {
            status.textContent = "Creative QA preview is not yet enabled for this account.";
            return;
          }
          const manifest = await response.json();
          if (current !== generation || !card.isConnected) return;
          if (manifest.schema !== "alpha.advertiser.campaign-creative-handoff.v1"
              || manifest.campaignId !== row.campaignId || manifest.modelCall !== "NOT_REQUESTED"
              || manifest.release !== "HELD" || manifest.delivery !== "NOT_SENT"
              || manifest.signedAuthorization !== false)
            throw new Error("QA manifest returned unexpected authorization state");
          const blob = new Blob([JSON.stringify(manifest,null,2)],{type:"application/json"});
          const url = URL.createObjectURL(blob); previewUrls.push(url);
          const link = document.createElement("a");
          link.href = url; link.download = "alpha-campaign-" + row.campaignId + "-held-qa.json";
          link.textContent = "Download private QA-only manifest";
          card.appendChild(document.createTextNode(" "));
          card.appendChild(link);
          status.textContent = "QA manifest ready. No image, Factory mission, payment or delivery was triggered.";
          preview.remove();
        } catch {
          if (current === generation) status.textContent = "Creative QA handoff unavailable; no external action was taken.";
        } finally {if (current === generation && preview.isConnected) preview.disabled = false;}
      });
      function recipeConsent(container, starterOfferId=null) {
      const paid=starterOfferId!==null;
      const consentButton = document.createElement("button"); consentButton.type = "button";
      consentButton.textContent = paid ? "Review Starter Package Sunburst High recipe and AI consent" : "Review prepared recipe and AI consent"; container.appendChild(consentButton);
      const consentPanel = document.createElement("section"); container.appendChild(consentPanel);
      async function consent(action, prior) {
        if (!csrf || panel.hidden || consentButton.disabled || !consentButton.isConnected || !card.isConnected) return;
        const current = generation; consentButton.disabled = true;
        for (const button of consentPanel.querySelectorAll("button")) button.disabled = true;
        try {
          const payload = {campaignId:row.campaignId,action};
          if(paid)payload.starterOfferId=starterOfferId;
          if (action !== "REVIEW") Object.assign(payload,{scopeSha256:prior.scopeSha256,noticeVersion:prior.noticeVersion,
            expectedReceiptId:prior.receiptId,requestKey:crypto.randomUUID()});
          const response = await fetch(endpoint+"/creative-provider-consent",{method:"POST",credentials:"same-origin",cache:"no-store",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(payload)});
          if (current !== generation) return;
          if (!response.ok) throw Error("Prepared recipe unavailable or changed. No provider call was requested.");
          const result = await response.json();
          if (current !== generation || !card.isConnected || !consentButton.isConnected) return;
          if (result.campaignId !== row.campaignId || result.provider !== "OpenAI" || result.model !== (paid?"gpt-image-2.6-sunburst":"gpt-image-2.5-flare")
              || result.noticeVersion !== (paid?"alpha-starter-sunburst-consent-v1":"alpha-creative-provider-consent-v1")
              || (paid ? result.starterOfferId!==starterOfferId || result.quality!=="high" || result.execution!=="STANDARD" : result.starterOfferId!=null)
              || !/^[0-9a-f]{64}$/.test(result.scopeSha256)
              || typeof result.generationRecipe !== "string" || result.dispatchAuthorized !== false
              || result.billingAuthorization !== "NOT_GRANTED" || result.providerCall !== "NOT_REQUESTED" || result.release !== "HELD"
              || !["NOT_COLLECTED","GRANTED","REVOKED"].includes(result.consentStatus)) throw Error("Unexpected consent response.");
          consentPanel.replaceChildren();
          const title = document.createElement("h4"); title.textContent = "AI image recipe — " + result.consentStatus; consentPanel.appendChild(title);
          const recipe = document.createElement("p"); recipe.textContent = result.generationRecipe; consentPanel.appendChild(recipe);
          const notice = document.createElement("p"); notice.textContent = (paid
            ? "Optional: permit ALPHA to send the displayed recipe to OpenAI using "+result.model+" (High quality, standard execution) for the two static/carousel creatives included in your accepted Starter Package. This consent does not authorize additional charges or start generation."
            : "Optional: permit ALPHA to send the displayed recipe to OpenAI for one image-generation request using "+result.model+". Approval does not authorize a payment or start generation.")
            +" Do not approve if it includes information you do not want shared. You can withdraw before future processing; withdrawal cannot undo processing already performed."; consentPanel.appendChild(notice);
          const approve = document.createElement("button"); approve.type="button"; approve.textContent="Allow this recipe to be sent to OpenAI";
          const revoke = document.createElement("button"); revoke.type="button"; revoke.textContent="Withdraw AI provider consent";
          if (result.consentStatus === "GRANTED") consentPanel.appendChild(revoke); else consentPanel.appendChild(approve);
          approve.addEventListener("click",()=>consent("GRANT",result)); revoke.addEventListener("click",()=>consent("REVOKE",result));
          status.textContent = "Recipe consent: " + result.consentStatus + ". No image generated and no charge authorized.";
        } catch(e) { if (current === generation && consentButton.isConnected) {consentPanel.replaceChildren();status.textContent=e.message;} }
        finally { if(current===generation && consentButton.isConnected) consentButton.disabled=false; }
      }
      consentButton.addEventListener("click",()=>consent("REVIEW"));
      }
      recipeConsent(card);
      const artButton = document.createElement("button"); artButton.type="button"; artButton.textContent="Review prepared artwork"; card.appendChild(artButton);
      const artPanel = document.createElement("section"); card.appendChild(artPanel);
      const assetSummary=document.createElement("p");assetSummary.textContent="Private artwork: not yet checked.";card.appendChild(assetSummary);
      const checkAsset=document.createElement("button");checkAsset.type="button";checkAsset.textContent="Check artwork availability";card.appendChild(checkAsset);
      checkAsset.addEventListener("click",()=>artwork("STATUS",null,null,true));
      let artUrl = null, artRetry = null, finalSaveUrl = null;
      const clearFinalSave=()=>{if(finalSaveUrl){URL.revokeObjectURL(finalSaveUrl);finalSaveUrl=null;}};
      async function artwork(action, prior, rationale, metadataOnly=false) {
        if(!csrf || panel.hidden || artButton.disabled || !card.isConnected) return;
        const current=generation; artButton.disabled=true;checkAsset.disabled=true;
        clearFinalSave();
        for(const button of artPanel.querySelectorAll("button"))button.disabled=true;
        try {
          const send = body=>fetch(endpoint+"/creative-artwork",{method:"POST",credentials:"same-origin",cache:"no-store",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});
          const payload={campaignId:row.campaignId,action};
          if(action==="ACKNOWLEDGE"){
            Object.assign(payload,{candidateId:prior.candidateId,reviewId:prior.reviewId,imageSha256:prior.imageSha256,releaseId:prior.releaseId,confirmedReceipt:true});
          }else if(action!=="STATUS"){
            const change={candidateId:prior.candidateId,reviewId:prior.reviewId,imageSha256:prior.imageSha256,expectedVersion:prior.approvalVersion,rationale};
            const fingerprint=JSON.stringify({action,...change});
            if(!artRetry || artRetry.fingerprint!==fingerprint) artRetry={fingerprint,key:crypto.randomUUID()};
            Object.assign(payload,change,{requestKey:artRetry.key});
          }
          const response=await send(payload);
          if(!response.ok)throw Error("Artwork is not ready for private review, or its approval state changed.");
          const result=await response.json();
          if(current!==generation || !card.isConnected)return;
          if(result.campaignId!==row.campaignId || !/^[0-9a-f]{64}$/.test(result.imageSha256)
              || !uuid.test(result.candidateId||"") || !uuid.test(result.reviewId||"") || !Number.isSafeInteger(result.approvalVersion) || result.approvalVersion<0
              || !["HELD","ARTWORK_DOWNLOAD_AVAILABLE"].includes(result.release)
              || (result.release==="HELD" ? result.delivery!=="NOT_SENT" : result.delivery!=="DOWNLOAD_NOT_CONFIRMED" || !uuid.test(result.releaseId||"") || result.approval!=="APPROVE")
              || result.dispatchAuthorized!==false
              || result.paymentAuthorized!==false || !["PENDING","APPROVE","WITHHOLD"].includes(result.approval))
            throw Error("Unexpected artwork receipt.");
          if(result.downloadRequestRecorded !== undefined &&
              (typeof result.downloadRequestRecorded !== "boolean" ||
                (result.downloadRequestRecorded ? result.release !== "ARTWORK_DOWNLOAD_AVAILABLE" ||
                   typeof result.downloadRequestedAt !== "string" || !Number.isFinite(Date.parse(result.downloadRequestedAt))
                  : result.downloadRequestedAt != null)))throw Error("Unexpected delivery history.");
          if(result.receiptAcknowledged !== undefined &&
              (typeof result.receiptAcknowledged !== "boolean" ||
                (result.receiptAcknowledged ? !result.downloadRequestRecorded ||
                   typeof result.receiptAcknowledgedAt !== "string" || !Number.isFinite(Date.parse(result.receiptAcknowledgedAt))
                   : result.receiptAcknowledgedAt != null)))throw Error("Unexpected receipt acknowledgment.");
          if((result.downloadRequestRecorded===true && !uuid.test(result.downloadRequestReceiptId||""))
              ||(result.receiptAcknowledged===true && !uuid.test(result.receiptAcknowledgmentId||"")))throw Error("Missing exact receipt reference.");
          card.dataset.assetState=result.receiptAcknowledged?"ACKNOWLEDGED":result.release==="ARTWORK_DOWNLOAD_AVAILABLE"?"RELEASED":"REVIEW";
          assetSummary.textContent="Private artwork: "+({ACKNOWLEDGED:"receipt acknowledged",RELEASED:"available for authorized download",REVIEW:"review only; held"})[card.dataset.assetState]+". Recorded status; refresh before use.";
          filterCampaigns();
          if(metadataOnly){artPanel.replaceChildren();if(artUrl){URL.revokeObjectURL(artUrl);artUrl=null;}return;}
          const imageResponse=await send({campaignId:row.campaignId,action:"PREVIEW",candidateId:result.candidateId,
            reviewId:result.reviewId,imageSha256:result.imageSha256});
          if(!imageResponse.ok || !imageResponse.headers.get("content-type")?.startsWith("image/png"))throw Error("Artwork preview unavailable.");
          const blob=await imageResponse.blob();
          if(blob.size===0 || blob.size>16*1024*1024)throw Error("Unexpected artwork size.");
          const hash=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await blob.arrayBuffer())),x=>x.toString(16).padStart(2,"0")).join("");
          if(hash!==result.imageSha256)throw Error("Artwork integrity verification failed.");
          if(current!==generation || !card.isConnected)return;
          if(artUrl)URL.revokeObjectURL(artUrl);
          artUrl=URL.createObjectURL(blob);previewUrls.push(artUrl);
          artPanel.replaceChildren();artRetry=null;
          const title=document.createElement("h4");title.textContent="Private artwork — "+result.approval;artPanel.appendChild(title);
          const image=document.createElement("img");image.src=artUrl;image.alt="Private campaign artwork for review";image.style.maxWidth="100%";
          try{await image.decode();}catch{URL.revokeObjectURL(artUrl);artUrl=null;throw Error("Artwork could not be displayed; approval unavailable.");}
          if(current!==generation || !card.isConnected)return;
          artPanel.appendChild(image);
          const note=document.createElement("p");note.textContent="Review only. Approval is not payment, final commercial delivery, publication or permission to launch advertising.";artPanel.appendChild(note);
          if(result.decisionReceipt!=null){
            const receipt=result.decisionReceipt;
            if(!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(receipt.decisionId)
              || receipt.version!==result.approvalVersion || receipt.decision!==result.approval
              || !["APPROVE","WITHHOLD"].includes(receipt.decision)
              || typeof receipt.rationale!=="string" || !receipt.rationale.trim() || receipt.rationale.length>2000
              || typeof receipt.recordedAt!=="string" || !Number.isFinite(Date.parse(receipt.recordedAt)))throw Error("Unexpected decision receipt.");
            const summary=document.createElement("section");
            const heading=document.createElement("h5");heading.textContent=receipt.decision==="WITHHOLD"?"Recorded revision request":"Recorded artwork approval";summary.appendChild(heading);
            const date=document.createElement("p");date.textContent="Decision version "+receipt.version+" · "+new Date(receipt.recordedAt).toLocaleString();summary.appendChild(date);
            const notes=document.createElement("p");notes.textContent=receipt.rationale;notes.style.whiteSpace="pre-wrap";summary.appendChild(notes);
            const explanation=document.createElement("p");explanation.textContent=receipt.decision==="WITHHOLD"?"Your requested changes are recorded. A revised creative requires separate preparation and review.":"Your approval applies only to this exact artwork and review. It is not permission to publish or charge.";summary.appendChild(explanation);
            const save=document.createElement("button");save.type="button";save.textContent="Download my decision record";
            save.addEventListener("click",()=>{
              if(current!==generation||!card.isConnected||!summary.isConnected||!csrf||artButton.disabled)return;
              const record={schema:"alpha.advertiser.artwork-decision-receipt.v1",campaignId:result.campaignId,candidateId:result.candidateId,reviewId:result.reviewId,imageSha256:result.imageSha256,...receipt,recordType:"DECISION_ONLY",dispatchAuthorized:false,paymentAuthorized:false};
              const url=URL.createObjectURL(new Blob([JSON.stringify(record,null,2)+"\n"],{type:"application/json"}));
              const link=document.createElement("a");link.href=url;link.download="alpha-artwork-decision-"+receipt.decisionId+".json";link.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
            });summary.appendChild(save);artPanel.appendChild(summary);
          }
          const rationaleInput=document.createElement("textarea");rationaleInput.maxLength=2000;rationaleInput.placeholder="Approval notes or requested changes";rationaleInput.setAttribute("aria-label","Artwork decision notes");artPanel.appendChild(rationaleInput);
          for(const [choice,label] of [["APPROVE","Approve this artwork"],["WITHHOLD","Request changes / withhold approval"]]){
            const button=document.createElement("button");button.type="button";button.textContent=label;
            button.addEventListener("click",()=>{const reason=rationaleInput.value.trim();if(!reason){status.textContent="Enter your decision notes first.";return;}artwork(choice,result,reason);});artPanel.appendChild(button);
          }
          const delivery=document.createElement("p");delivery.setAttribute("role","status");
          delivery.textContent=result.release==="HELD" ? "Delivery: held pending release."
            : result.receiptAcknowledged ? "Customer acknowledged receipt on "+new Date(result.receiptAcknowledgedAt).toLocaleString()+". This is a customer statement, not independent proof of file storage."
            : result.downloadRequestRecorded ? "Download requested on "+new Date(result.downloadRequestedAt).toLocaleString()+". Saving the file is not confirmed."
            : "Delivery: artwork available; download completion is not confirmed.";
          artPanel.appendChild(delivery);
          if(result.release==="ARTWORK_DOWNLOAD_AVAILABLE" && result.downloadRequestRecorded){
            const receiptButton=document.createElement("button");receiptButton.type="button";receiptButton.textContent="Export my artwork receipt record";
            receiptButton.addEventListener("click",()=>{
              if(current!==generation||!card.isConnected||!receiptButton.isConnected||!csrf||artButton.disabled)return;
              const record={schema:"alpha.advertiser.artwork-receipt.v1",campaignId:result.campaignId,candidateId:result.candidateId,reviewId:result.reviewId,
                releaseId:result.releaseId,imageSha256:result.imageSha256,downloadRequestReceiptId:result.downloadRequestReceiptId,
                downloadRequestedAt:result.downloadRequestedAt,receiptAcknowledgmentId:result.receiptAcknowledgmentId??null,
                receiptAcknowledgedAt:result.receiptAcknowledgedAt??null,recordType:"CUSTOMER_RECORDED_EVIDENCE",independentDeliveryVerified:false,dispatchAuthorized:false,paymentAuthorized:false};
              const url=URL.createObjectURL(new Blob([JSON.stringify(record,null,2)+"\n"],{type:"application/json"}));
              const link=document.createElement("a");link.href=url;link.download="alpha-artwork-receipt-"+result.releaseId+".json";link.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
            });artPanel.appendChild(receiptButton);
          }
          if(result.release==="ARTWORK_DOWNLOAD_AVAILABLE"){
            const download=document.createElement("button");download.type="button";download.textContent="Download final approved artwork";artPanel.appendChild(download);
            const ack=document.createElement("button");ack.type="button";ack.textContent="Confirm I received the final artwork";
            ack.hidden=result.receiptAcknowledged===true;ack.disabled=!result.downloadRequestRecorded;
            ack.addEventListener("click",()=>{if(!ack.disabled&&!artButton.disabled&&current===generation&&ack.isConnected&&card.isConnected&&window.confirm("Confirm that you received this exact final artwork? This records your acknowledgment only; it does not waive support or refund rights."))artwork("ACKNOWLEDGE",result);});
            artPanel.appendChild(ack);
            let finalSaveLink=null;
            download.addEventListener("click",async()=>{
              if(download.disabled || artButton.disabled || !csrf || panel.hidden || current!==generation || !download.isConnected)return;
              const isCurrent=()=>current===generation && card.isConnected && download.isConnected && !panel.hidden;
              const controls=[artButton,checkAsset,...artPanel.querySelectorAll("button")].map(button=>({button,disabled:button.disabled}));
              for(const item of controls)item.button.disabled=true;
              let verified=false;
              clearFinalSave();if(finalSaveLink){finalSaveLink.remove();finalSaveLink=null;}
              try{
                const response=await send({campaignId:row.campaignId,action:"DOWNLOAD",candidateId:result.candidateId,reviewId:result.reviewId,imageSha256:result.imageSha256});
                if(!isCurrent())return;
                if(!response.ok || !response.headers.get("content-type")?.startsWith("image/png"))throw Error("Final download not available.");
                const blob=await response.blob();
                if(!isCurrent())return;
                if(blob.size===0 || blob.size>16*1024*1024)throw Error("Unexpected final artwork size.");
                const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await blob.arrayBuffer())),x=>x.toString(16).padStart(2,"0")).join("");
                if(!isCurrent())return;
                if(digest!==result.imageSha256)throw Error("Final artwork verification failed.");
                const url=URL.createObjectURL(blob);previewUrls.push(url);
                finalSaveUrl=url;
                if(!finalSaveLink){finalSaveLink=document.createElement("a");finalSaveLink.download="alpha-artwork-"+row.campaignId+".png";finalSaveLink.textContent="Save verified final PNG";artPanel.appendChild(finalSaveLink);}
                finalSaveLink.href=url;verified=true;
                if(!result.receiptAcknowledged)delivery.textContent="Download request recorded; verified PNG received by this browser. Saving the file is not confirmed.";
                status.textContent="Final artwork received by browser. Save the verified PNG.";
              }catch(e){if(isCurrent()){clearFinalSave();if(finalSaveLink){finalSaveLink.remove();finalSaveLink=null;}delivery.textContent="Current download not verified. Refresh artwork status before retrying.";status.textContent=e.message;}}
              finally{
                if(isCurrent()){
                  for(const item of controls)if(item.button.isConnected)item.button.disabled=item.disabled;
                  if(!result.receiptAcknowledged)ack.disabled=!verified&&!result.downloadRequestRecorded;
                }
              }
            });
          }
          status.textContent="Artwork decision: "+result.approval+". Campaign remains held.";
        }catch(e){if(current===generation && card.isConnected){card.dataset.assetState="UNCHECKED";assetSummary.textContent="Private artwork: current availability unverified.";filterCampaigns();artPanel.replaceChildren();if(artUrl){URL.revokeObjectURL(artUrl);artUrl=null;}status.textContent=e.message;}}
        finally{if(current===generation){artButton.disabled=false;checkAsset.disabled=false;}}
      }
      artButton.addEventListener("click",()=>artwork("STATUS"));
      const offerButton=document.createElement("button");offerButton.type="button";offerButton.textContent="Review $149 service offer";card.appendChild(offerButton);
      const orderSummary=document.createElement("p");orderSummary.textContent="Order progress: not checked.";card.appendChild(orderSummary);
      const offerPanel=document.createElement("section");card.appendChild(offerPanel);
      let packageEpoch=0, packageUrls=[];
      function resetPackageMedia(){
        packageEpoch++;
        for(const player of offerPanel.querySelectorAll("video")){player.pause();player.removeAttribute("src");player.load();}
        for(const url of packageUrls)URL.revokeObjectURL(url);
        previewUrls=previewUrls.filter(url=>!packageUrls.includes(url));packageUrls=[];
      }
      async function serviceOffer(action,prior){
        if(!csrf || offerButton.disabled || panel.hidden || !card.isConnected)return;
        const current=generation;offerButton.disabled=true;resetPackageMedia();
        for(const button of offerPanel.querySelectorAll("button"))button.disabled=true;
        try{
          const payload={campaignId:row.campaignId,action};
          if(action==="ACCEPT")Object.assign(payload,{offerId:prior.offerId,offerSha256:prior.offerSha256,acceptedExactTerms:true});
          if(action==="APPROVE_PACKAGE")Object.assign(payload,{offerId:prior.offerId,offerSha256:prior.offerSha256,packageEvidenceId:prior.packageEvidence.evidenceId,packageManifestSha256:prior.packageEvidence.manifestSha256,packageReceiptId:prior.packageReceipt.receiptId,confirmedFinalApproval:true});
          if(action==="ACK_PACKAGE")Object.assign(payload,{offerId:prior.offerId,offerSha256:prior.offerSha256,packageEvidenceId:prior.packageEvidence.evidenceId,packageManifestSha256:prior.packageEvidence.manifestSha256,confirmedPackageReceipt:true});
          if(action==="REQUEST_PACKAGE_REVISION")Object.assign(payload,{offerId:prior.offerId,offerSha256:prior.offerSha256,packageEvidenceId:prior.packageEvidence.evidenceId,packageManifestSha256:prior.packageEvidence.manifestSha256,revisionFeedback:prior.revisionFeedback});
          const response=await fetch(endpoint+"/starter-offer",{method:"POST",credentials:"same-origin",cache:"no-store",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(payload)});
          if(!response.ok)throw Error("Service offer unavailable or no longer current.");
          const result=await response.json();if(current!==generation||!card.isConnected)return;
          if(result.campaignId!==row.campaignId||result.amountCents!==14900||result.currency!=="usd"||!result.offerId
            ||!uuid.test(result.offerId)||typeof result.scope!=="string"||!result.scope.trim()||result.scope.length>2000
            ||typeof result.terms!=="string"||!result.terms.trim()||result.terms.length>2000
            ||!/^[0-9a-f]{64}$/.test(result.offerSha256)||!["OFFERED","ACCEPTED"].includes(result.status)||result.paymentAuthorized!==false||result.release!=="HELD")throw Error("Unexpected offer receipt.");
          const progressLabels = {
            AWAITING_ACCEPTANCE: "Waiting for your acceptance.",
            AWAITING_PAYMENT_INSTRUCTIONS: "Order accepted. Waiting for ALPHA to issue payment instructions.",
            PAYMENT_INSTRUCTIONS_RECORDED: "Payment instructions recorded by ALPHA. Use the secure payment link below once. Do not pay twice.",
            RECONCILIATION_RECORDED: "Payment reconciliation recorded by ALPHA. This is historical evidence, not confirmation of current Stripe payment or refund status.",
            REVIEW_REQUIRED: "Order needs manual review. Contact ALPHA before making any payment."
          };
          if (result.orderProgress !== undefined &&
              (!Object.hasOwn(progressLabels,result.orderProgress)
                || (result.status === "OFFERED") !== (result.orderProgress === "AWAITING_ACCEPTANCE")))
            throw Error("Unexpected order progress.");
          const creativeLabels = {
            NOT_AVAILABLE: "Creative progress is not available for this order.",
            AWAITING_RECIPE: "Creative recipe not yet recorded.",
            RECIPE_RECORDED: "Creative recipe recorded. Current AI consent or preparation checks may still be required.",
            CONSENT_RECORDED: "Current AI consent recorded. No matching image run recorded yet.",
            IMAGE_RUN_RECORDED: "Image production record exists. Completion and quality are not yet confirmed.",
            IMAGE_RECORDED_PENDING_REVIEW: "Generated image recorded. Staff review is pending.",
            STAFF_REVISION_RECORDED: "Staff requested a creative revision. The revised artwork has not yet been confirmed.",
            ADVERTISER_REVIEW_PENDING: "Staff review passed. Open private artwork review to check the current version.",
            ADVERTISER_REVISION_RECORDED: "Advertiser revision request recorded. A new creative version requires separate preparation and review.",
            ADVERTISER_APPROVAL_RECORDED: "Advertiser artwork approval recorded. Check private artwork review for the separate release and delivery status."
          };
          if (result.creativeProgress !== undefined && !Object.hasOwn(creativeLabels,result.creativeProgress))
            throw Error("Unexpected creative progress.");
          card.dataset.orderState=result.orderProgress??"UNCHECKED";
          orderSummary.textContent="Order progress: "+(progressLabels[result.orderProgress]??"not confirmed.");
          filterCampaigns();
          offerPanel.replaceChildren();
          for(const [tag,value] of [["h4","Service offer — USD 149 — "+result.status],["p",result.scope],["p",result.terms]]){
            const node=document.createElement(tag);node.textContent=value;offerPanel.appendChild(node);
          }
          const creative = document.createElement("p");creative.textContent=creativeLabels[result.creativeProgress] || "Creative progress unavailable.";
          offerPanel.appendChild(creative);
          if(result.package!=null){
            const pack=result.package;
            const ids=["static_or_carousel_creative_1","static_or_carousel_creative_2","short_vertical_or_social_video","advertising_copy_set_1","advertising_copy_set_2","advertising_copy_set_3"];
            if(pack.version!=="starter-2026-11-30"||pack.includedRevisionRounds!==1||pack.languages!==1
              ||pack.completionStatus!=="FULL_PACKAGE_COMPLETION_NOT_TRACKED"||!Array.isArray(pack.outputs)||pack.outputs.length!==ids.length
              ||pack.outputs.some((o,i)=>o?.id!==ids[i]||typeof o.label!=="string"||!o.label.trim()))throw Error("Unexpected package scope.");
            const title=document.createElement("p");title.textContent="Included deliverables — one language, one revision round:";offerPanel.appendChild(title);
            const list=document.createElement("ul");for(const output of pack.outputs){const item=document.createElement("li");item.textContent=output.label;list.appendChild(item);}offerPanel.appendChild(list);
            const note=document.createElement("p");note.textContent="This list describes the agreed scope, not completed files. An individual artwork approval or receipt does not confirm delivery of the entire package.";offerPanel.appendChild(note);
          }
          if(result.status==="OFFERED"){
            const accept=document.createElement("button");accept.type="button";accept.textContent="Accept exact service scope and terms ($149)";
            accept.addEventListener("click",()=>{if(window.confirm("Accept the displayed service scope and terms for USD 149? No payment will be taken by this action."))serviceOffer("ACCEPT",result);});offerPanel.appendChild(accept);
          }else{
            const info=document.createElement("p");info.textContent="Accepted order reference: "+result.offerId;offerPanel.appendChild(info);
            const progress=document.createElement("p");progress.setAttribute("role","status");
            progress.textContent=progressLabels[result.orderProgress] || "Order progress unavailable. Contact ALPHA before making any payment.";
            offerPanel.appendChild(progress);
            // Customer-safe fulfillment tracking: fixed labels for an allowlisted stage only; no failure detail is shown.
            const fulfillmentLabels={
              AWAITING_ACCEPTANCE:"Fulfillment: waiting for your acceptance.",
              AWAITING_PAYMENT_INSTRUCTIONS:"Fulfillment: waiting for ALPHA to record secure payment instructions.",
              AWAITING_PAYMENT:"Fulfillment: waiting for your payment through this order's secure link.",
              IN_PRODUCTION:"Fulfillment: ALPHA is preparing your package. Quality review happens before it is shared.",
              PRODUCTION_REVIEW:"Fulfillment: ALPHA is reviewing production of your order. No action is needed from you.",
              PACKAGE_READY_FOR_REVIEW:"Fulfillment: your private package is ready. Review it and confirm receipt.",
              REVISION_IN_PROGRESS:"Fulfillment: ALPHA is preparing your included revision.",
              AWAITING_FINAL_APPROVAL:"Fulfillment: waiting for your final approval.",
              COMPLETED:"Fulfillment: order complete. Anything beyond this private package stays held unless separately approved.",
              REVIEW_REQUIRED:"Fulfillment: this order needs manual review. Contact ALPHA support before taking any action."
            };
            if(result.fulfillmentStage!==undefined){
              const tracking=document.createElement("p");tracking.setAttribute("role","status");tracking.dataset.fulfillmentStage="UNCHECKED";
              if(typeof result.fulfillmentStage==="string"&&Object.hasOwn(fulfillmentLabels,result.fulfillmentStage)){
                tracking.dataset.fulfillmentStage=result.fulfillmentStage;tracking.textContent=fulfillmentLabels[result.fulfillmentStage];
              }else tracking.textContent="Fulfillment status unavailable. Contact ALPHA support.";
              offerPanel.appendChild(tracking);
            }
            if(result.orderProgress==="PAYMENT_INSTRUCTIONS_RECORDED"){
              const pay=document.createElement("p");
              if(result.paymentNotificationReceived===true){
                // A signed Stripe notification is not yet a reconciled payment: no link, no second prompt.
                progress.textContent="Payment notification received from Stripe. ALPHA is reconciling it; this is not yet confirmed payment. Do not pay again.";
              }else if(typeof result.paymentUrl==="string"&&/^https:\/\/buy\.stripe\.com\/[A-Za-z0-9]+\?client_reference_id=[0-9a-f-]{36}$/.test(result.paymentUrl)
                &&result.paymentUrl.endsWith("="+result.offerId)){
                const link=document.createElement("a");link.href=result.paymentUrl;link.rel="noopener noreferrer";link.target="_blank";
                link.className="submit";link.textContent="Pay USD 149 securely with Stripe";
                pay.append(link," This link is bound to order "+result.offerId+". Pay once only; ALPHA confirms the payment before production starts.");
              }else{
                pay.textContent="Payment is not open yet for this order. Do not pay through any other link; ALPHA will show the secure payment link here when payment can be verified.";
              }
              if(pay.childNodes.length)offerPanel.appendChild(pay);
            }
            if(result.package?.version==="starter-2026-11-30"){
              recipeConsent(offerPanel,result.offerId);
              if(result.orderProgress==="RECONCILIATION_RECORDED"){
                const verify=document.createElement("button");verify.type="button";verify.textContent="Verify my existing payment identity";
                const evidence=document.createElement("p");evidence.setAttribute("role","status");
                verify.addEventListener("click",async()=>{
                  if(!csrf||current!==generation||!verify.isConnected||offerButton.disabled||verify.disabled)return;
                  verify.disabled=true;evidence.textContent="Checking the existing payment. No new charge.";
                  try{
                    const response=await fetch(endpoint+"/starter-offer",{method:"POST",credentials:"same-origin",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},
                      body:JSON.stringify({campaignId:row.campaignId,action:"VERIFY_PAYMENT_IDENTITY",offerId:result.offerId,offerSha256:result.offerSha256})});
                    if(current!==generation||!verify.isConnected)return;
                    if(!response.ok)throw Error("Payment identity could not be matched. Contact ALPHA support; do not pay again.");
                    const receipt=await response.json();
                    if(current!==generation||!verify.isConnected)return;
                    if(receipt.campaignId!==row.campaignId||receipt.offerId!==result.offerId||!uuid.test(receipt.reconciliationId||"")
                      ||receipt.payerMatchRecorded!==true||receipt.currentStripeStatusVerified!==true||receipt.cardholderIdentityVerified!==false
                      ||receipt.paymentAuthorized!==false||receipt.dispatchAuthorized!==false||receipt.release!=="HELD"
                      ||!Number.isFinite(Date.parse(receipt.payerMatchedAt)))throw Error("Unexpected payment identity receipt.");
                    evidence.textContent="Payment email matched and existing transaction verified at "+new Date(receipt.payerMatchedAt).toLocaleString()+". No additional payment taken.";
                  }catch(e){if(current===generation&&verify.isConnected)evidence.textContent=e.message;}
                  finally{if(current===generation&&verify.isConnected)verify.disabled=false;}
                });offerPanel.appendChild(verify);offerPanel.appendChild(evidence);
              }
            }
            if(result.packageEvidence!=null){
              const ev=result.packageEvidence,ack=result.packageReceipt;
              const sha=x=>typeof x==="string"&&/^[0-9a-f]{64}$/.test(x);
              if(!result.package||!uuid.test(ev.evidenceId)||!sha(ev.manifestSha256)||ev.status!=="HANDOFF_REPORTED"
                ||ev.outputsReported!==6||!Array.isArray(ev.outputs)||ev.outputs.length!==6
                ||ev.outputs.some((o,i)=>o?.id!==result.package.outputs[i].id||!sha(o.sha256))
                ||new Set(ev.outputs.map(o=>o.sha256)).size!==6
                ||(ack!=null&&(!uuid.test(ack.receiptId)||ack.evidenceId!==ev.evidenceId||ack.manifestSha256!==ev.manifestSha256||ack.status!=="CUSTOMER_RECEIPT_ACKNOWLEDGED")))throw Error("Unexpected package evidence.");
              const heading=document.createElement("p");heading.textContent=ack?"Package receipt acknowledged.":"ALPHA has recorded a six-output handoff. Confirm only after you actually receive all six outputs.";offerPanel.appendChild(heading);
              const details=document.createElement("details"),summary=document.createElement("summary");
              summary.textContent="View exact package references and checksums";details.appendChild(summary);
              const fingerprint=document.createElement("p");fingerprint.textContent="Manifest SHA-256: "+ev.manifestSha256;details.appendChild(fingerprint);
              const outputList=document.createElement("ul");
              ev.outputs.forEach((o,i)=>{const li=document.createElement("li");li.textContent=result.package.outputs[i].label+": "+o.sha256;outputList.appendChild(li);});
              details.appendChild(outputList);offerPanel.appendChild(details);
              if(result.privateCopyAccessEnabled===true&&(!result.packageRevision||result.packageRevisionDelivered===true)){
                const label=document.createElement("p");label.textContent="Private file copies (availability checked on request):";offerPanel.appendChild(label);
                for(const output of ev.outputs){
                  const isVideo=output.id==="short_vertical_or_social_video",isImage=output.id.startsWith("static_");
                  const outputLabel=result.package.outputs.find(x=>x.id===output.id).label;
                  const download=document.createElement("button");download.type="button";download.textContent=isVideo?"Load private advertisement video":"Download "+outputLabel;
                  download.addEventListener("click",async()=>{
                    if(current!==generation||!csrf||!card.isConnected||offerButton.disabled)return;
                    download.disabled=true;const epoch=packageEpoch;
                    const currentCopy=()=>current===generation&&epoch===packageEpoch&&card.isConnected&&download.isConnected&&!panel.hidden;
                    try{
                      const response=await fetch(endpoint+"/starter-offer",{method:"POST",credentials:"same-origin",cache:"no-store",
                        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({campaignId:row.campaignId,action:"DOWNLOAD_PACKAGE_OUTPUT",offerId:result.offerId,offerSha256:result.offerSha256,packageEvidenceId:ev.evidenceId,packageManifestSha256:ev.manifestSha256,packageOutputId:output.id})});
                      if(!response.ok)throw Error("Private copy unavailable. Contact ALPHA support.");
                      const expectedType=isVideo?"video/mp4":isImage?"image/png":"text/plain";
                      const contentType=(response.headers.get("content-type")||"").split(";")[0].trim().toLowerCase();
                      if(contentType!==expectedType)throw Error("Unexpected private file format.");
                      const max=isImage?16*1024*1024:isVideo?8*1024*1024:128*1024;
                      const length=Number(response.headers.get("content-length")||0);
                      if(length>max)throw Error("Unexpected file size.");
                      const reader=response.body?.getReader();if(!reader)throw Error("Private file unavailable.");
                      let total=0;const chunks=[];
                      try{for(;;){const {done,value}=await reader.read();if(done)break;total+=value.byteLength;if(total>max||!currentCopy())throw Error("Private file no longer available or exceeds the size limit.");chunks.push(value);}}finally{await reader.cancel().catch(()=>{});}
                      if(total<1)throw Error("Unexpected file size.");
                      const bytes=new Uint8Array(total);let offset=0;for(const part of chunks){bytes.set(part,offset);offset+=part.byteLength;}
                      const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),b=>b.toString(16).padStart(2,"0")).join("");
                      if(digest!==output.sha256)throw Error("File checksum mismatch.");
                      if(!currentCopy())return;
                      if(isVideo&&(bytes.length<12||String.fromCharCode(...bytes.slice(4,8))!=="ftyp"))throw Error("Invalid MP4 container.");
                      const ext=isImage?".png":isVideo?".mp4":".txt";
                      const url=URL.createObjectURL(new Blob([bytes],{type:expectedType}));previewUrls.push(url);packageUrls.push(url);
                      const a=document.createElement("a");a.href=url;a.download="alpha-"+output.id+ext;a.textContent="Save verified "+outputLabel;
                      if(isVideo){
                        const video=document.createElement("video");video.controls=true;video.preload="metadata";video.playsInline=true;video.style.maxWidth="100%";video.style.maxHeight="540px";video.setAttribute("aria-label","Private Starter advertisement video");
                        const playback=document.createElement("p");playback.setAttribute("role","status");playback.textContent="Private MP4 checksum verified. Loading video metadata…";
                        const active=()=>current===generation&&epoch===packageEpoch&&video.isConnected&&!panel.hidden;
                        video.addEventListener("loadedmetadata",()=>{if(active())playback.textContent="Video ready to play. Browser reports "+video.videoWidth+" × "+video.videoHeight+"; "+video.duration.toFixed(2)+" seconds. No receipt or approval recorded.";});
                        video.addEventListener("playing",()=>{if(active())playback.textContent="Playing the verified private advertisement. No receipt or approval recorded.";});
                        video.addEventListener("error",()=>{if(active())playback.textContent="Browser could not play this MP4. Save the verified file or contact ALPHA support.";});
                        download.replaceWith(video,playback,a);video.src=url;
                      }else download.replaceWith(a);
                    }catch(e){if(currentCopy())status.textContent=e.message;}finally{if(currentCopy())download.disabled=false;}
                  });offerPanel.appendChild(download);
                }
              }
              if(ack==null&&(!result.packageRevision||result.packageRevisionDelivered===true)){
                const confirm=document.createElement("button");confirm.type="button";confirm.textContent="Acknowledge receipt of all six outputs";
                confirm.addEventListener("click",()=>{if(window.confirm("Have you actually received all six outputs listed for this exact package? This confirms receipt only, not creative approval, waiver of revisions, or payment status."))serviceOffer("ACK_PACKAGE",result);});offerPanel.appendChild(confirm);
              }else if(ack!=null){const ref=document.createElement("p");ref.textContent="Receipt reference: "+ack.receiptId;offerPanel.appendChild(ref);}
              const rev=result.packageRevision;
              if(rev!=null){
                if(!uuid.test(rev.revisionId)||!uuid.test(rev.evidenceId)||!sha(rev.manifestSha256)||typeof rev.feedback!=="string"||!rev.feedback.trim()||rev.feedback.length>400
                  ||typeof result.packageRevisionDelivered!=="boolean"||(!result.packageRevisionDelivered&&(rev.evidenceId!==ev.evidenceId||rev.manifestSha256!==ev.manifestSha256)))throw Error("Unexpected revision record.");
                const p=document.createElement("p");p.textContent=result.packageRevisionDelivered?"Revised handoff reported; review the new package before acknowledging it.":"One included revision requested. Await revised package.";offerPanel.appendChild(p);
                const f=document.createElement("p");f.textContent="Revision feedback: "+rev.feedback;offerPanel.appendChild(f);
              }else if(result.packageRevisionDelivered===true)throw Error("Revised package without request.");
              else if(result.packageApproval==null){
                const label=document.createElement("label");label.textContent="Request your one included revision (1–400 characters)";
                const feedback=document.createElement("textarea");feedback.maxLength=400;feedback.rows=3;label.appendChild(feedback);offerPanel.appendChild(label);
                const requestRevision=document.createElement("button");requestRevision.type="button";requestRevision.textContent="Request included revision";
                requestRevision.addEventListener("click",()=>{const value=feedback.value.trim();if(!value||/[\x00-\x1f\x7f]/.test(value)){status.textContent="Enter revision feedback on one line.";return;}if(window.confirm("Submit your one included revision request for this exact package?"))serviceOffer("REQUEST_PACKAGE_REVISION",{...result,revisionFeedback:value});});offerPanel.appendChild(requestRevision);
              }
              const approval=result.packageApproval;
              if(approval!=null){
                if(!ack||!uuid.test(approval.approvalId)||approval.evidenceId!==ev.evidenceId||approval.manifestSha256!==ev.manifestSha256||approval.receiptId!==ack.receiptId)throw Error("Unexpected final approval record.");
                const p=document.createElement("p");p.textContent="Final creative approval recorded: "+approval.approvalId+". Contact support for any further issues.";offerPanel.appendChild(p);
              }else if(ack&&(!rev||result.packageRevisionDelivered===true)){
                const approve=document.createElement("button");approve.type="button";approve.textContent="Approve current package as final";
                approve.addEventListener("click",()=>{if(window.confirm("Have you reviewed and approved all six current outputs? This concludes the included revision workflow. It does not waive statutory rights or confirm payment."))serviceOffer("APPROVE_PACKAGE",result);});offerPanel.appendChild(approve);
              }
              const disclaimer=document.createElement("p");disclaimer.textContent="Receipt alone does not establish creative approval or confirm payment status. Contact support if any output is missing.";offerPanel.appendChild(disclaimer);
            }else if(result.packageReceipt!=null)throw Error("Receipt without matching handoff evidence.");
            const receipt=document.createElement("button");receipt.type="button";receipt.textContent="Save order acceptance record (TXT)";
            receipt.addEventListener("click",()=>{
              if(current!==generation||!csrf||panel.hidden||!card.isConnected||!receipt.isConnected||offerButton.disabled)return;
              const content=[
                "ALPHA GLOBAL MEDIA LLC — ORDER ACCEPTANCE RECORD",
                "Not a tax invoice, payment receipt, payment instruction or delivery confirmation.",
                "Order reference: "+result.offerId,
                "Campaign reference: "+row.campaignId,
                "Campaign name: "+row.name,
                "Offer fingerprint (SHA-256): "+result.offerSha256,
                "Accepted service price: USD 149.00",
                "Order status: ACCEPTED",
                "Readback saved (UTC): "+new Date().toISOString(),
                "",
                "Accepted scope:",result.scope,"","Accepted terms:",result.terms,
                "","Recorded order progress:",progress.textContent,
                "","Recorded creative progress:",creative.textContent,
                "","This record does not confirm current payment, refund, artwork delivery or campaign authorization."
              ].join("\n");
              const url=URL.createObjectURL(new Blob([content],{type:"text/plain;charset=utf-8"}));
              previewUrls.push(url);
              const link=document.createElement("a");link.href=url;
              link.download="alpha-order-"+result.offerId+".txt";link.textContent="Download order record";
              receipt.replaceWith(link);
            });
            offerPanel.appendChild(receipt);
            const help=document.createElement("a");help.href=window.alphaLaunchHref ? window.alphaLaunchHref("/support.html") : "https://alphacreativecontent.com/support.html";help.textContent="Contact ALPHA support about this order";offerPanel.appendChild(help);
            const refresh=document.createElement("button");refresh.type="button";refresh.textContent="Refresh order progress";
            refresh.addEventListener("click",()=>serviceOffer("STATUS"));offerPanel.appendChild(refresh);
          }
        }catch(e){if(current===generation&&card.isConnected){card.dataset.orderState="UNCHECKED";orderSummary.textContent="Order progress: current status unverified.";filterCampaigns();offerPanel.replaceChildren();status.textContent=e.message;}}
        finally{if(current===generation)offerButton.disabled=false;}
      }
      offerButton.addEventListener("click",()=>serviceOffer("STATUS"));
      list.appendChild(card);
    }
    filterCampaigns();
  }
  async function get(path) {
    return fetch(path,{credentials:"same-origin",cache:"no-store",headers:{"Accept":"application/json"}});
  }
  let draftDeepLinked = false;
  async function load() {
    const current = generation, sequence = ++loadSequence;
    const stillCurrent = () => current === generation && sequence === loadSequence && !el("profile-panel").hidden;
    csrf = null; save.disabled = true; refresh.disabled = true;
    disposePreviews(); list.replaceChildren(); count.textContent = "";
    readback.textContent = "Loading saved campaigns…";
    try {
      const session = await get("/api/auth/session");
      if (!stillCurrent()) return;
      if (!session.ok) throw Error("session");
      const data = await session.json();
      if (!stillCurrent()) return;
      if (!data.isAuthenticated || typeof data.csrfToken !== "string" || !data.csrfToken) throw Error("session");
      panel.hidden = false; tools.hidden = false;
      const response = await get(endpoint);
      if (!stillCurrent()) return;
      if (!response.ok) throw Error("readback");
      const rows = await response.json();
      if (!stillCurrent()) return;
      if (!validRows(rows)) throw Error("readback");
      csrf = data.csrfToken; render(rows); save.disabled = busy;
      readback.textContent = "Saved campaigns refreshed from your account.";
      // Ask Alpha deep link (#draft-panel): the panel is shown only after this authorized read; scroll once, then.
      if (location.hash === "#draft-panel" && !draftDeepLinked) { draftDeepLinked = true; panel.scrollIntoView({ block: "start" }); }
    } catch {
      if (!stillCurrent()) return;
      csrf = null; save.disabled = true;
      disposePreviews(); list.replaceChildren(); count.textContent = "";
      panel.hidden = false; tools.hidden = false;
      readback.textContent = "Unable to verify saved campaigns. Refresh saved campaigns or sign in again. Saving is paused until verification succeeds.";
    } finally { if (stillCurrent()) refresh.disabled = busy; }
  }
  search.addEventListener("input",filterCampaigns);
  refresh.addEventListener("click",()=>{if(!busy)load();});
  form.addEventListener("submit", async event => {
    event.preventDefault();
    if (busy || !csrf || panel.hidden) return;
    const n = name.value.trim(), b = brief.value.trim();
    if (!n || !b) return;
    if (!retry || retry.name !== n || retry.brief !== b)
      retry = {requestKey:crypto.randomUUID(),name:n,brief:b};
    const current = generation; busy = true; save.disabled = true; refresh.disabled = true;
    status.textContent = "Saving draft…";
    try {
      const response = await fetch(endpoint,{method:"POST",credentials:"same-origin",cache:"no-store",
        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(retry)});
      if (current !== generation) return;
      if (!response.ok) {status.textContent = "Draft not accepted. Refresh account status if your access changed. Retry the same draft if needed.";return;}
      const result = await response.json();
      if (current !== generation || !retry) return;
      if (result.campaignId !== retry.requestKey || result.status !== "DRAFT") throw new Error("Unexpected receipt");
      const unchanged = name.value.trim() === n && brief.value.trim() === b;
      retry = null;
      if (unchanged) form.reset();
      status.textContent = unchanged
        ? "Draft saved. No campaign launched and no charges incurred."
        : "Submitted draft saved. Your newer edits are still in the form and are not saved. No campaign launched and no charges incurred.";
      await load();
    } catch { if (current === generation) status.textContent = "Unable to confirm save. Retry the unchanged draft."; }
    finally { if (current === generation) {busy = false; save.disabled = !csrf; refresh.disabled = false;} }
  });
  document.addEventListener("alpha-profile-cleared",clear);
  document.addEventListener("alpha-profile-approved",load);
  clear();
  if (!el("profile-panel").hidden) load();
})();