(() => {
  "use strict";
  const el = id => document.getElementById(id);
  const status = el("status"), panel = el("panel"), file = el("manifest"), summary = el("summary");
  const review = el("review"), prepare = el("prepare"), recipe = el("recipe"), save = el("save");
  const fields = ["family","headline","cta"].map(el);
  const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
  const hex = /^[0-9a-f]{64}$/;
  const brandPanel = el("brand-panel"), draftButton = el("brand-draft"), confirmButton = el("brand-confirm"), approval = el("brand-approved");
  const brandKeys = ["brandName","niche","market","language","colors","font","goals","restrictions"];
  const brandInputs = ["name","niche","market","language","colors","font","goals","restrictions"].map(k=>el("brand-"+k));
  const readBrand = () => Object.fromEntries(brandKeys.map((k,i)=>[k,brandInputs[i].value.trim()]));
  const imagePanel = el("image-reservation"), imageReview = el("image-review"), imageReserve = el("image-reserve"),
    budgetApproval = el("image-budget-approved");
  let imageTarget = null, imageGrant = null, offerWorkspace = null;
  // Mirrors Bliss.Domain.CreativeAcademy.ReferenceLibrary.DoNotProduce (server-validated; unknown codes are refused).
  const REJECTION_CODES=["FLAT_LIGHTING","MUDDY_COLORS","WEAK_CONTRAST","GENERIC_AI_LOOK","UNREALISTIC_SKIN","ANATOMY_FAILURE","PRODUCT_REALISM_FAILURE","MATERIAL_REALISM_FAILURE","POOR_HIERARCHY","UNREADABLE_TYPOGRAPHY","OVERLOADED_COMPOSITION","WEAK_SCREEN_IMPACT","BRAND_DNA_VIOLATION","REFERENCE_TOO_SIMILAR","INVENTORY_GEOMETRY_FAILURE","QR_FAILURE"];
  let restoredOrder=null,factoryPackageVideo=null;
  const packageIds=["static_or_carousel_creative_1","static_or_carousel_creative_2","short_vertical_or_social_video","advertising_copy_set_1","advertising_copy_set_2","advertising_copy_set_3"];
  const packageFiles=packageIds.map((_,i)=>el("package-file-"+i));
  // Validate all selected copies locally before any upload. Server validation remains authoritative.
  function validPrivatePackageMedia(index,bytes){
    if(bytes.length<1||bytes.length>8*1024*1024)return false;
    if(index===0||index===1)return bytes.length>=24&&[137,80,78,71,13,10,26,10].every((n,i)=>bytes[i]===n);
    if(index===2)return bytes.length>=12&&[102,116,121,112].every((n,i)=>bytes[i+4]===n);
    if(index<3||index>5||bytes.length>128*1024)return false;
    try{const value=new TextDecoder("utf-8",{fatal:true}).decode(bytes);return !!value.trim()&&!/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/.test(value);}
    catch{return false;}
  }
  // Source-run references are selected only from the current staff readback;
  // the server independently resolves and validates every referenced original.
  function approvedPackageSources(order,ids,video=null){
    return ids.map((id,i)=>{
      if(!order)return null;
      if(i===2&&video&&!order.packageRevision&&video.offerId===order.offerId&&video.reconciliationId===order.reconciliationId&&(!order.packageEvidence||order.packageEvidence.outputs?.[2]?.sha256===video.sha256)&&order.paidArtwork?.some(r=>r.runId===video.videoRunId&&r.outputId===video.videoSourceOutputId&&r.artworkSha256===video.sourceArtworkSha256&&r.status==="SUCCEEDED_PENDING_REVIEW"&&r.qualityDecision==="PASS")&&/^[0-9a-f]{64}$/.test(video.videoManifestSha256||"")&&/^[0-9a-f]{64}$/.test(video.sha256||""))return video;
      if(i>=3&&Array.isArray(order.copySources)&&(!order.packageRevision||order.packageRevisionDelivered)){
        const c=order.copySources.filter(x=>x.outputId===id);
        if(c.length===1&&/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(c[0].sourceId||"")&&/^[0-9a-f]{64}$/.test(c[0].sha256||""))return {sourceCopyId:c[0].sourceId,sha256:c[0].sha256};
      }
      if(i>1||order.packageRevision||!Array.isArray(order.paidArtwork))return null;
      // Task 5: the approved run of an output is the one that PASSed (original or its correction retry; at most one can).
      const matches=order.paidArtwork.filter(r=>r.outputId===id&&r.qualityDecision==="PASS");
      if(matches.length!==1)return null;
      const r=matches[0];
      return r.status==="SUCCEEDED_PENDING_REVIEW"&&r.qualityDecision==="PASS"
        &&/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(r.runId||"")
        &&/^[0-9a-f]{64}$/.test(r.artworkSha256||"")
        ?{sourceRunId:r.runId,sha256:r.artworkSha256}:null;
    });
  }
  async function preflightPrivatePackage(files,expected,stillCurrent,sources=Array(6).fill(null)){
    if(files.length!==6||expected.length!==6||sources.length!==6||files.some((f,i)=>!sources[i]&&(!f||f.size<1||f.size>8*1024*1024)))throw Error("Choose each remaining file up to 8 MB; approved generated originals are used directly.");
    const checked=[];
    for(let i=0;i<6;i++){
      if(!stillCurrent())return null;
      if(sources[i]){
        const source=sources[i],id=i<2?source.sourceRunId:i>=3?source.sourceCopyId:source.videoRunId;
        if(!id||source.sha256!==expected[i].sha256||!/^[0-9a-f]{64}$/.test(source.sha256)||!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(id))throw Error("Generated original "+(i+1)+" does not match the recorded package.");
        checked.push({...source,sha:source.sha256});continue;
      }
      const bytes=new Uint8Array(await files[i].arrayBuffer());
      if(!validPrivatePackageMedia(i,bytes))throw Error("File "+(i+1)+" does not match the required PNG, MP4 or UTF-8 TXT format and size.");
      const sha=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),b=>b.toString(16).padStart(2,"0")).join("");
      if(sha!==expected[i].sha256)throw Error("File "+(i+1)+" does not match the recorded package.");
      checked.push({bytes,sha});
    }
    return stillCurrent()?checked:null;
  }
  const closureKeys=["acquisition","labor","creative","third-party","other","processor","refund"];
  const closureFields=closureKeys.map(k=>el("closure-"+k));
  const closureChecks=["closure-costs","closure-payment","closure-clear","closure-territory"].map(el);
  const closureCountry=el("closure-country"),allowedCountries=["ES","PT","RO","LT","CO","DO","PH","MY"];
  const closureReady=()=>packageReady()&&!!restoredOrder.packageApproval&&uuid.test(restoredOrder.packageApproval.approvalId)
    &&restoredOrder.packageApproval.evidenceId===restoredOrder.packageEvidence?.evidenceId
    &&restoredOrder.packageApproval.manifestSha256===restoredOrder.packageEvidence?.manifestSha256;
  function clearClosure(){closureFields.forEach(x=>x.value="");closureChecks.forEach(x=>x.checked=false);el("closure-evidence").value="";closureCountry.value="";el("closure-status").textContent="";}
  function closureCents(x){const v=x.value.trim();if(!/^\d{1,7}(?:\.\d{1,2})?$/.test(v))return null;const n=Math.round(Number(v)*100);return n<=100000000?n:null;}
  function syncClosurePreview(){
    const amounts=closureFields.map(closureCents),valid=amounts.every(n=>n!==null)&&amounts[6]<=14900;
    const active=closureReady()&&!restoredOrder.packageClosure;
    el("closure-preview").hidden=!active;
    const fmt=n=>"USD "+(n/100).toFixed(2);
    const total=valid?amounts.reduce((sum,n)=>sum+n,0):null;
    const contribution=total===null?null:14900-total;
    el("closure-preview-deductions").textContent=total===null?"—":fmt(total);
    el("closure-preview-contribution").textContent=contribution===null?"—":fmt(contribution);
    el("closure-preview-margin").textContent=contribution===null?"—":(100*contribution/14900).toFixed(2)+"%";
    el("closure-preview-status").textContent=!valid?"Enter all seven verified amounts; refunds cannot exceed USD 149.00. Blank amounts are not zero.":contribution<0?"Projected negative contribution. Review costs before recording; actual losses must still be recorded accurately.":"Review this provisional calculation before recording the operator-reported snapshot.";
  }
  const packageReady=()=>!!restoredOrder&&restoredOrder.milestone==="RECONCILIATION_RECORDED"&&uuid.test(restoredOrder.reconciliationId||"")&&restoredOrder.package?.version==="starter-2026-11-30"&&restoredOrder.package.outputs?.length===6&&restoredOrder.package.outputs.every((x,i)=>x?.id===packageIds[i]);
  const selectedSources=()=>approvedPackageSources(restoredOrder,packageIds,factoryPackageVideo);
  const copyEditors=packageFiles.slice(3).map((input,i)=>{const label=document.createElement("label"),box=document.createElement("textarea");label.textContent="Or enter reviewed advertising copy set "+(i+1)+" (up to 1200 characters) ";box.maxLength=1200;box.rows=4;label.appendChild(box);input.after(label);box.addEventListener("input",()=>{el("package-delivered").checked=false;sync();});return box;});
  const draftCopy=(i)=>i>=3?copyEditors[i-3].value:null;
  function clearPackage(){factoryPackageVideo=null;packageFiles.forEach(f=>f.value="");copyEditors.forEach(f=>f.value="");el("package-payment").checked=el("package-delivered").checked=el("package-copy-approved").checked=false;el("package-status").textContent=el("package-copy-status").textContent="";}
  const copyReady=()=>packageReady()&&restoredOrder.privateCopyAccessEnabled===true&&!!restoredOrder.packageEvidence
    &&(!restoredOrder.packageRevision||restoredOrder.packageRevisionDelivered===true)
    &&uuid.test(restoredOrder.packageEvidence.evidenceId)&&hex.test(restoredOrder.packageEvidence.manifestSha256)
    &&Array.isArray(restoredOrder.packageEvidence.outputs)&&restoredOrder.packageEvidence.outputs.length===6
    &&restoredOrder.packageEvidence.outputs.every((x,i)=>x?.id===packageIds[i]&&hex.test(x.sha256));
  let artworkRun = null, artworkCandidate = null, artworkVersion = 0, artworkUrl = null, artworkRetry = null, revisionReviewId=null;
  const artworkPanel = el("artwork-panel"), artwork = el("artwork"), artworkReview = el("artwork-review");
  const artworkFields = ["decision","custom","quality","original","geo","defect","rationale","preserve","repair"].map(k=>el("artwork-"+k));
  let manifest = null, brand = null, brandState = null, pendingBrand = null, busy = false, epoch = 0;
  let queuedCampaigns = [], queueLoading = false;
  const queueSelect=el("campaign-select"),queueRefresh=el("campaign-refresh"),queueOpen=el("campaign-open"),queueStatus=el("queue-status");
  const queueFilter=el("campaign-filter");
  const deliveryLabels={NO_MATCHING_RELEASE_RECORDED:"No matching release recorded",RELEASE_RECORDED:"Release recorded",DOWNLOAD_REQUEST_RECORDED:"Download requested",RECEIPT_ACKNOWLEDGED_RECORDED:"Receipt acknowledged",DELIVERY_REVIEW_REQUIRED:"Delivery review required",NOT_LOADED:"Delivery progress not loaded"};
  const visibleCampaign = row => ({all:()=>true,delivery:()=>["RELEASE_RECORDED","DOWNLOAD_REQUEST_RECORDED","RECEIPT_ACKNOWLEDGED_RECORDED","DELIVERY_REVIEW_REQUIRED","NO_MATCHING_RELEASE_RECORDED"].includes(row.deliveryMilestone),review:()=>row.orderMilestone==="REVIEW_REQUIRED",revision:()=>["ADVERTISER_REVISION_RECORDED","STAFF_REVISION_RECORDED"].includes(row.creativeMilestone),accepted:()=>["AWAITING_PAYMENT_INSTRUCTIONS","PAYMENT_INSTRUCTIONS_RECORDED","RECONCILIATION_RECORDED"].includes(row.orderMilestone),creative:()=>["RECIPE_NOT_RECORDED","RECIPE_RECORDED","IMAGE_RUN_RECORDED","IMAGE_RECORDED","STAFF_REVIEW_PENDING"].includes(row.creativeMilestone)})[queueFilter.value]?.()===true;
  function filterQueue(){
    for(const option of queueSelect.options){
      if(!option.value)continue;
      option.hidden=!queuedCampaigns.some(row=>row.campaignId===option.value&&visibleCampaign(row));
      option.disabled=option.hidden;
    }
    if(queueSelect.selectedOptions[0]?.disabled)queueSelect.value="";
    el("campaign-filter-status").textContent=queuedCampaigns.filter(visibleCampaign).length+" of "+queuedCampaigns.length+" loaded campaigns shown. Filter only; no authorization changes.";
    sync();
  }
  queueFilter.addEventListener("change",filterQueue);
  const unchanged = () => brandState && JSON.stringify(readBrand()) === JSON.stringify(brandState.fields);
  const get = path => fetch(path,{credentials:"same-origin",cache:"no-store",headers:{"Accept":"application/json"}});
  // Read-only advisory: never call the paid dispatch endpoint from this viewer.
  const geminiRead=el("gemini-receipt-load"),geminiStatus=el("gemini-receipt-status"),geminiContent=el("gemini-receipt-content");
  if(geminiRead&&geminiStatus&&geminiContent){
    let generation=0;
    geminiRead.addEventListener("click",async()=>{
      const current=++generation;
      geminiRead.disabled=true;geminiContent.hidden=true;geminiContent.textContent="";geminiStatus.textContent="Reading existing advisory…";
      try{
        const response=await get("/api/internal/gemini-second-opinion/receipt");
        if(!response.ok)throw Error("Advisory read unavailable (HTTP "+response.status+").");
        const data=await response.json();
        if(current!==generation)return;
        if(data.providerCall!==false||data.executionAuthorized!==false)throw Error("Unexpected receipt response.");
        const r=data.receipt;
        if(!r){geminiStatus.textContent="No receipt exists for the configured authorization.";return;}
        if(!uuid.test(r.id||"")||!["RESERVED","ANSWERED","UNKNOWN"].includes(r.status))throw Error("Invalid advisory receipt.");
        const money=v=>v==null?"Not reconciled":String(v)+" USD";
        geminiContent.textContent=[
          "Status: "+r.status,"Receipt: "+r.id,"Topic: "+r.topic,"Model: "+r.model,
          "Provider response: "+(r.providerResponseId??"Not available"),
          "Input tokens: "+(r.inputTokens??"Not available"),"Output tokens: "+(r.outputTokens??"Not available"),
          "Reservation: "+money(r.reservedUsd),"Metered estimate (not actual billing): "+money(r.meteredEstimateUsd),
          "Actual provider charge: "+money(r.actualUsd),"",r.advice??"No confirmed advisory text."
        ].join("\n");
        geminiContent.hidden=false;geminiStatus.textContent="Existing receipt loaded. No provider call or execution.";
      }catch(e){if(current===generation)geminiStatus.textContent=e.message;}
      finally{if(current===generation)geminiRead.disabled=false;}
    });
    window.addEventListener("pagehide",()=>{generation++;geminiContent.textContent="";geminiContent.hidden=true;geminiStatus.textContent="";geminiRead.disabled=false;});
  }
  // Pure view of the Bliss aggregate order envelope (kept separate for scripts/commercial-order-ledger-view.test.mjs).
  // Throws on any malformed, inconsistent or non-fresh envelope; never turns unknown into zero.
  const ORDER_LEDGER_MAX_AGE_MS=5*60*1000;
  function orderLedgerView(d,nowMs){
    const counts=["created","accepted","paid","fulfilled","refunded"],amounts=["contracted","paid","refunded"];
    const nn=v=>v===null||Number.isSafeInteger(v)&&v>=0;
    const keys=o=>o&&typeof o==="object"&&!Array.isArray(o)?Object.keys(o).sort().join(","):"";
    if(keys(d)!=="amounts_usd_cents,authority,environment,excluded_test_or_fixture_orders,generated_utc,ledger_status,orders,schema"
      ||d.schema!=="alpha.bliss-commercial-orders-readback/v1"||!["live","test"].includes(d.environment)
      ||!["CONNECTED","UNAVAILABLE"].includes(d.ledger_status)
      ||keys(d.orders)!==[...counts].sort().join(",")||!counts.every(k=>nn(d.orders[k]))
      ||keys(d.amounts_usd_cents)!==[...amounts].sort().join(",")||!amounts.every(k=>nn(d.amounts_usd_cents[k]))
      ||!nn(d.excluded_test_or_fixture_orders)
      ||keys(d.authority)!=="fulfillment,outreach,payment"||d.authority.payment!==false||d.authority.outreach!==false||d.authority.fulfillment!==false)
      throw Error("Unexpected order ledger response.");
    if(typeof d.generated_utc!=="string"||!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(d.generated_utc))throw Error("Order ledger timestamp invalid.");
    const generated=Date.parse(d.generated_utc);
    if(!Number.isFinite(generated)||generated>nowMs+60000||nowMs-generated>ORDER_LEDGER_MAX_AGE_MS)throw Error("Order ledger snapshot is not current. Read again.");
    const values=[...counts.map(k=>d.orders[k]),...amounts.map(k=>d.amounts_usd_cents[k]),d.excluded_test_or_fixture_orders];
    if(d.ledger_status==="UNAVAILABLE"&&values.some(v=>v!==null))throw Error("Unexpected order ledger response.");
    const o=d.orders,a=d.amounts_usd_cents;
    if(o.refunded!==null||a.refunded!==null||(o.accepted!==null&&o.created!==null&&o.accepted>o.created)
      ||(o.paid!==null&&o.accepted!==null&&o.paid>o.accepted)||(o.fulfilled!==null&&o.paid!==null&&o.fulfilled>o.paid)
      ||(a.paid!==null&&o.paid!==null&&a.paid!==o.paid*14900)||(a.contracted!==null&&(o.accepted===null||a.contracted!==o.accepted*14900)))
      throw Error("Order ledger figures are inconsistent.");
    const shown=v=>v===null?"Unknown":String(v),usd=v=>v===null?"Unknown":"USD "+(v/100).toFixed(2);
    const state=d.ledger_status==="UNAVAILABLE"?"UNAVAILABLE":d.environment==="test"?"TEST":"LIVE";
    const label={LIVE:"Live production ledger",TEST:"TEST DATA — not production revenue",UNAVAILABLE:"Unavailable — no figures are known"}[state];
    return {state,staleAt:generated+ORDER_LEDGER_MAX_AGE_MS,rows:[["Ledger",label],["Generated (UTC)",d.generated_utc],
      ["Offers created",shown(o.created)],["Offers accepted",shown(o.accepted)],["Paid orders (historically reconciled)",shown(o.paid)],
      ["Fulfilled orders",shown(o.fulfilled)],["Refunded orders",shown(o.refunded)],
      ["Contracted",usd(a.contracted)],["Reconciled payments (not net cash)",usd(a.paid)],
      ["Test or fixture orders excluded",shown(d.excluded_test_or_fixture_orders)]],
      note:state==="UNAVAILABLE"?"The Bliss ledger could not be read. Nothing is shown as zero."
        :state==="TEST"?"Test environment figures. Never report these as production revenue."
        :o.created===null?"Created and accepted are unknown while unpaid offers cannot be told apart from test records.":"Read-only. No payment, outreach or fulfillment authority."};
  }
  function customerValueView(d,nowMs){
    const names=["paying_advertisers","repeat_paying_advertisers","historical_paid_orders","historical_gross_usd_cents","mean_historical_gross_per_paying_advertiser_usd_cents","predicted_lifetime_value_usd_cents","recurring_revenue_usd_cents","net_revenue_usd_cents"];
    const keys=o=>o&&typeof o==="object"&&!Array.isArray(o)?Object.keys(o).sort().join(","):"";
    if(keys(d)!==["schema","generated_utc","environment","ledger_status","authority",...names].sort().join(",")
      ||d.schema!=="alpha.bliss-customer-value/v1"||!["live","test"].includes(d.environment)||!["CONNECTED","UNAVAILABLE"].includes(d.ledger_status)
      ||keys(d.authority)!=="fulfillment,outreach,payment"||d.authority.payment!==false||d.authority.outreach!==false||d.authority.fulfillment!==false)
      throw Error("Unexpected customer value response.");
    if(typeof d.generated_utc!=="string"||!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(d.generated_utc))throw Error("Customer value timestamp invalid.");
    const generated=Date.parse(d.generated_utc);
    if(!Number.isFinite(generated)||generated>nowMs+60000||nowMs-generated>ORDER_LEDGER_MAX_AGE_MS)throw Error("Customer value snapshot is not current. Read again.");
    const [customers,repeat,orders,gross,mean,predicted,recurring,net]=names.map(k=>d[k]);
    if(predicted!==null||recurring!==null||net!==null)throw Error("Unexpected customer value response.");
    if(d.ledger_status==="UNAVAILABLE"){
      if(names.some(k=>d[k]!==null))throw Error("Unexpected customer value response.");
    }else if(![customers,repeat,orders,gross].every(n=>Number.isSafeInteger(n)&&n>=0)
      ||repeat>customers||orders<customers+repeat||gross!==orders*14900
      ||(customers===0?(orders!==0||mean!==null):(!Number.isFinite(mean)||Math.abs(mean-gross/customers)>0.000001)))
      throw Error("Customer value figures are inconsistent.");
    const shown=v=>v===null?"Unknown":String(v),usd=v=>v===null?"Unknown":"USD "+(v/100).toFixed(2);
    const state=d.ledger_status==="UNAVAILABLE"?"UNAVAILABLE":d.environment==="test"?"TEST":"LIVE";
    const label={LIVE:"Live production ledger",TEST:"TEST DATA — not production revenue",UNAVAILABLE:"Unavailable — no figures are known"}[state];
    return {state,staleAt:generated+ORDER_LEDGER_MAX_AGE_MS,rows:[["Ledger",label],["Generated (UTC)",d.generated_utc],
      ["Paying advertisers",shown(customers)],["Repeat paying advertisers",shown(repeat)],["Historical paid Starter orders",shown(orders)],
      ["Historical gross (not net cash)",usd(gross)],["Mean historical gross per paying advertiser",usd(mean)],
      ["Predicted lifetime value",usd(predicted)],["Recurring revenue",usd(recurring)],["Net revenue",usd(net)]],
      note:state==="UNAVAILABLE"?"Customer value ledger unavailable. Nothing is shown as zero.":state==="TEST"?"Test environment figures. Never report these as production revenue.":"Historical reconciled Starter payments only; not a forecast, subscription or profit measure."};
  }
  // AGM-019-T11 staff customer lifecycle: read-only, derived held candidates only, unknown never zero.
  function customerLifecycleView(d,nowMs){
    const bad=()=>{throw Error("Unexpected customer lifecycle response.");};
    const keys=o=>o&&typeof o==="object"&&!Array.isArray(o)?Object.keys(o).sort().join(","):"";
    const cents=v=>v===null||(Number.isSafeInteger(v)&&v>=0);
    const count=v=>v===null||(Number.isSafeInteger(v)&&v>=0);
    const recurringOk=r=>keys(r)==="basis,recurring_revenue_usd_cents,renewal,repeat_purchases_are_recurring_revenue,starter_package_billing"
      &&r.recurring_revenue_usd_cents===null&&r.basis==="NO_SUBSCRIPTION_OR_CONTRACT_LEDGER_IN_BLISS"&&r.starter_package_billing==="ONE_TIME"
      &&r.repeat_purchases_are_recurring_revenue===false&&r.renewal==="NOT_APPLICABLE_ONE_TIME_PACKAGE";
    const costOk=c=>keys(c)==="compute_cost_usd_cents,manufacturing_capacity,processor_fees_usd_cents,profit_usd_cents,repeat_customer_cost"
      &&c.repeat_customer_cost==="NOT_ESTABLISHED"&&c.manufacturing_capacity==="NOT_ESTABLISHED"
      &&c.compute_cost_usd_cents===null&&c.processor_fees_usd_cents===null&&c.profit_usd_cents===null;
    const authorityOk=a=>keys(a)==="message,offer,outreach,payment,subscription"&&Object.values(a).every(v=>v===false);
    // AGM-015 T11 (schema v2): retention timing from verified signed payment receipts (one-time repeat, never
    // renewal), sustainable profitability before unmetered compute (never net profit) and referral status (no
    // approved program). v1 stays accepted exactly as before, and must not carry any v2 field.
    const utc=v=>v===null||(typeof v==="string"&&/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(v)&&Number.isFinite(Date.parse(v)));
    const signedCents=v=>v===null||Number.isSafeInteger(v);
    const PROFIT=["POSITIVE_BEFORE_UNMETERED_COMPUTE","NOT_POSITIVE_BEFORE_UNMETERED_COMPUTE","UNKNOWN","NO_COMPLETED_ORDER"];
    const V1="alpha.bliss-customer-lifecycle/v1",V2="alpha.bliss-customer-lifecycle/v2",V2_BLOCKS=["retention","sustainable_profitability","referrals"];
    const retentionOk=(r,complete,t)=>keys(r)==="basis,renewal_readiness,repeat_interval_days,repeat_purchases_are_renewals"
      &&r.basis==="SIGNED_STRIPE_RECEIPT_RECEIVED_TIMES"&&r.repeat_purchases_are_renewals===false&&r.renewal_readiness==="NOT_APPLICABLE_ONE_TIME_PACKAGE"
      &&(r.repeat_interval_days===null||(complete&&keys(r.repeat_interval_days)==="count,max,median_lower,min"
        &&Number.isSafeInteger(r.repeat_interval_days.count)&&r.repeat_interval_days.count>=0
        &&(r.repeat_interval_days.count===0?["min","median_lower","max"].every(k=>r.repeat_interval_days[k]===null)
          :["min","median_lower","max"].every(k=>Number.isSafeInteger(r.repeat_interval_days[k])&&r.repeat_interval_days[k]>=0)
            &&r.repeat_interval_days.min<=r.repeat_interval_days.median_lower&&r.repeat_interval_days.median_lower<=r.repeat_interval_days.max)
        &&r.repeat_interval_days.count===t.repeat_one_time_orders));
    const sustainKeys="advertisers_not_positive,advertisers_positive,advertisers_unknown,basis,closure_review_required,completed_orders,current_contribution_known_orders,current_contribution_usd_cents,net_profit_established,non_positive_completed_orders,unmetered_compute_included,validated_closures";
    const sustainCounts=["completed_orders","validated_closures","closure_review_required","current_contribution_known_orders","non_positive_completed_orders","advertisers_positive","advertisers_not_positive","advertisers_unknown"];
    const sustainOk=(p,complete)=>keys(p)===sustainKeys&&p.basis==="CURRENT_STRIPE_REFUNDS_OPERATOR_COSTS_BEFORE_UNMETERED_COMPUTE"
      &&p.net_profit_established===false&&p.unmetered_compute_included===false&&signedCents(p.current_contribution_usd_cents)
      &&(complete?sustainCounts.every(k=>Number.isSafeInteger(p[k])&&p[k]>=0)&&p.validated_closures<=p.completed_orders
        &&p.current_contribution_known_orders<=p.validated_closures&&p.non_positive_completed_orders<=p.current_contribution_known_orders
        &&(p.current_contribution_usd_cents===null)===(p.current_contribution_known_orders!==p.completed_orders)
        :sustainCounts.every(k=>p[k]===null)&&p.current_contribution_usd_cents===null);
    // Per-order profitability (v2): POSITIVE = every completed order known and positive; NOT_POSITIVE = at least one
    // completed order known non-positive; UNKNOWN = none known non-positive, at least one unknown.
    const profitRowOk=a=>{
      if(!count(a.validatedClosures)||!count(a.nonPositiveCompletedOrders)||!signedCents(a.currentContributionCents)
        ||!(a.profitability===null||PROFIT.includes(a.profitability))||![a.firstPaymentReceiptUtc,a.lastPaymentReceiptUtc,a.lastClosedUtc].every(utc)
        ||(a.firstPaymentReceiptUtc===null)!==(a.lastPaymentReceiptUtc===null)
        ||(a.firstPaymentReceiptUtc!==null&&(a.firstPaymentReceiptUtc>a.lastPaymentReceiptUtc||!(a.paidOrders>0))))return false;
      if(a.paidOrders===null)return a.profitability===null&&a.validatedClosures===null&&a.nonPositiveCompletedOrders===null
        &&a.currentContributionCents===null&&a.firstPaymentReceiptUtc===null&&a.lastClosedUtc===null;
      if(a.profitability===null||a.validatedClosures===null||a.nonPositiveCompletedOrders===null||a.completedOrders===null
        ||a.validatedClosures>a.completedOrders||a.nonPositiveCompletedOrders>a.validatedClosures
        ||(a.lastClosedUtc!==null&&a.validatedClosures===0)
        ||(a.currentContributionCents!==null&&!(a.completedOrders>0&&a.validatedClosures===a.completedOrders))
        ||(a.nonPositiveCompletedOrders>0)!==a.reasons.includes("CONTRIBUTION_NOT_POSITIVE"))return false;
      switch(a.profitability){
        case "POSITIVE_BEFORE_UNMETERED_COMPUTE":return a.currentContributionCents>0&&a.nonPositiveCompletedOrders===0;
        case "NOT_POSITIVE_BEFORE_UNMETERED_COMPUTE":return a.nonPositiveCompletedOrders>0;
        case "UNKNOWN":return a.completedOrders>0&&a.currentContributionCents===null&&a.nonPositiveCompletedOrders===0;
        default:return a.completedOrders===0&&a.currentContributionCents===null;
      }
    };
    const referralsOk=r=>keys(r)==="eligible_advertisers,proposals,status"&&r.status==="NO_APPROVED_REFERRAL_PROGRAM"&&r.eligible_advertisers===null
      &&Array.isArray(r.proposals)&&r.proposals.length===0;
    if(!d||![V1,V2].includes(d.schema)||!["live","test"].includes(d.environment)||!["CONNECTED","UNAVAILABLE"].includes(d.ledger_status)
      ||!recurringOk(d.recurring)||!costOk(d.cost_and_profit)||!authorityOk(d.authority))bad();
    if(typeof d.generated_utc!=="string"||!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(d.generated_utc))throw Error("Customer lifecycle timestamp invalid.");
    const generated=Date.parse(d.generated_utc);
    if(!Number.isFinite(generated)||generated>nowMs+60000||nowMs-generated>ORDER_LEDGER_MAX_AGE_MS)throw Error("Customer lifecycle snapshot is not current. Read again.");
    const usd=v=>v===null?"Unknown":"USD "+(v/100).toFixed(2),shown=v=>v===null?"Unknown":String(v);
    if(d.ledger_status==="UNAVAILABLE"){
      if(d.completeness!=="UNAVAILABLE"||d.totals!==null||d.advertisers!==null||V2_BLOCKS.some(k=>k in d))bad();
      return {state:"UNAVAILABLE",staleAt:generated+ORDER_LEDGER_MAX_AGE_MS,rows:[["Ledger","Unavailable — no figures are known"]],
        note:"Customer lifecycle ledger unavailable. Nothing is shown as zero."};
    }
    const t=d.totals;
    const totalKeys="current_refunded_usd_cents,eligible_for_human_review,first_orders,historical_gross_usd_cents,paying_advertisers,processor_fees_included,realized_net_of_refunds_usd_cents,repeat_one_time_gross_usd_cents,repeat_one_time_orders,repeat_paying_advertisers";
    if(!["COMPLETE","INCOMPLETE_REVIEW_REQUIRED"].includes(d.completeness)||keys(t)!==totalKeys||t.processor_fees_included!==false
      ||!Array.isArray(d.advertisers)||d.advertisers.length>50||typeof d.advertisers_truncated!=="boolean"||d.predicted_lifetime_value_usd_cents!==null
      ||d.additional_services?.status!=="NO_APPROVED_ADDITIONAL_SERVICE_CATALOG"||!Array.isArray(d.additional_services.proposals)||d.additional_services.proposals.length)bad();
    const complete=d.completeness==="COMPLETE",v2=d.schema===V2;
    if(v2?!retentionOk(d.retention,complete,t)||!sustainOk(d.sustainable_profitability,complete)||!referralsOk(d.referrals)
      :V2_BLOCKS.some(k=>k in d))bad();
    const exact=["paying_advertisers","repeat_paying_advertisers","first_orders","repeat_one_time_orders","historical_gross_usd_cents","repeat_one_time_gross_usd_cents","eligible_for_human_review"];
    if(complete?!exact.every(k=>Number.isSafeInteger(t[k])&&t[k]>=0):!exact.every(k=>t[k]===null))throw Error("Customer lifecycle figures are inconsistent.");
    if(!cents(t.current_refunded_usd_cents)||!cents(t.realized_net_of_refunds_usd_cents))throw Error("Customer lifecycle figures are inconsistent.");
    if(complete&&(t.first_orders!==t.paying_advertisers||t.repeat_paying_advertisers>t.paying_advertisers
      ||t.historical_gross_usd_cents!==(t.first_orders+t.repeat_one_time_orders)*14900||t.repeat_one_time_gross_usd_cents!==t.repeat_one_time_orders*14900
      ||(t.current_refunded_usd_cents!==null&&t.current_refunded_usd_cents>t.historical_gross_usd_cents)
      ||(t.realized_net_of_refunds_usd_cents!==null&&(t.current_refunded_usd_cents===null
        ||t.realized_net_of_refunds_usd_cents!==t.historical_gross_usd_cents-t.current_refunded_usd_cents))))
      throw Error("Customer lifecycle figures are inconsistent.");
    if(!complete&&(t.current_refunded_usd_cents!==null||t.realized_net_of_refunds_usd_cents!==null))throw Error("Customer lifecycle figures are inconsistent.");
    const seen=new Set();let eligibleRows=0;
    const rowKeys=v2?"advertiserId,completedOrders,currentContributionCents,currentRefundedCents,firstPaymentReceiptUtc,heldCandidates,historicalGrossCents,lastClosedUtc,lastPaymentReceiptUtc,nonPositiveCompletedOrders,openOrders,paidOrders,profitability,realizedNetOfRefundsCents,reasons,repeatEligibility,repeatOrders,validatedClosures"
      :"advertiserId,completedOrders,currentRefundedCents,heldCandidates,historicalGrossCents,openOrders,paidOrders,realizedNetOfRefundsCents,reasons,repeatEligibility,repeatOrders";
    const candidateKeys="basis,currency,derivedOnRead,durableOffer,manufacturingEstablished,messageSent,offerCreated,paymentAuthorized,priceCents,recurring,status,type";
    const rows=[["Ledger",{live:"Live production ledger",test:"TEST DATA — not production revenue"}[d.environment]],["Generated (UTC)",d.generated_utc],
      ["Completeness",complete?"Complete":"Incomplete — review required; totals unknown and candidates suppressed"],
      ["Paying advertisers",shown(t.paying_advertisers)],["Repeat paying advertisers",shown(t.repeat_paying_advertisers)],
      ["Repeat one-time orders (not recurring)",shown(t.repeat_one_time_orders)],["Historical gross (not net cash)",usd(t.historical_gross_usd_cents)],
      ["Repeat one-time gross",usd(t.repeat_one_time_gross_usd_cents)],["Current refunded",usd(t.current_refunded_usd_cents)],
      ["Realized net of refunds (before fees)",usd(t.realized_net_of_refunds_usd_cents)],
      ["Recurring revenue","Unknown — no subscription or contract ledger; Starter is a one-time package"],
      ["Repeat-customer cost and profit","Not established"],["Manufacturing capacity","Not established"],
      ["Held candidates for human review",shown(t.eligible_for_human_review)]];
    const sp=d.sustainable_profitability;
    if(v2)rows.splice(rows.length-1,0,
      ["Completed orders with validated closure",shown(d.sustainable_profitability.validated_closures)+" of "+shown(d.sustainable_profitability.completed_orders)
        +(d.sustainable_profitability.closure_review_required?" ("+d.sustainable_profitability.closure_review_required+" closure records need review)":"")],
      ["Current contribution of completed orders (before unmetered compute; not net profit)",
        d.sustainable_profitability.current_contribution_usd_cents===null?"Unknown":(d.sustainable_profitability.current_contribution_usd_cents<0?"-":"")
          +"USD "+(Math.abs(d.sustainable_profitability.current_contribution_usd_cents)/100).toFixed(2)],
      ["Days between repeat one-time orders (not renewals)",d.retention.repeat_interval_days===null?"Unknown"
        :d.retention.repeat_interval_days.count===0?"No repeat orders":"min "+d.retention.repeat_interval_days.min+", median "
          +d.retention.repeat_interval_days.median_lower+", max "+d.retention.repeat_interval_days.max+" ("+d.retention.repeat_interval_days.count+" gaps)"],
      ["Renewal readiness","Not applicable — Starter is a one-time package"],
      ["Referral eligibility","None — no approved referral program"]);
    for(const a of d.advertisers){
      if(keys(a)!==rowKeys||!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(a.advertiserId)||seen.has(a.advertiserId)
        ||![a.paidOrders,a.completedOrders,a.openOrders,a.repeatOrders].every(count)||![a.historicalGrossCents,a.currentRefundedCents,a.realizedNetOfRefundsCents].every(cents)
        ||!Array.isArray(a.reasons)||!a.reasons.every(r=>typeof r==="string"&&/^[A-Z_]+$/.test(r))||!Array.isArray(a.heldCandidates)
        ||!["ELIGIBLE_FOR_HUMAN_REVIEW","NOT_ELIGIBLE","SUPPRESSED_INCOMPLETE_LEDGER"].includes(a.repeatEligibility)
        ||(v2&&!profitRowOk(a)))bad();
      seen.add(a.advertiserId);
      if((a.repeatEligibility==="SUPPRESSED_INCOMPLETE_LEDGER")===complete)bad();
      const eligible=a.repeatEligibility==="ELIGIBLE_FOR_HUMAN_REVIEW";
      if(eligible){eligibleRows++;
        if(a.heldCandidates.length!==1||a.reasons.length)bad();
        const c=a.heldCandidates[0];
        if(keys(c)!==candidateKeys||c.type!=="REPEAT_STARTER_PACKAGE"||c.priceCents!==14900||c.currency!=="USD"||c.basis!=="EXISTING_APPROVED_STARTER_PRICE"
          ||c.status!=="HELD_FOR_HUMAN_REVIEW"||c.derivedOnRead!==true||c.durableOffer!==false||c.offerCreated!==false||c.messageSent!==false
          ||c.recurring!==false||c.manufacturingEstablished!==false||c.paymentAuthorized!==false)bad();
      }else if(a.heldCandidates.length)bad();
      const status=eligible?"repeat Starter (USD 149) candidate derived for human review — not an offer, not authorized for manufacturing or payment"
        :a.repeatEligibility==="SUPPRESSED_INCOMPLETE_LEDGER"?"suppressed: ledger incomplete":"not eligible: "+(a.reasons.join(", ")||"—");
      const profit=!v2?"":" ("+({POSITIVE_BEFORE_UNMETERED_COMPUTE:"every completed order's contribution positive before unmetered compute",
        NOT_POSITIVE_BEFORE_UNMETERED_COMPUTE:a.nonPositiveCompletedOrders+" completed order(s) with non-positive contribution",
        UNKNOWN:"prior contribution unknown",NO_COMPLETED_ORDER:"no completed order"}[a.profitability]||"profitability unknown")
        +(a.lastPaymentReceiptUtc===null?"":"; last payment receipt "+a.lastPaymentReceiptUtc.slice(0,10))+")";
      rows.push(["Advertiser "+a.advertiserId,"Paid "+shown(a.paidOrders)+", completed "+shown(a.completedOrders)+", open "+shown(a.openOrders)
        +profit+" — "+status]);
    }
    if(complete&&(d.advertisers_truncated?eligibleRows>t.eligible_for_human_review:eligibleRows!==t.eligible_for_human_review))
      throw Error("Customer lifecycle figures are inconsistent.");
    // v2 aggregate figures must equal the listed rows when the list is complete (sums are bounds when truncated).
    if(v2&&complete){
      const sum=k=>d.advertisers.reduce((n,a)=>n+a[k],0),by=p=>d.advertisers.filter(a=>a.profitability===p).length;
      const pairs=[[sp.completed_orders,sum("completedOrders")],[sp.validated_closures,sum("validatedClosures")],
        [sp.non_positive_completed_orders,sum("nonPositiveCompletedOrders")],[sp.advertisers_positive,by("POSITIVE_BEFORE_UNMETERED_COMPUTE")],
        [sp.advertisers_not_positive,by("NOT_POSITIVE_BEFORE_UNMETERED_COMPUTE")],[sp.advertisers_unknown,by("UNKNOWN")]];
      if(sp.advertisers_positive+sp.advertisers_not_positive+sp.advertisers_unknown>t.paying_advertisers
        ||pairs.some(([total,rows])=>d.advertisers_truncated?rows>total:rows!==total))throw Error("Customer lifecycle figures are inconsistent.");
    }
    if(d.advertisers_truncated)rows.push(["Advertisers","More than 50; list truncated"]);
    return {state:d.environment==="test"?"TEST":"LIVE",staleAt:generated+ORDER_LEDGER_MAX_AGE_MS,rows,
      note:"Read-only. Candidates are derived on each read for human review; they are not offers. No offer, message, subscription, price or payment is created."};
  }
  const ordersButton=el("commercial-orders-load"),ordersStatus=el("commercial-orders-status"),ordersContent=el("commercial-orders-content");
  const customerValueButton=el("commercial-customer-value-load");
  const customerLifecycleButton=el("commercial-customer-lifecycle-load");
  if(ordersButton&&ordersStatus&&ordersContent){
    let ordersGeneration=0,staleTimer=null;
    const clearOrders=()=>{if(staleTimer)clearTimeout(staleTimer);staleTimer=null;ordersContent.replaceChildren();ordersContent.hidden=true;};
    const busy=value=>{ordersButton.disabled=value;if(customerValueButton)customerValueButton.disabled=value;if(customerLifecycleButton)customerLifecycleButton.disabled=value;};
    const loadOrders=async(mode="orders")=>{
      const current=++ordersGeneration;busy(true);clearOrders();
      ordersStatus.textContent=mode==="customer-value"?"Reading historical customer value…":mode==="customer-lifecycle"?"Reading customer lifecycle…":"Reading the Bliss order ledger…";
      try{
        await session();const response=await get("/api/internal/commercial-opportunities/orders"+(mode==="orders"?"":"?view="+mode));
        if(!response.ok)throw Error("Order ledger unavailable (HTTP "+response.status+").");
        const render=mode==="customer-value"?customerValueView:mode==="customer-lifecycle"?customerLifecycleView:orderLedgerView;
        const view=render(await response.json(),Date.now());if(current!==ordersGeneration)return;
        for(const [k,v] of view.rows){const dt=document.createElement("dt"),dd=document.createElement("dd");dt.textContent=k;dd.textContent=v;ordersContent.append(dt,dd);}
        ordersContent.dataset.state=view.state;ordersContent.hidden=false;ordersStatus.textContent=view.note;
        // An aged snapshot is never presented as current: hide it and require a fresh read.
        staleTimer=setTimeout(()=>{if(current!==ordersGeneration)return;clearOrders();ordersStatus.textContent="Order ledger snapshot is more than five minutes old. Read again for current figures.";},
          Math.max(0,view.staleAt-Date.now()));
      }catch(e){if(current===ordersGeneration){clearOrders();ordersStatus.textContent=e.message;}}
      finally{if(current===ordersGeneration)busy(false);}
    };
    ordersButton.addEventListener("click",()=>loadOrders("orders"));
    if(customerValueButton)customerValueButton.addEventListener("click",()=>loadOrders("customer-value"));
    if(customerLifecycleButton)customerLifecycleButton.addEventListener("click",()=>loadOrders("customer-lifecycle"));
    window.addEventListener("pagehide",()=>{ordersGeneration++;clearOrders();ordersStatus.textContent="";busy(false);});
  }
  const provId=el("offer-provenance-id"),provKind=el("offer-provenance-kind"),provEvidence=el("offer-provenance-evidence"),
    provReviewed=el("offer-provenance-reviewed"),provSubmit=el("offer-provenance-submit"),provStatus=el("offer-provenance-status");
  if(provId&&provKind&&provEvidence&&provReviewed&&provSubmit&&provStatus){
    provSubmit.addEventListener("click",async()=>{
      const offerId=provId.value.trim().toLowerCase(),evidence=provEvidence.value.trim().toLowerCase();
      if(!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(offerId)||!["LIVE_CUSTOMER","TEST_OR_FIXTURE"].includes(provKind.value)
        ||evidence!==""&&(!/^[0-9a-f]{64}$/.test(evidence)||provKind.value!=="TEST_OR_FIXTURE")||!provReviewed.checked){provStatus.textContent="Enter an offer ID and provenance, confirm review, and add owner evidence only for a test record.";return;}
      if(!window.confirm("Permanently record this offer as "+(provKind.value==="LIVE_CUSTOMER"?"a genuine customer offer":"a test or fixture record")+"? This cannot be changed."))return;
      provSubmit.disabled=true;provStatus.textContent="Recording…";
      try{
        const csrf=await session();
        const r=await fetch("/api/internal/creative-preparation/starter-offer-provenance",{method:"POST",credentials:"same-origin",cache:"no-store",
          headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({offerId,provenance:provKind.value,ownerEvidenceSha256:evidence===""?null:evidence,provenanceReviewed:true})});
        const d=await r.json().catch(()=>({}));
        provStatus.textContent=r.ok?(d.replay?"Already recorded with the same provenance.":"Provenance recorded ("+d.basis+"). Read the order ledger again."):(d.error||"Not recorded (HTTP "+r.status+").");
      }catch(e){provStatus.textContent=e.message;}finally{provSubmit.disabled=false;}
    });
  }
  // Pumpkin Principle: retained unmatched demand is reconsidered on request; staff form and review exact candidates.
  const latentLoad=el("latent-demand-load"),latentStatus=el("latent-demand-status"),latentList=el("latent-demand-list");
  if(latentLoad&&latentStatus&&latentList){
    let latentGeneration=0;
    const post=async(path,body)=>{const csrf=await session();return fetch(path,{method:"POST",credentials:"same-origin",cache:"no-store",
      headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});};
    const reviewControls=(card,matchId,evaluationId,current)=>{
      const decision=document.createElement("select"),rationale=document.createElement("textarea"),box=document.createElement("input"),
        label=document.createElement("label"),submit=document.createElement("button"),out=document.createElement("p");
      for(const v of ["APPROVE","REJECT","HOLD"]){const o=document.createElement("option");o.value=v;o.textContent=v;decision.appendChild(o);}
      decision.setAttribute("aria-label","Review decision");rationale.maxLength=2000;rationale.rows=3;rationale.placeholder="Review rationale (10–2000 characters)";
      box.type="checkbox";label.append(box,document.createTextNode(" I reviewed the creator, opportunity and rule evidence."));
      submit.type="button";submit.textContent="Record review decision";out.setAttribute("role","status");
      submit.addEventListener("click",async()=>{
        if(current!==latentGeneration)return;
        const text=rationale.value.trim();
        if(!box.checked||text.length<10){out.textContent="Confirm review and enter a rationale of at least 10 characters.";return;}
        submit.disabled=true;out.textContent="Recording review…";
        try{
          const r=await post("/api/internal/commercial-opportunities/match-review",{matchId,evaluationId,decision:decision.value,rationale:text,evidenceReviewed:true});
          const d=await r.json().catch(()=>({}));
          if(current!==latentGeneration)return;
          if(!r.ok)throw Error(d.error||"Review not recorded (HTTP "+r.status+").");
          if(d.matchId!==matchId||d.evaluationId!==evaluationId||d.quoted!==false||d.offered!==false||d.contacted!==false)throw Error("Unexpected review response.");
          out.textContent="Match "+d.resultingMatchStatus+(d.replay?" (already recorded)":"")+". No quote, offer or contact was made.";
        }catch(e){if(current===latentGeneration)out.textContent=e.message;}finally{submit.disabled=false;}
      });
      card.append(decision,rationale,label,submit,out);
    };
    latentLoad.addEventListener("click",async()=>{
      const current=++latentGeneration;latentList.replaceChildren();latentLoad.disabled=true;latentStatus.textContent="Reconsidering…";
      try{
        await session();const r=await get("/api/internal/commercial-opportunities/reconsideration");
        const d=await r.json().catch(()=>({}));
        if(current!==latentGeneration)return;
        if(!r.ok)throw Error(d.error||"Reconsideration unavailable (HTTP "+r.status+").");
        if(d.schema!=="alpha.bliss.match-reconsideration/v1"||d.matchFormed!==false||d.contactAuthorized!==false||d.quoteAuthorized!==false
          ||!Array.isArray(d.candidates)||d.candidates.length>100)throw Error("Unexpected reconsideration result.");
        latentStatus.textContent=d.candidates.length+" candidates from "+d.demandConsidered+" unmatched demand × "+d.supplyConsidered+" supply ("
          +d.pairsEvaluated+" evaluated, "+d.alreadyPaired+" already paired, "+d.ineligible+" ineligible). Rule "+d.ruleVersion+".";
        for(const c of d.candidates){
          if(!uuid.test(c.opportunityId||"")||!uuid.test(c.creatorId||"")||!uuid.test(c.ruleVersionId||"")||!hex.test(c.evidenceSha256||""))throw Error("Unexpected candidate identity.");
          const card=document.createElement("article"),h=document.createElement("h4"),reasons=document.createElement("p"),form=document.createElement("button"),out=document.createElement("p");
          h.textContent=c.matchStatus+" · score "+c.overallScore+" · confidence "+c.confidenceScore;
          reasons.textContent="Opportunity "+c.opportunityId+" · creator "+c.creatorId+(c.reviewReasons?.length?" · review: "+c.reviewReasons.join(", "):"");
          form.type="button";form.textContent="Form match for review";out.setAttribute("role","status");
          form.addEventListener("click",async()=>{
            if(current!==latentGeneration)return;form.disabled=true;out.textContent="Forming and evaluating…";
            try{
              const res=await post("/api/internal/commercial-opportunities/reconsideration/form",{opportunityId:c.opportunityId,creatorId:c.creatorId,ruleVersionId:c.ruleVersionId,evidenceSha256:c.evidenceSha256});
              const body=await res.json().catch(()=>({}));
              if(current!==latentGeneration)return;
              if(!res.ok)throw Error(body.error||"Not formed (HTTP "+res.status+").");
              if(!uuid.test(body.matchId||"")||body.evidenceSha256!==c.evidenceSha256||body.quoted!==false||body.offered!==false||body.contacted!==false)throw Error("Unexpected formation response.");
              out.textContent="Match "+body.matchId+" "+body.matchStatus+(body.replay?" (already formed)":"")+".";
              if(body.reviewRequired&&uuid.test(body.evaluationId||""))reviewControls(card,body.matchId,body.evaluationId,current);
            }catch(e){if(current===latentGeneration){out.textContent=e.message;form.disabled=false;}}
          });
          card.append(h,reasons,form,out);latentList.appendChild(card);
        }
      }catch(e){if(current===latentGeneration){latentList.replaceChildren();latentStatus.textContent=e.message;}}
      finally{if(current===latentGeneration)latentLoad.disabled=false;}
    });
  }
  // Single-placement Economics desk: rate -> draft quote at the recommended target -> second-reviewer decision.
  const pq=id=>el("pq-"+id);
  if(pq("rate")&&pq("create")&&pq("review")){
    let recommendation=null,plan=null,draft=null;
    const send=async(path,body)=>{const csrf=await session();const r=await fetch(path,{method:"POST",credentials:"same-origin",cache:"no-store",
      headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});const d=await r.json().catch(()=>({}));
      if(!r.ok)throw Error(d.error||"Not recorded (HTTP "+r.status+").");return d;};
    const sync=()=>{pq("create").disabled=!recommendation||!plan||!pq("plan-reviewed").checked||pq("plan").value.trim()!==plan||!uuid.test(pq("workspace").value.trim());
      pq("review").disabled=!draft||!pq("terms-reviewed").checked||pq("rationale").value.trim().length<10;};
    for(const id of ["match","slot","market","model"])pq(id).addEventListener("input",()=>{recommendation=null;plan=null;draft=null;pq("rate-status").textContent="";sync();});
    for(const id of ["workspace","plan","plan-reviewed","rationale","terms-reviewed"])pq(id).addEventListener("input",sync);
    for(const id of ["plan-reviewed","terms-reviewed"])pq(id).addEventListener("change",sync);
    pq("rate").addEventListener("click",async()=>{
      const ids=["match","slot","market"].map(id=>pq(id).value.trim()),model=pq("model").value.trim();
      if(!ids.every(x=>uuid.test(x))||!model){pq("rate-status").textContent="Enter match, slot and market IDs and a pricing model code.";return;}
      pq("rate").disabled=true;pq("rate-status").textContent="Pricing from evidence…";
      try{
        const d=await send("/api/internal/commercial-placement-quote/rate",{matchId:ids[0],inventorySlotId:ids[1],geographicMarketId:ids[2],pricingModelCode:model});
        if(!uuid.test(d.recommendationId||"")||d.quoted!==false||d.inventoryReserved!==false)throw Error("Unexpected rate response.");
        if(!hex.test(d.planSha256||""))throw Error("Unexpected rate response.");
        recommendation=d.recommendationId;plan=d.planSha256;pq("plan").value=plan;
        pq("rate-status").textContent="Target "+d.target+" "+d.currency+" (range "+d.low+"–"+d.high+", confidence "+d.confidence+"; benchmark "
          +(d.benchmarkAgeDays??"?")+" days old)"+(d.replay?" — existing recommendation priced at "+d.pricedAt+", not re-priced.":" — freshly priced.")
          +" Plan hash filled in from the server; review it before drafting.";
      }catch(e){recommendation=null;plan=null;pq("rate-status").textContent=e.message;}finally{pq("rate").disabled=false;sync();}
    });
    pq("create").addEventListener("click",async()=>{
      pq("create").disabled=true;pq("create-status").textContent="Recording draft quote…";
      try{
        const d=await send("/api/internal/commercial-placement-quote",{matchId:pq("match").value.trim(),recommendationId:recommendation,
          workspaceId:pq("workspace").value.trim(),planEvidenceSha256:pq("plan").value.trim(),planReviewed:true});
        if(!uuid.test(d.quoteId||"")||d.approvalGranted!==false||d.paymentAuthorized!==false)throw Error("Unexpected quote response.");
        draft={quoteId:d.quoteId,quoteVersionId:d.quoteVersionId,workspaceId:pq("workspace").value.trim()};
        pq("create-status").textContent="Draft quote "+d.quoteId+": "+d.amount+" "+d.currency+(d.replay?" (already recorded)":"")+". A different reviewer must decide it.";
      }catch(e){pq("create-status").textContent=e.message;}finally{sync();}
    });
    pq("review").addEventListener("click",async()=>{
      pq("review").disabled=true;pq("review-status").textContent="Recording decision…";
      try{
        const d=await send("/api/internal/commercial-placement-quote/review",{...draft,decision:pq("decision").value,rationale:pq("rationale").value.trim(),termsReviewed:true});
        if(d.quoteId!==draft.quoteId||d.paymentAuthorized!==false||d.offered!==false)throw Error("Unexpected review response.");
        pq("review-status").textContent="Quote "+d.status+(d.replay?" (already recorded)":"")+". Approved quotes appear as options in Commercial matches for the proposal draft.";
      }catch(e){pq("review-status").textContent=e.message;}finally{sync();}
    });
  }
  // Task 5: read-only ACA-6 quality tally (counts only; unknown is never shown as zero).
  const tallyButton=el("quality-tally-load"),tallyStatus=el("quality-tally-status"),tallyContent=el("quality-tally-content");
  if(tallyButton&&tallyStatus&&tallyContent){
    let tallyGeneration=0;
    const say=t=>{const p=document.createElement("p");p.textContent=t;tallyContent.append(p);};
    const count=v=>Number.isInteger(v)&&v>=0;
    tallyButton.addEventListener("click",async()=>{
      const current=++tallyGeneration;tallyButton.disabled=true;tallyContent.replaceChildren();tallyContent.hidden=true;tallyStatus.textContent="Reading recorded quality reviews…";
      try{
        await session();const r=await get("/api/internal/creative-preparation/quality-rejections");
        if(!r.ok)throw Error(r.status===409?"Quality tally bound exceeded; nothing counted.":"Quality tally unavailable (HTTP "+r.status+"). Nothing is shown as zero.");
        const d=await r.json();if(current!==tallyGeneration)return;
        const ind=d.independence||{},reg=d.regression||{};
        if(d.schema!=="alpha.starter-artwork-quality-tally/v1"||d.providerCalls!==0||d.observations!=="HUMAN_STAFF_QA_NO_AUTOMATIC_VISUAL_EVALUATION"
          ||![d.reviews,d.pass,d.revise,d.fail,d.unreadable,d.withoutRecordedReasons,ind.independentOfRequester,ind.samePrincipalAsRequester,ind.unknownIdentity].every(count)
          ||d.pass+d.revise+d.fail+d.unreadable!==d.reviews||!d.byRejectionCode||typeof d.byRejectionCode!=="object"||!d.byFailedGate
          ||reg.passed!==false&&reg.passed!==true||!count(reg.acceptedBaselines)||!count(reg.proposedRows))throw Error("Unexpected quality tally response.");
        say("Reviews "+d.reviews+": PASS "+d.pass+", REVISE "+d.revise+", FAIL "+d.fail+", unverifiable "+d.unreadable+" (bound to the paid run by metadata; image bytes not re-read).");
        say("Reviewer vs requester: independent "+ind.independentOfRequester+", same principal "+ind.samePrincipalAsRequester+", identity unknown "+ind.unknownIdentity+".");
        const codes=Object.entries(d.byRejectionCode).filter(([,n])=>count(n)&&n>0).sort((a,b)=>b[1]-a[1]).map(([k,n])=>k+" "+n).join(", ");
        const gates=Object.entries(d.byFailedGate).filter(([,n])=>count(n)&&n>0).map(([k,n])=>k+" "+n).join(", ");
        say("Rejection reasons: "+(codes||"none recorded")+"; without recorded reasons "+d.withoutRecordedReasons+". Failed gates: "+(gates||"none")+".");
        say("Regression baselines: "+reg.acceptedBaselines+" accepted, "+reg.proposedRows+" proposed (awaiting owner acceptance)"+(reg.baselineFilePresent?"":"; owner baseline file not present on this host")+". Status "+String(reg.status)+" — "+(reg.passed?"passed":"not passed; no comparison has run")+".");
        tallyContent.hidden=false;tallyStatus.textContent="Read-only. Counts only; no subjects, rationale or images.";
      }catch(e){if(current===tallyGeneration){tallyContent.replaceChildren();tallyContent.hidden=true;tallyStatus.textContent=e.message;}}
      finally{if(current===tallyGeneration)tallyButton.disabled=false;}
    });
  }
  const leadsMarket=el("research-leads-market"),leadsButton=el("research-leads-load"),leadsStatus=el("research-leads-status"),leadsContent=el("research-leads-content");
  if(leadsMarket&&leadsButton&&leadsStatus&&leadsContent){
    let leadsGeneration=0,leadsTimer=null;
    const line=(parent,text)=>{const p=document.createElement("p");p.textContent=text;parent.append(p);return p;};
    const clearLeads=()=>{if(leadsTimer)clearTimeout(leadsTimer);leadsTimer=null;leadsContent.replaceChildren();leadsContent.hidden=true;};
    // A displayed snapshot belongs to one market and one moment: changing market or ageing past five minutes clears it.
    leadsMarket.addEventListener("change",()=>{leadsGeneration++;clearLeads();leadsStatus.textContent="Market changed. Read research leads for "+leadsMarket.value+".";leadsButton.disabled=false;});
    leadsButton.addEventListener("click",async()=>{
      const current=++leadsGeneration,market=leadsMarket.value;leadsButton.disabled=true;clearLeads();
      leadsStatus.textContent="Reading Factory research leads through the existing channel…";
      try{
        await session();const r=await get("/api/internal/commercial-opportunities/research-leads?market="+encodeURIComponent(market));
        if(!r.ok)throw Error("Research leads unavailable (HTTP "+r.status+").");
        const d=await r.json();if(current!==leadsGeneration||market!==leadsMarket.value)return;
        if(d.market!==market||d.consent!=="NONE"||d.outreachAuthorized!==false||!Array.isArray(d.leads)||d.leads.length>20)throw Error("Unexpected research leads response.");
        line(leadsContent,"Factory read: "+d.status+(d.reason?" ("+d.reason+")":"")+". Evidence "+(d.evidenceSha256||"not available")+".");
        if(d.status!=="OK"||!d.summary){leadsStatus.textContent="No research leads are known for this read. Nothing is shown as zero.";leadsContent.hidden=false;return;}
        const generated=Date.parse(d.generatedAt);
        if(!Number.isFinite(generated)||Date.now()-generated>5*60*1000)throw Error("Research leads snapshot is not current. Read again.");
        const totals=v=>v===null?"unknown (above 500)":Object.entries(v).map(([k,n])=>k+" "+n).join(", ")||"none";
        line(leadsContent,"Market "+market+". Generated "+d.generatedAt+". Matched "+d.summary.matched+", listed "+d.summary.listed+(d.summary.truncated?" (truncated at 20)":"")+
          ". By industry: "+totals(d.summary.byIndustry)+". Creator supply: "+d.creatorSupply+" (creator country self-declared, not verified)."+
          // v2 only: distinct businesses after the Factory's canonical (shared-phone) dedup; v1 shows no claim.
          (d.summary.canonicalIdentity===true?" Distinct businesses: "+(Number.isInteger(d.summary.distinctBusinesses)?d.summary.distinctBusinesses:"unknown (above 500)")+" (shared-phone heuristic).":""));
        for(const l of d.leads){
          const box=document.createElement("div");box.className="research-lead";
          line(box,"Lead "+l.discoveryId+" · "+l.industry+" · "+l.contactStage+" · contact data "+l.contactData+" · research lead, consent none"+
            (typeof l.duplicateOf==="string"&&uuid.test(l.duplicateOf)?" · same business as "+l.duplicateOf:""));
          const fitText={EVIDENCED:"Industry fit evidenced",NOT_EVIDENCED:"No creator has reviewed evidence for this industry",UNAVAILABLE:"Industry evidence unavailable (unknown, not none)",NOT_APPLICABLE_OTHER:"Industry OTHER is never a positive fit"}[l.industryFit]||"Industry fit unknown";
          line(box,fitText+(l.industryFit==="EVIDENCED"&&Array.isArray(l.industryCandidates)?" ("+l.industryCandidateBasis+"): "+l.industryCandidates.map(c=>c.name+" ("+c.availableSlots+" slots)").join(", "):"")+".");
          line(box,"Market-only fallback — "+l.candidateBasis+(Array.isArray(l.candidateCreators)&&l.candidateCreators.length?": "+l.candidateCreators.map(c=>c.name+" ("+c.availableSlots+" slots)").join(", "):"")+". Not a commercial match.");
          leadsContent.append(box);
        }
        leadsContent.hidden=false;leadsStatus.textContent="Read-only research. No outreach, quote, offer or placement is authorized.";
        leadsTimer=setTimeout(()=>{if(current!==leadsGeneration)return;clearLeads();leadsStatus.textContent="Research leads snapshot is more than five minutes old. Read again for current figures.";},
          Math.max(0,generated+5*60*1000-Date.now()));
      }catch(e){if(current===leadsGeneration){clearLeads();leadsStatus.textContent=e.message;}}
      finally{if(current===leadsGeneration)leadsButton.disabled=false;}
    });
    window.addEventListener("pagehide",()=>{leadsGeneration++;clearLeads();leadsStatus.textContent="";leadsButton.disabled=false;});
  }
  const mapButton=el("market-map-load"),mapStatus=el("market-map-status"),mapContent=el("market-map-content");
  if(leadsMarket&&mapButton&&mapStatus&&mapContent){
    let mapGeneration=0;
    const say=(text)=>{const p=document.createElement("p");p.textContent=text;mapContent.append(p);};
    const clearMap=()=>{mapContent.replaceChildren();mapContent.hidden=true;};
    const n=v=>Number.isInteger(v)?String(v):"unknown";
    leadsMarket.addEventListener("change",()=>{mapGeneration++;clearMap();mapStatus.textContent="";mapButton.disabled=false;});
    mapButton.addEventListener("click",async()=>{
      const current=++mapGeneration,market=leadsMarket.value;mapButton.disabled=true;clearMap();
      mapStatus.textContent="Reading the Factory market intelligence and Bliss creator supply…";
      try{
        await session();const r=await get("/api/internal/commercial-opportunities/creator-market-map?market="+encodeURIComponent(market));
        if(!r.ok)throw Error("Creator market map unavailable (HTTP "+r.status+").");
        const d=await r.json();if(current!==mapGeneration||market!==leadsMarket.value)return;
        if(d.schema!=="alpha.creator-market-map/v1"||d.market!==market||d.consent!=="NONE"||d.outreachAuthorized!==false||d.commercialMatch!==false
          ||d.geographyVerified!==false||d.languageVerified!==false||!d.factory)throw Error("Unexpected creator market map response.");
        say("Factory market intelligence: "+d.factory.status+(d.factory.reason?" ("+d.factory.reason+")":"")+". Evidence "+(d.factory.evidenceSha256||"not available")+".");
        if(d.demand){const m=d.demand;
          say("Demand (held listing fields, heuristic, not verified"+(m.complete?"":"; incomplete observation — lower bounds")+"): "+m.listings+" listings in "+m.cityMarkets+" city market(s), "+
            m.verifiedResearchListings+" verified research, "+m.unreviewedListings+" unreviewed. Phone calling code in market "+m.phoneNative+", other "+m.phoneForeign+", unknown "+m.phoneUnknown+
            ". Own website "+m.ownWebsites+", market ccTLD "+m.websiteNative+" (calling codes and ccTLDs are not city or language proof). Multi-location "+m.multiLocationListings+". Big Fish groups (listings sharing one website; not an enterprise, decision-maker or purchasing intent) "+n(m.bigFishCandidates)+
            (m.bigFishTruncated?" (list capped)":"")+", several cities listed "+m.bigFishCrossMarketListed+", several countries listed "+(Number.isInteger(m.bigFishCrossCountryListed)?m.bigFishCrossCountryListed:"unknown")+
            (Number.isInteger(m.bigFishUnknownGroupingListed)?" (phone identity: "+m.bigFishMultiplePhoneIdentitiesListed+" multiple, "+m.bigFishUnknownGroupingListed+" unknown)":"")+".");
          say("Factory "+m.schema+". Listing language evidence: "+m.languageEvidence+". Mission market: "+(m.operationallyApproved===true?"approved":m.operationallyApproved===false?"not approved (historical)":"unknown")+".");
          if(m.lineage){const g=m.lineage;
            say("Stored source lineage (not verification): linked "+g.sourceLinked+", mismatched "+g.sourceMismatched+", unlinked "+g.sourceUnlinked+
              "; invalid evidence digests "+g.evidenceDigestInvalid+". Addresses "+g.addresses+": naming the city "+g.addressCity+", the country "+g.addressCountry+", neither "+g.addressUnattributed+" (unknown, not elsewhere).");}
        }else say("Demand unknown for this read. Nothing is shown as zero.");
        if(d.supply){const s=d.supply;
          say("Supply: "+s.verifiedCreatorsWithAvailableInventory+" verified creator(s) declaring "+market+", "+s.availableSlots+" available slot(s) placeable ("+n(s.heldSlots)+" held, "+n(s.exhaustedSlots)+" hold ledger exhausted, "+n(s.ledgerInvalidSlots)+" ledger unreadable); "+n(s.localLanguageCreators)+" declare a market-local language.");
          for(const l of s.byDeclaredLanguage)say("· "+(l.language==="UNKNOWN"?"language not declared (unknown)":l.language==="UNRECOGNIZED_DECLARATION"?"unrecognized language declaration (unknown)":l.language+(l.marketLanguage?" (market-local)":" (not market-local)"))+": "+l.creators+" creator(s), "+l.availableSlots+" slot(s).");
          if(s.languagesTruncated)say("Language list capped at 20.");
        }else say("Creator supply "+(d.creatorSupply==="SUPPLY_BOUND_EXCEEDED"?"above the read bound":"unavailable")+" (unknown, not none).");
        say("Verified creators with no usable declared country (not attributed to any market): "+n(d.unattributedGeographyCreators)+".");
        say("Coverage: "+d.coverage+". Geography "+d.geographyBasis+"; language "+d.languageBasis+". Not consent, a match or permission to contact.");
        mapContent.hidden=false;mapStatus.textContent="Read-only. Counts only.";
      }catch(e){if(current===mapGeneration){clearMap();mapStatus.textContent=e.message;}}
      finally{if(current===mapGeneration)mapButton.disabled=false;}
    });
    window.addEventListener("pagehide",()=>{mapGeneration++;clearMap();mapStatus.textContent="";mapButton.disabled=false;});
  }
  const industryEls=Object.fromEntries(["creator","read","content","key","reference","sha","reviewed","record","revoke-id","revoke-reason","revoke","status"].map(k=>[k,el("industry-"+k)]));
  if(Object.values(industryEls).every(Boolean)&&el("industry-evidence-list")){
    const E=industryEls,uuidRe=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/,box=el("industry-evidence-list");
    const post=async(path,body)=>{const csrf=await session();const r=await fetch(path,{method:"POST",credentials:"same-origin",cache:"no-store",
      headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});return {ok:r.ok,status:r.status,data:await r.json().catch(()=>({}))};};
    const show=(title,rows)=>{const h=document.createElement("p");h.textContent=title;box.append(h);
      for(const r of rows){const p=document.createElement("p");p.textContent=r.industry+" · "+(r.contentItemId?"content "+r.contentItemId:"creator-wide")+" · "+r.evidenceReference+" · "+r.evidenceSha256.slice(0,12)+"… · reviewed by "+r.reviewerSubject+" at "+r.reviewedAt+(r.revokedAt?" · REVOKED "+r.revokedAt+" ("+r.revocationReason+")":" · active")+" · evidence "+r.id;box.append(p);}};
    E.read.addEventListener("click",async()=>{
      const id=E.creator.value.trim().toLowerCase();box.replaceChildren();box.hidden=true;
      if(!uuidRe.test(id)){E.status.textContent="Enter a creator ID.";return;}
      try{await session();const r=await get("/api/internal/commercial-opportunities/creator-industry?creatorId="+id);const d=await r.json().catch(()=>({}));
        if(!r.ok)throw Error(d.error||"Evidence unavailable (HTTP "+r.status+").");
        show("Active evidence",d.active||[]);show("History"+(d.historyTruncated?" (newest 100)":""),d.history||[]);box.hidden=false;E.status.textContent="Read-only.";
      }catch(e){E.status.textContent=e.message;}
    });
    E.record.addEventListener("click",async()=>{
      const creatorId=E.creator.value.trim().toLowerCase(),content=E.content.value.trim().toLowerCase(),sha=E.sha.value.trim().toLowerCase(),ref=E.reference.value.trim();
      if(!uuidRe.test(creatorId)||content!==""&&!uuidRe.test(content)||!E.key.value||!ref||!/^[0-9a-f]{64}$/.test(sha)||!E.reviewed.checked){E.status.textContent="Enter creator, industry, evidence reference and SHA-256, and confirm review.";return;}
      E.record.disabled=true;E.status.textContent="Recording…";
      try{const r=await post("/api/internal/commercial-opportunities/creator-industry",{creatorId,contentItemId:content===""?null:content,industry:E.key.value,evidenceReference:ref,evidenceSha256:sha,evidenceReviewed:true});
        E.status.textContent=r.ok?"Recorded evidence "+r.data.evidenceId+". No match, consent or placement was created.":(r.data.error||"Not recorded (HTTP "+r.status+").");
      }catch(e){E.status.textContent=e.message;}finally{E.record.disabled=false;}
    });
    E.revoke.addEventListener("click",async()=>{
      const evidenceId=E["revoke-id"].value.trim().toLowerCase(),reason=E["revoke-reason"].value.trim();
      if(!uuidRe.test(evidenceId)||!reason){E.status.textContent="Enter the evidence ID and a reason.";return;}
      if(!window.confirm("Revoke this industry evidence permanently?"))return;
      E.revoke.disabled=true;
      try{const r=await post("/api/internal/commercial-opportunities/creator-industry/revoke",{evidenceId,reason,confirmed:true});
        E.status.textContent=r.ok?"Evidence revoked.":(r.data.error||"Not revoked (HTTP "+r.status+").");
      }catch(e){E.status.textContent=e.message;}finally{E.revoke.disabled=false;}
    });
  }
  async function session() {
    const s = await get("/api/auth/session");
    if (!s.ok) throw Error("Sign in with an authorized operator account.");
    const data = await s.json();
    if (!data.isAuthenticated || typeof data.csrfToken !== "string" || !data.csrfToken)
      throw Error("Sign in with an authorized operator account.");
    const ready = await get("/api/internal/creative-readiness");
    if (!ready.ok) throw Error("Staff creative preparation is unavailable or access is not authorized.");
    const configPanel=el("commercial-configuration");
    if(configPanel){
      configPanel.textContent="Commercial configuration not verified.";
      const reading=await ready.json(), flags=reading.commercialConfiguration;
      const labels={advertiserCampaignDrafts:"Campaign drafts",serviceOffers:"Service offers",checkoutInstructions:"Checkout instructions",paymentReconciliation:"Payment reconciliation",advertiserArtwork:"Artwork review",artworkDelivery:"Artwork delivery",staffPreparation:"Staff preparation",creatorFulfillmentManifest:"Fulfillment manifests",factorySubmission:"Factory submission",factoryVisualReview:"Factory visual review",creatorSettlementEvidence:"Creator settlement evidence"};
      if(flags&&Object.keys(labels).every(k=>typeof flags[k]==="boolean")&&reading.dispatchAuthorized===false&&reading.release==="HELD"&&reading.delivery==="NOT_SENT"){
        configPanel.replaceChildren();
        for(const [key,label] of Object.entries(labels)){const item=document.createElement("p");item.textContent=label+": "+(flags[key]?"requested":"not requested");configPanel.append(item);}
      }
    }
    return data.csrfToken;
  }
  const placementPanel=el("placement-preview-panel"),placementCanvas=el("placement-canvas"),
    placementLayout=el("placement-layout"),placementSlot=el("placement-slot"),placementButton=el("placement-preview");
  let professionalImageUrl=null,professionalVideoUrl=null;
  function clearProfessional(){
    const image=el("placement-professional-image"),video=el("placement-professional-player"),link=el("placement-professional-download");
    image.removeAttribute("src");image.hidden=true;video.pause();video.removeAttribute("src");video.load();video.hidden=true;
    link.removeAttribute("href");link.hidden=true;
    if(professionalImageUrl)URL.revokeObjectURL(professionalImageUrl);
    if(professionalVideoUrl)URL.revokeObjectURL(professionalVideoUrl);
    professionalImageUrl=professionalVideoUrl=null;el("placement-professional-status").textContent="";
  }
  function clearPlacement(){
    clearProfessional();
    placementCanvas.hidden=true;placementCanvas.width=1920;placementCanvas.height=1080;
    el("placement-status").textContent="";
  }
  function selectedLayout(){
    const engine=window.AlphaAdvertisingRealEstate;
    if(!engine?.validate()||!["2","4","6"].includes(placementLayout.value))return null;
    const layout=engine.inventory[placementLayout.value];
    return layout?.canvasWidth===1920&&layout.canvasHeight===1080&&layout.slots.length===Number(placementLayout.value)?layout:null;
  }
  function placementOptions(){
    clearPlacement();const layout=selectedLayout();
    placementSlot.replaceChildren(...(layout?.slots||[]).map(slot=>new Option(slot.id+" — "+slot.width+" × "+slot.height,slot.id)));
  }
  function previewPlacement(){
    clearPlacement();
    if(busy||!artworkUrl||artwork.hidden||!review.checked)return;
    try{
      const layout=selectedLayout(),slot=layout?.slots.find(s=>s.id===placementSlot.value);
      if(!slot||!artwork.naturalWidth||!artwork.naturalHeight)throw Error("Verified artwork and layout required.");
      const ctx=placementCanvas.getContext("2d",{alpha:false});if(!ctx)throw Error("Canvas unavailable.");
      ctx.fillStyle="#0F172A";ctx.fillRect(0,0,1920,1080);
      const p=layout.protectedCreatorArea;
      ctx.fillStyle="#334155";ctx.fillRect(p.x,p.y,p.width,p.height);
      ctx.fillStyle="#FFFFFF";ctx.font="bold 34px sans-serif";ctx.textAlign="center";ctx.textBaseline="middle";
      ctx.fillText("CREATOR CONTENT PLACEHOLDER",p.x+p.width/2,p.y+p.height/2,p.width-24);
      for(const s of layout.slots){
        ctx.fillStyle="#1E293B";ctx.fillRect(s.x,s.y,s.width,s.height);
        ctx.fillStyle="#CBD5E1";ctx.font="22px sans-serif";ctx.fillText(s.id,s.x+s.width/2,s.y+s.height/2,s.width-12);
      }
      const scale=Math.min(1,slot.width/artwork.naturalWidth,slot.height/artwork.naturalHeight);
      const w=artwork.naturalWidth*scale,h=artwork.naturalHeight*scale;
      ctx.save();ctx.beginPath();ctx.rect(slot.x,slot.y,slot.width,slot.height);ctx.clip();
      ctx.fillStyle="#0F172A";ctx.fillRect(slot.x,slot.y,slot.width,slot.height);
      ctx.drawImage(artwork,slot.x+(slot.width-w)/2,slot.y+(slot.height-h)/2,w,h);
      ctx.restore();
      ctx.fillStyle="#7F1D1D";ctx.fillRect(p.x,p.y,p.width,48);
      ctx.fillStyle="#FFFFFF";ctx.font="bold 28px sans-serif";ctx.fillText("PRIVATE MOCKUP • NOT APPROVED • NOT SENT",p.x+p.width/2,p.y+24,p.width-12);
      placementCanvas.hidden=false;
      el("placement-status").textContent="Source "+artwork.naturalWidth+" × "+artwork.naturalHeight+"; slot "+slot.width+" × "+slot.height+". "+(artwork.naturalWidth===slot.width&&artwork.naturalHeight===slot.height?"Native dimensions match.":"Scaled down or letterboxed for preview only. Native placement artwork still required.")+" No placement or release authorized.";
    }catch(e){clearPlacement();el("placement-status").textContent=e.message;}
  }
  async function professionalPlacement(record){
    if(busy||!manifest||!imageTarget||!artworkRun||!artworkUrl||!review.checked)return;
    clearProfessional();const current=epoch,slot=selectedLayout()?.slots.find(s=>s.id===placementSlot.value);
    if(!slot)return;
    busy=true;sync();
    try{
      const csrf=await session(),payload={...manifest,...imageTarget,runId:artworkRun};
      const request=action=>fetch("/api/internal/creative-image-review",{method:"POST",credentials:"same-origin",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({...payload,action})});
      const read=async()=>{const r=await request("STATUS");if(!r.ok)throw Error("Current reviewed artwork is unavailable.");
        const result=await r.json(),p=result.professionalPreview;
        if(result.runId!==payload.runId||!uuid.test(result.candidateId)||!hex.test(result.imageSha256)||!p||!uuid.test(p.reviewId)||p.reviewId!==result.reviewId||result.decision!=="PASS"||result.release!=="HELD"||result.delivery!=="NOT_SENT"||result.dispatchAuthorized!==false)
          throw Error("Save a current all-PASS human assessment before composing.");
        return result;};
      const before=await read(),res=await request("PREVIEW");
      if(!res.ok||res.headers.get("content-type")?.split(";")[0]!=="image/png")throw Error("Private source image unavailable.");
      const source=await res.blob();if(source.size<24||source.size>16*1024*1024)throw Error("Invalid private source size.");
      const hash=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await source.arrayBuffer())),x=>x.toString(16).padStart(2,"0")).join("");
      if(hash!==before.imageSha256)throw Error("Source image checksum mismatch.");
      const bitmap=await createImageBitmap(source);
      let png,webm;
      try{
        const p=before.professionalPreview;
        png=await window.AlphaTemplateComposer.renderProfessionalSlot({width:slot.width,height:slot.height,artwork:bitmap,brandName:p.brandName,headline:p.headline,cta:p.cta,colors:p.colors,privatePreview:true});
        if(record){el("placement-professional-status").textContent="Recording eight seconds. Keep this tab visible.";webm=await window.AlphaTemplateComposer.recordProfessionalSlot(png);}
      }finally{bitmap.close();}
      const after=await read();
      if(current!==epoch||!review.checked||before.candidateId!==after.candidateId||before.imageSha256!==after.imageSha256||before.reviewId!==after.reviewId||JSON.stringify(before.professionalPreview)!==JSON.stringify(after.professionalPreview))throw Error("Source review changed; preview discarded.");
      professionalImageUrl=URL.createObjectURL(png);
      const image=el("placement-professional-image");image.src=professionalImageUrl;image.hidden=false;
      if(webm){
        professionalVideoUrl=URL.createObjectURL(webm);
        const video=el("placement-professional-player"),link=el("placement-professional-download");
        video.src=professionalVideoUrl;video.hidden=false;link.href=professionalVideoUrl;link.download="alpha-private-ad-preview.webm";link.hidden=false;
      }
      el("placement-professional-status").textContent=slot.width+" × "+slot.height+" · verified reviewed source · "+(record?"eight-second local WebM preview":"native PNG preview")+" · NOT SENT.";
    }catch(e){clearProfessional();el("placement-professional-status").textContent=e.message;}
    finally{busy=false;sync();}
  }
  el("placement-professional").addEventListener("click",()=>professionalPlacement(false));
  el("placement-video").addEventListener("click",()=>professionalPlacement(true));
  placementLayout.addEventListener("change",placementOptions);
  placementSlot.addEventListener("change",clearPlacement);
  placementButton.addEventListener("click",previewPlacement);
  function sync() {
    file.disabled = busy; review.disabled = busy;
    el("package-handoff").hidden=!packageReady();
    el("order-closure").hidden=!closureReady();
    syncClosurePreview();
    closureFields.forEach(x=>x.disabled=busy);closureChecks.forEach(x=>x.disabled=busy);el("closure-evidence").disabled=busy;closureCountry.disabled=busy;
    el("closure-record").disabled=busy||!manifest||!review.checked||!closureReady()||!!restoredOrder.packageClosure
      ||closureFields.some(x=>closureCents(x)===null)||closureCents(closureFields[6])>14900||closureChecks.some(x=>!x.checked)||!allowedCountries.includes(closureCountry.value)||!el("closure-evidence").value.trim();
    el("package-copy-panel").hidden=!copyReady();
    el("package-copy-approved").disabled=busy;
    const sources=selectedSources(),complete=packageFiles.every((f,i)=>sources[i]!==null||f.files.length===1);
    const readyToRecord=packageFiles.every((f,i)=>sources[i]!==null||f.files.length===1||!!draftCopy(i)?.trim());
    copyEditors.forEach((box,i)=>{box.disabled=busy||sources[i+3]!==null||!!restoredOrder?.packageEvidence&&(!restoredOrder.packageRevision||restoredOrder.packageRevisionDelivered);});
    el("package-copy-store").disabled=busy||!manifest||!review.checked||!copyReady()||!el("package-copy-approved").checked||!complete;
    packageFiles.forEach((f,i)=>{f.disabled=busy||sources[i]!==null;f.title=sources[i]?"Approved generated original — no upload needed":"";});el("package-payment").disabled=el("package-delivered").disabled=busy;
    el("package-record").disabled=busy||restoredOrder?.packageRevisionDelivered===true||!manifest||!review.checked||!packageReady()||!el("package-payment").checked||!el("package-delivered").checked||!readyToRecord;
    el("checkout-issue").disabled=busy || !manifest || !offerWorkspace || !review.checked
        || (restoredOrder!==null && (!["AWAITING_PAYMENT_INSTRUCTIONS","PAYMENT_INSTRUCTIONS_RECORDED"].includes(restoredOrder.milestone) || el("checkout-offer-id").value.trim()!==restoredOrder.offerId))
        || !uuid.test(el("checkout-offer-id").value.trim()) || !el("checkout-merchant").checked || !el("checkout-clear").checked;
    el("offer-save").disabled=busy || !manifest || !offerWorkspace || !review.checked || !el("offer-approved").checked
        || restoredOrder!==null
        || !el("offer-tax").checked || !el("offer-scope").value.trim() || !el("offer-terms").value.trim();
    queueRefresh.disabled=busy || queueLoading;queueSelect.disabled=busy || queueLoading;queueFilter.disabled=busy || queueLoading;
    queueOpen.disabled=busy || queueLoading || !queuedCampaigns.some(x=>x.campaignId===queueSelect.value&&visibleCampaign(x));
    prepare.disabled = busy || !manifest || !review.checked;
    save.disabled = busy || !manifest || !review.checked || !brand || fields.some(f => !f.value.trim());
    fields.forEach(f => f.disabled = busy);
    brandInputs.forEach(f=>f.disabled=busy);
    approval.disabled = busy || !brandState || brandState.status !== "DRAFT" || !unchanged();
    draftButton.disabled = busy || !manifest || !review.checked || !brandState
      || ["brandName","niche","market","language","goals"].some(k=>!readBrand()[k])
      || (brandState.version > 0 && unchanged());
    confirmButton.disabled = busy || !manifest || !review.checked || approval.disabled || !approval.checked;
    if (!unchanged() || imageTarget) save.disabled = true;
    el("revision-save").disabled=busy || !manifest || !review.checked || !brand || !unchanged() || !imageTarget
        || !artworkUrl || !revisionReviewId || fields.some(f=>!f.value.trim());
    imageReview.disabled = busy || !imageTarget || !unchanged() || !review.checked;
    budgetApproval.disabled = busy || !imageGrant;
    imageReserve.disabled = busy || !imageTarget || !imageGrant || !budgetApproval.checked || !unchanged() || !review.checked;
    placementPanel.hidden=!artworkUrl||!review.checked;
    placementButton.disabled=busy||placementPanel.hidden;
    el("placement-professional").disabled=el("placement-video").disabled=busy||placementPanel.hidden;
    placementLayout.disabled=placementSlot.disabled=busy;
    if(placementPanel.hidden)clearPlacement();
    el("artwork-preview").disabled = busy || !artworkRun || !review.checked;
    el("artwork-attach").disabled = busy || !artworkRun || !artworkUrl || !!artworkCandidate || !review.checked;
    el("artwork-record").disabled = busy || !artworkCandidate || !artworkUrl || !review.checked || !el("artwork-rationale").value.trim();
    artworkFields.forEach(f=>f.disabled=busy);
    el("delivery-readback").disabled=busy || !artworkCandidate || !artworkUrl || !review.checked || !uuid.test(el("reconciliation-id").value.trim());
    el("release-artwork").disabled=busy || !artworkCandidate || !artworkUrl || !review.checked
        || !uuid.test(el("reconciliation-id").value.trim()) || !el("release-payment").checked || !el("release-scope").checked;
  }
  function reset() {
    manifest = brand = brandState = pendingBrand = null; review.checked = approval.checked = false;
    clearPackage();clearClosure();restoredOrder=null;el("offer-scope").readOnly=el("offer-terms").readOnly=el("checkout-offer-id").readOnly=false;offerWorkspace=null;el("starter-offer").hidden=true;el("offer-scope").value=el("offer-terms").value="";
    el("offer-approved").checked=el("offer-tax").checked=false;el("offer-status").textContent="";
    el("checkout-offer-id").value=el("checkout-url").value=el("checkout-status").textContent="";
    el("checkout-merchant").checked=el("checkout-clear").checked=false;
    clearImage(null);
    brandPanel.hidden = true; brandInputs.forEach(f=>f.value=""); el("brand-status").textContent="";
    summary.hidden = recipe.hidden = true; fields.forEach(f => f.value = "");
    ["campaign-name","campaign-id","brief"].forEach(id => el(id).textContent = "");
    el("result").textContent = "No preparation requested."; sync();
  }
  async function readQueue() {
    if(busy || queueLoading)return;
    const search=el("campaign-search").value.trim().toLowerCase();
    if(search && !uuid.test(search)){queueStatus.textContent="Enter a valid campaign UUID.";return;}
    queueLoading=true;sync();
    try{
      await session();
      const response=await get("/api/internal/creative-preparation/queue?includeProgress=true"+(search?"&campaignId="+encodeURIComponent(search):""));
      if(!response.ok)throw Error("Campaign queue unavailable (HTTP "+response.status+").");
      const result=await response.json();
      if(!Array.isArray(result.campaigns)||result.campaigns.length>50||!Array.isArray(result.families)
          ||result.dispatchAuthorized!==false||result.release!=="HELD"||result.delivery!=="NOT_SENT")throw Error("Invalid campaign queue response.");
      queuedCampaigns=result.campaigns.filter(x=>x&&uuid.test(x.campaignId)&&hex.test(x.briefSha256)
          &&typeof x.campaignName==="string"&&typeof x.creativeBrief==="string");
      queueSelect.replaceChildren(new Option("Select campaign",""));
      const milestones={RECIPE_NOT_RECORDED:"Needs recipe",RECIPE_RECORDED:"Recipe saved",IMAGE_RUN_RECORDED:"Image run recorded",IMAGE_RECORDED:"Image recorded",STAFF_REVIEW_PENDING:"Needs staff review",STAFF_REVISION_RECORDED:"Staff revision",STAFF_REVIEW_RECORDED:"Staff review recorded",ADVERTISER_REVIEW_PENDING:"Needs advertiser review",ADVERTISER_REVISION_RECORDED:"Advertiser requested changes",ADVERTISER_APPROVAL_RECORDED:"Advertiser approval recorded",NOT_LOADED:"Progress not loaded"};
      const revisionFirst=row=>["ADVERTISER_REVISION_RECORDED","STAFF_REVISION_RECORDED"].includes(row.creativeMilestone)?0:1;
      const orderLabels={OFFER_NOT_RECORDED:"Needs offer",AWAITING_ACCEPTANCE:"Awaiting acceptance",AWAITING_PAYMENT_INSTRUCTIONS:"Needs payment instructions",PAYMENT_INSTRUCTIONS_RECORDED:"Instructions recorded",RECONCILIATION_RECORDED:"Reconciliation recorded",REVIEW_REQUIRED:"Order needs review",NOT_LOADED:"Order progress not loaded"};
      const orderPriority=row=>({REVIEW_REQUIRED:0,RECONCILIATION_RECORDED:1,AWAITING_PAYMENT_INSTRUCTIONS:2,PAYMENT_INSTRUCTIONS_RECORDED:3,AWAITING_ACCEPTANCE:4,OFFER_NOT_RECORDED:5})[row.orderMilestone]??6;
      queuedCampaigns.sort((a,b)=>orderPriority(a)-orderPriority(b)||revisionFirst(a)-revisionFirst(b));
      for(const row of queuedCampaigns)queueSelect.add(new Option((orderLabels[row.orderMilestone]||"Order progress unavailable")+" | "+(milestones[row.creativeMilestone]||"Creative progress unavailable")+" | "+(deliveryLabels[row.deliveryMilestone]||"Delivery progress not loaded")+" — "+row.campaignName+" — "+row.campaignId,row.campaignId));
      const old=fields[0].value;fields[0].replaceChildren(new Option("Select eligible template",""));
      for(const family of result.families.filter(x=>typeof x==="string"&&x.length>0&&x.length<=128))fields[0].add(new Option(family,family));
      fields[0].value=old;
      const revisions=queuedCampaigns.filter(row=>revisionFirst(row)===0).length;
      const loaded=queuedCampaigns.filter(row=>Object.hasOwn(milestones,row.creativeMilestone)&&row.creativeMilestone!=="NOT_LOADED").length;
      const accepted=queuedCampaigns.filter(row=>["AWAITING_PAYMENT_INSTRUCTIONS","PAYMENT_INSTRUCTIONS_RECORDED","RECONCILIATION_RECORDED"].includes(row.orderMilestone)).length;
      const exceptions=queuedCampaigns.filter(row=>row.orderMilestone==="REVIEW_REQUIRED").length;
      const acknowledged=queuedCampaigns.filter(row=>row.deliveryMilestone==="RECEIPT_ACKNOWLEDGED_RECORDED").length;
      const deliveryReview=queuedCampaigns.filter(row=>row.deliveryMilestone==="DELIVERY_REVIEW_REQUIRED").length;
      queueStatus.textContent=queuedCampaigns.length+" eligible campaign(s); "+loaded+" with creative progress; "+revisions+" with revision feedback; "+accepted+" with current accepted-order milestones; "+exceptions+" requiring order review; "+acknowledged+" recorded customer receipt acknowledgments; "+deliveryReview+" delivery records requiring review. Only the first 20 loaded campaigns have progress readback. Search by exact campaign ID for other progress. Recorded milestones do not verify current payment or authorize delivery.";
    }catch(e){queuedCampaigns=[];queueSelect.replaceChildren(new Option("Queue unavailable",""));queueStatus.textContent=e.message;}
    finally{queueLoading=false;filterQueue();}
  }
  queueRefresh.addEventListener("click",readQueue);queueSelect.addEventListener("change",sync);
  queueOpen.addEventListener("click",async()=>{
    if(queueOpen.disabled)return;
    const row=queuedCampaigns.find(x=>x.campaignId===queueSelect.value);if(!row)return;
    const current=++epoch;reset();file.value="";
    const bytes=new TextEncoder().encode(row.campaignId+"\n"+row.campaignName+"\n"+row.creativeBrief);
    const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),x=>x.toString(16).padStart(2,"0")).join("");
    if(current!==epoch)return;
    if(digest!==row.briefSha256){status.textContent="Campaign checksum mismatch.";return;}
    manifest={campaignId:row.campaignId,briefSha256:digest};
    el("campaign-name").textContent=row.campaignName;el("campaign-id").textContent=row.campaignId;el("brief").textContent=row.creativeBrief;
    summary.hidden=false;status.textContent="Review the current campaign before preparing.";sync();
  });
  file.addEventListener("change", async () => {
    const current = ++epoch; reset();
    const f = file.files[0]; if (!f) return;
    try {
      if (f.size > 32768) throw Error("Manifest exceeds the permitted size.");
      const m = JSON.parse(await f.text());
      if (!m || m.schema !== "alpha.advertiser.campaign-creative-handoff.v1"
          || !uuid.test(m.campaignId) || !hex.test(m.briefSha256)
          || typeof m.campaignName !== "string" || !m.campaignName.trim() || m.campaignName.length > 256
          || typeof m.creativeBrief !== "string" || !m.creativeBrief.trim() || m.creativeBrief.length > 4000
          || m.status !== "DRAFT" || m.authorityStatus !== "UNVERIFIED" || m.release !== "HELD"
          || m.delivery !== "NOT_SENT" || m.modelCall !== "NOT_REQUESTED" || m.signedAuthorization !== false)
        throw Error("Not a valid held advertiser QA manifest.");
      const bytes = new TextEncoder().encode(m.campaignId + "\n" + m.campaignName + "\n" + m.creativeBrief);
      const digest = Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),b=>b.toString(16).padStart(2,"0")).join("");
      if (digest !== m.briefSha256) throw Error("Campaign checksum does not match.");
      if (current !== epoch) return;
      manifest = {campaignId:m.campaignId,briefSha256:digest};
      el("campaign-name").textContent = m.campaignName;
      el("campaign-id").textContent = m.campaignId;
      el("brief").textContent = m.creativeBrief;
      summary.hidden = false; status.textContent = "Manifest checksum matches. Review the brief before preparing.";
    } catch(e) { if (current === epoch) status.textContent = e instanceof SyntaxError ? "Invalid JSON manifest." : e.message; }
    finally { if (current === epoch) sync(); }
  });
  async function submit(action) {
    const revising=action==="revision",withRecipe = action === "recipe" || revising, brandAction = action === "SAVE_DRAFT" || action === "CONFIRM_DRAFT";
    if (busy || !manifest || !review.checked || (revising ? el("revision-save").disabled : withRecipe && save.disabled)
        || (action === "SAVE_DRAFT" && draftButton.disabled) || (action === "CONFIRM_DRAFT" && confirmButton.disabled)) return;
    const current = epoch; busy = true; sync(); status.textContent = "Preparing the selected campaign…";
    try {
      const csrf = await session();
      if (current !== epoch) return;
      const payload = {...manifest,operatorReviewedCampaign:true};
      if (brandAction) {
        const details = {brandAction:action,brandExpectedVersion:brandState.version,
          ...(action==="SAVE_DRAFT" ? {brandFields:readBrand()} : {customerBrandApproved:true})};
        const fingerprint = JSON.stringify(details);
        if (!pendingBrand || pendingBrand.fingerprint !== fingerprint)
          pendingBrand = {fingerprint,key:crypto.randomUUID()};
        Object.assign(payload,details,{brandIdempotencyKey:pendingBrand.key});
      }
      if (withRecipe) Object.assign(payload,{brandDnaId:brand,family:fields[0].value.trim(),headline:fields[1].value.trim(),cta:fields[2].value.trim()});
      if(revising)Object.assign(payload,{previousBriefId:imageTarget.briefId,revisionReviewId});
      const response = await fetch("/api/internal/creative-preparation",{method:"POST",credentials:"same-origin",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(payload)});
      if (current !== epoch) return;
      if (!response.ok) throw Error("Preparation not accepted (HTTP " + response.status + "). Check current campaign, permissions and consent.");
      const result = await response.json();
      if (result.campaignId !== manifest.campaignId || result.briefSha256 !== manifest.briefSha256
          || !uuid.test(result.workspaceId) || result.providerCall !== "NOT_REQUESTED"
          || result.release !== "HELD" || result.delivery !== "NOT_SENT" || result.dispatchAuthorized !== false
          || result.preparation !== (withRecipe ? "RECIPE_SAVED" : action === "SAVE_DRAFT" ? "BRAND_DRAFT_SAVED" : action === "CONFIRM_DRAFT" ? "BRAND_CONFIRMED" : "WORKSPACE_READY")
          || (withRecipe && (!uuid.test(result.productionBriefId) || !hex.test(result.recipeSha256))))
        throw Error("Unexpected response; preparation not confirmed.");
      if (!Number.isInteger(result.brandVersion) || result.brandVersion < 0
          || !["NOT_PREPARED","DRAFT","CONFIRMED"].includes(result.brandStatus)
          || (result.brandVersion > 0 && (!result.brandFields || brandKeys.some(k=>typeof result.brandFields[k]!=="string"))))
        throw Error("Brand response could not be verified.");
      const order=result.currentOrder;
      if(order!=null && (!uuid.test(order.offerId)||!hex.test(order.offerSha256)||order.amountCents!==14900||order.currency!=="usd"
          ||typeof order.scope!=="string"||!order.scope.trim()||order.scope.length>1000
          ||typeof order.terms!=="string"||!order.terms.trim()||order.terms.length>700
          ||!["AWAITING_ACCEPTANCE","AWAITING_PAYMENT_INSTRUCTIONS","PAYMENT_INSTRUCTIONS_RECORDED","RECONCILIATION_RECORDED","REVIEW_REQUIRED"].includes(order.milestone)))
        throw Error("Stored order could not be verified.");
      if(order!=null && (order.milestone==="RECONCILIATION_RECORDED"? !uuid.test(order.reconciliationId||""):order.reconciliationId!=null))
        throw Error("Stored order reconciliation reference invalid.");
      clearPackage();clearClosure();restoredOrder=order??null;
      if(order?.packageClosure){const c=order.packageClosure;if(!uuid.test(c.closureId)||c.grossCents!==14900||!Number.isSafeInteger(c.contributionCents)||c.currency!=="USD"||c.status!=="CLOSURE_REPORTED_NOT_LEDGER_POSTED")throw Error("Unexpected closure record.");el("closure-status").textContent="Closure recorded: "+c.closureId+" | Historical reported contribution USD "+(c.contributionCents/100).toFixed(2)+". Not ledger posted."; }
      if(order?.packageRevision){const rev=order.packageRevision;if(!uuid.test(rev.revisionId)||typeof rev.feedback!=="string"||!rev.feedback.trim()||rev.feedback.length>400||typeof order.packageRevisionDelivered!=="boolean")throw Error("Unexpected package revision record.");el("package-status").textContent=(order.packageRevisionDelivered?"Revised handoff already recorded.":"Included revision requested. Select all six files in the revised package, including unchanged files.")+" Feedback: "+rev.feedback;}
      offerWorkspace=result.workspaceId;el("starter-offer").hidden=false;
      if(restoredOrder){
        el("offer-scope").value=order.scope;el("offer-terms").value=order.terms;
        el("checkout-offer-id").value=order.offerId;
        el("offer-approved").checked=el("offer-tax").checked=false;
        el("checkout-merchant").checked=el("checkout-clear").checked=false;
        el("checkout-url").value="";
        el("offer-status").textContent="Existing immutable offer: "+order.offerId;
        el("checkout-status").textContent=({AWAITING_ACCEPTANCE:"Await customer acceptance.",AWAITING_PAYMENT_INSTRUCTIONS:"Accepted order; independently check Stripe before preparing instructions.",PAYMENT_INSTRUCTIONS_RECORDED:"Instructions already recorded. After checking current Stripe status, recover the same private link if needed.",RECONCILIATION_RECORDED:"Reconciliation recorded. Continue creative preparation; verify current payment before release.",REVIEW_REQUIRED:"Resolve order discrepancies before proceeding."})[order.milestone];
      }
      // Prefill only a new empty offer; never replace saved scope or staff edits.
      if(!restoredOrder && !el("offer-scope").value.trim()){
        el("offer-scope").value="Digital Advertising Starter Package: three advertising creatives total (two static or carousel advertising images and one short social media or vertical video advertisement), three advertising copy sets, one primary language, and one included revision round. Estimated turnaround: 48–72 hours after confirmed payment and receipt of complete brief and usable materials. Excludes advertising media expenditure, ongoing advertising management, paid placement and guaranteed results.";
      }
      el("offer-scope").readOnly=el("offer-terms").readOnly=!!restoredOrder;
      el("checkout-offer-id").readOnly=!!restoredOrder;
      const values = Object.fromEntries(brandKeys.map(k=>[k,result.brandFields?.[k]??""]));
      brandState = {version:result.brandVersion,status:result.brandStatus,fields:values};
      brandInputs.forEach((f,i)=>f.value=values[brandKeys[i]]);
      pendingBrand = null; approval.checked = false; brandPanel.hidden = false;
      el("brand-status").textContent = "Brand status: " + result.brandStatus + " | Revision " + result.brandVersion;
      brand = result.brandStatus === "CONFIRMED" && uuid.test(result.brandDnaId) ? result.brandDnaId : null;
      recipe.hidden = !brand;
      let recipeNotice="";
      if(result.recipeFields!=null){
        const saved=result.recipeFields;
        if(!brand || !uuid.test(result.productionBriefId) || !hex.test(result.recipeSha256)
            || typeof saved.family!=="string" || !saved.family.trim() || saved.family.length>128
            || typeof saved.headline!=="string" || !saved.headline.trim() || saved.headline.length>500
            || typeof saved.cta!=="string" || !saved.cta.trim() || saved.cta.length>500)
          throw Error("Stored recipe fields could not be verified.");
        fields[0].value=saved.family;fields[1].value=saved.headline;fields[2].value=saved.cta;
        recipeNotice=fields[0].value===saved.family?" Stored production copy restored.":" Stored copy restored; select a currently eligible template before saving a revision.";
      }
      clearImage(brand && uuid.test(result.productionBriefId) && hex.test(result.recipeSha256)
        ? {workspaceId:result.workspaceId,briefId:result.productionBriefId} : null);
      el("result").textContent = "Workspace: " + result.workspaceId + " | Brand: " + result.brandStatus
        + (withRecipe ? " | Recipe: " + result.productionBriefId + " | SHA-256: " + result.recipeSha256 : "")
        + " | Release HELD; no provider call or delivery." + recipeNotice;
      status.textContent = withRecipe ? (revising?"Revised recipe saved. Customer must grant fresh provider consent.":"Recipe saved.") : brandAction ? result.preparation === "BRAND_CONFIRMED" ? "Brand confirmed. Prepare the recipe." : "Brand draft saved. Confirm only after advertiser approval." : brand ? "Workspace ready; confirmed brand available." : "Workspace ready; enter the advertiser's brand information.";
    } catch(e) { status.textContent = e.message;if(revising)el("revision-status").textContent=e.message; }
    finally { busy = false; sync(); }
  }
  let paidPanel=null,paidPreviewUrls=[];
  function clearPaidPanel(){paidPreviewUrls.forEach(url=>URL.revokeObjectURL(url));paidPreviewUrls=[];paidPanel?.remove();paidPanel=null;}
  function renderPaidPanel(){
    clearPaidPanel();
    if(!packageReady()||!imageTarget||!manifest)return;
    const order=restoredOrder,target=imageTarget,current=epoch;
    const records=Array.isArray(order.paidArtwork)?order.paidArtwork:[];
    const section=document.createElement("section");paidPanel=section;imagePanel.after(section);
    const title=document.createElement("h3");title.textContent="Paid Starter artwork — Sunburst High";section.appendChild(title);
    const still=()=>current===epoch&&order===restoredOrder&&target===imageTarget&&section.isConnected;
    const field=(container,label,tag="input")=>{const wrap=document.createElement("label"),control=document.createElement(tag);wrap.append(document.createTextNode(label+" "),control);container.appendChild(wrap);return control;};
    const button=(container,label,handler)=>{const b=document.createElement("button");b.type="button";b.textContent=label;b.addEventListener("click",async()=>{if(!still()||busy||!review.checked||b.disabled)return;b.disabled=true;busy=true;sync();try{await handler();}catch(e){if(still())notice.textContent=e.message;}finally{busy=false;if(still())b.disabled=false;sync();}});container.appendChild(b);return b;};
    const notice=document.createElement("p");notice.setAttribute("role","status");section.appendChild(notice);
    const call=async(payload)=>{const csrf=await session();if(!still())throw Error("Order changed; reload.");const response=await fetch("/api/internal/creative-image-reservation",{method:"POST",credentials:"same-origin",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(payload)});if(!response.ok)throw Error("Paid artwork action unavailable (HTTP "+response.status+").");if(!still())throw Error("Order changed; reload.");return response;};
    for(const outputId of packageIds.slice(0,2)){
      const slot=document.createElement("div"),heading=document.createElement("h4");heading.textContent=outputId.endsWith("_1")?"Static creative 1":"Static creative 2";slot.appendChild(heading);section.appendChild(slot);
      // Task 5: the original run and, if reserved, its one correction retry (each reviewed separately).
      const outputRuns=records.filter(r=>r.outputId===outputId&&uuid.test(r.runId||"")&&uuid.test(r.briefId||"")&&r.briefSha256===manifest.briefSha256);
      const run=outputRuns.find(r=>(r.revisionRound??0)===0);
      const payload={...manifest,workspaceId:target.workspaceId,briefId:run?.briefId??target.briefId,offerId:order.offerId,reconciliationId:order.reconciliationId,outputId,operatorBudgetApproved:false};
      if(!run){
        const consent=order.paidConsentReceiptId;
        if(!uuid.test(consent||"")){slot.append("Await exact customer Sunburst consent.");continue;}
        const intake=field(slot,"Complete intake reviewed"),budget=field(slot,"Configured budget approved");intake.type=budget.type="checkbox";
        button(slot,"Reserve artwork (held)",async()=>{if(!intake.checked||!budget.checked)throw Error("Confirm intake and budget first.");const receipt=await (await call({...payload,action:"RESERVE_PAID_STARTER",consentReceiptId:consent,operatorBudgetApproved:true,completeIntakeReviewed:true})).json();if(!uuid.test(receipt.runId||"")||receipt.outputId!==outputId||receipt.budgetReserved!==true||receipt.dispatchAuthorized!==false||receipt.release!=="HELD")throw Error("Unexpected reservation receipt.");notice.textContent="Reservation "+receipt.runId+" recorded. Reload order for status. No generation dispatched by this action.";intake.checked=budget.checked=false;});continue;
      }
      for(const run of outputRuns.filter(r=>(r.revisionRound??0)===0||r.revisionRound===1&&r.retryOfRunId===outputRuns.find(o=>(o.revisionRound??0)===0)?.runId)){
      if(run.revisionRound===1){const h=document.createElement("p");h.textContent="Correction retry of "+run.retryOfRunId+" — applied fixed corrections: "
        +(Array.isArray(run.appliedCorrectionLines)?run.appliedCorrectionLines.map(String).join(" · "):"none");slot.appendChild(h);}
      const progress=document.createElement("p");progress.textContent=run.status+" | USD "+run.reservedUsd+" reserved | Cost: "+run.costStatus+" | QA: "+(run.qualityDecision??"pending")+(Array.isArray(run.rejectionCodes)&&run.rejectionCodes.length?" | Reasons: "+run.rejectionCodes.filter(c=>REJECTION_CODES.includes(c)).join(", "):"")+(run.qaIndependence==="INDEPENDENT_OF_REQUESTER"?" | QA independent of requester":run.qaIndependence==="SAME_PRINCIPAL_AS_REQUESTER"?" | QA by the requesting principal (not independent)":run.qaIndependence==="UNKNOWN_IDENTITY"?" | QA independence unknown (missing identity)":"");slot.appendChild(progress);
      // Task 5: evidence-backed correction plan from the recorded QA. Held: no retry, reservation or provider call is made here.
      const plan=run.correctionPlan;
      // Shown only when bound to this exact run: output, artwork digest, recorded decision and a known status.
      if(plan&&plan.schema==="alpha.starter-artwork-correction-plan/v1"&&plan.runId===run.runId&&plan.paidGenerationAuthorized===false
        &&plan.providerCalls===0&&hex.test(run.correctionPlanSha256||"")&&Array.isArray(plan.correctionLines)
        &&["HELD_BUDGET_APPROVAL_REQUIRED","NOT_ELIGIBLE_NO_RECORDED_REASONS"].includes(plan.status)
        &&plan.outputId===run.outputId&&plan.sourceArtworkSha256===run.artworkSha256&&plan.decision===run.qualityDecision
        &&["REVISE","FAIL"].includes(plan.decision)&&(plan.status!=="HELD_BUDGET_APPROVAL_REQUIRED"||plan.correctionLines.length>0)){
        const box=document.createElement("div");box.className="correction-plan";
        const head=document.createElement("p");
        head.textContent=plan.status==="HELD_BUDGET_APPROVAL_REQUIRED"
          ?"Correction plan for "+plan.decision+" of "+plan.sourceArtworkSha256.slice(0,12)+" (held — a retry needs separate owner budget approval; nothing generated). Server-provided plan SHA-256: "+run.correctionPlanSha256
          :"No correction plan: this rejection was recorded without ACA-6 reasons. Nothing is inferred.";
        box.appendChild(head);
        if(plan.status==="HELD_BUDGET_APPROVAL_REQUIRED"){const list=document.createElement("ul");
          for(const line of plan.correctionLines){const li=document.createElement("li");li.textContent=String(line);list.appendChild(li);}box.appendChild(list);}
        slot.appendChild(box);
        // One retry per output, explicitly budget-approved by the operator for this exact plan. It reserves only; no generation.
        if(plan.status==="HELD_BUDGET_APPROVAL_REQUIRED"&&run.retryReserved===false&&(run.revisionRound??0)===0&&uuid.test(order.paidConsentReceiptId||"")){
          const intakeR=field(box,"Complete intake reviewed"),budgetR=field(box,"I approve the budget for exactly one correction retry of this output");intakeR.type=budgetR.type="checkbox";
          const planSha=run.correctionPlanSha256;
          button(box,"Reserve one correction retry (held)",async()=>{if(!intakeR.checked||!budgetR.checked)throw Error("Confirm intake and the one-retry budget first.");
            const receipt=await(await call({...payload,action:"RESERVE_PAID_STARTER_RETRY",consentReceiptId:order.paidConsentReceiptId,operatorBudgetApproved:true,completeIntakeReviewed:true,correctionPlanSha256:planSha})).json();
            if(!uuid.test(receipt.runId||"")||receipt.retryOfRunId!==run.runId||receipt.revisionRound!==1||receipt.correctionPlanSha256!==planSha
              ||receipt.budgetReserved!==true||receipt.dispatchAuthorized!==false||receipt.providerCalls!==0||receipt.release!=="HELD")throw Error("Unexpected retry reservation receipt.");
            notice.textContent="Correction retry "+receipt.runId+" reserved (held). Reload order for status. No generation dispatched by this action.";intakeR.checked=budgetR.checked=false;});
        }
      }
      if(run.status!=="SUCCEEDED_PENDING_REVIEW"||!hex.test(run.artworkSha256||""))continue;
      const exact={...payload,runId:run.runId,artworkSha256:run.artworkSha256};
      let viewed=false;
      button(slot,"Preview original artwork",async()=>{const response=await call({...exact,action:"PREVIEW_PAID_ARTWORK"});const blob=await response.blob();if(!still()||blob.type!=="image/png"||blob.size<1||blob.size>16*1024*1024)throw Error("Unexpected artwork response.");const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await blob.arrayBuffer())),b=>b.toString(16).padStart(2,"0")).join("");if(!still()||digest!==run.artworkSha256)throw Error("Artwork checksum mismatch.");const url=URL.createObjectURL(blob);paidPreviewUrls.push(url);const img=document.createElement("img");img.src=url;img.alt="Exact generated advertising artwork";img.style.maxWidth="100%";slot.appendChild(img);viewed=true;notice.textContent="Original checksum verified. Review actual visual quality.";});
      if(!run.qualityDecision){
        const select=(label,values)=>{const c=field(slot,label,"select");for(const value of ["",...values]){const option=document.createElement("option");option.value=value;option.textContent=value||"Select";c.appendChild(option);}return c;};
        const decision=select("Decision",["PASS","REVISE","FAIL"]),gates=["Customization","Quality parity","Originality","Geographic authenticity"].map(x=>select(x,["PASS","FAIL"]));
        const defect=field(slot,"Critical defect");defect.type="checkbox";const rationale=field(slot,"Review rationale","textarea");rationale.maxLength=400;
        // ACA-6 rejection taxonomy: a REVISE or FAIL names why, so rejected work teaches QA (at most six reasons).
        const reasons=document.createElement("fieldset"),legend=document.createElement("legend");legend.textContent="Rejection reasons (required for REVISE or FAIL)";reasons.appendChild(legend);
        const reasonBoxes=REJECTION_CODES.map(code=>{const label=document.createElement("label"),box=document.createElement("input");box.type="checkbox";box.value=code;label.append(box," "+code.replaceAll("_"," ").toLowerCase());reasons.appendChild(label);return box;});
        slot.appendChild(reasons);
        button(slot,"Record exact QA",async()=>{if(!viewed||!decision.value||gates.some(x=>!x.value)||!rationale.value.trim())throw Error("Preview and complete every quality judgment.");const codes=reasonBoxes.filter(x=>x.checked).map(x=>x.value);if(decision.value==="PASS"?codes.length:!codes.length||codes.length>6)throw Error(decision.value==="PASS"?"PASS carries no rejection reason.":"Name one to six rejection reasons for REVISE or FAIL.");const judgment={decision:decision.value,customization:gates[0].value,qualityParity:gates[1].value,originality:gates[2].value,geographicAuthenticity:gates[3].value,criticalDefect:defect.checked,rationale:rationale.value.trim(),...(codes.length?{rejectionCodes:codes}:{})};if(judgment.decision==="PASS"&&(judgment.criticalDefect||gates.some(x=>x.value!=="PASS")))throw Error("PASS requires all four gates and no critical defect.");const receipt=await (await call({...exact,action:"RECORD_PAID_ARTWORK_QA",artworkReview:judgment})).json();if(receipt.runId!==run.runId||receipt.artworkSha256!==run.artworkSha256||receipt.decision!==judgment.decision||receipt.release!=="HELD")throw Error("Unexpected QA receipt.");notice.textContent="Quality review recorded. Reload order to use the exact approved output.";});
      }
      if(run.qualityDecision==="PASS"){const sourceNote=document.createElement("p");sourceNote.textContent="Approved original is automatically selected for the six-output package. No download or re-upload required.";slot.appendChild(sourceNote);}
      if(run.qualityDecision==="PASS"&&copyReady()&&!order.packageRevision&&order.packageEvidence.outputs.some(x=>x.id===outputId&&x.sha256===run.artworkSha256)){
        const approved=field(slot,"Current payment and private copy reviewed");approved.type="checkbox";
        button(slot,run.revisionRound===1?"Store approved retry in private package":"Store original in private package",async()=>{if(!approved.checked)throw Error("Confirm current payment and private copy approval.");const csrf=await session();if(!still())return;const ev=order.packageEvidence;const response=await fetch("/api/internal/creative-preparation/starter-package-file",{method:"POST",credentials:"same-origin",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({campaignId:manifest.campaignId,offerId:order.offerId,evidenceId:ev.evidenceId,manifestSha256:ev.manifestSha256,outputId,sourceRunId:run.runId,currentPaymentReviewed:true,privateCopyApproved:true})});if(!response.ok)throw Error("Original custody unavailable (HTTP "+response.status+").");const receipt=await response.json();if(!still())return;if(receipt.outputId!==outputId||receipt.sha256!==run.artworkSha256||receipt.evidenceId!==ev.evidenceId||receipt.status!=="PRIVATE_COPY_STORED"||receipt.deliveryExecuted!==false)throw Error("Unexpected private copy receipt.");notice.textContent="Exact original stored. Customer receipt remains separate.";approved.checked=false;});
      }
      }
    }

    // Owner-approved Treatment C; exact original square PASS artwork, local FFmpeg only.
    if(order.milestone==="RECONCILIATION_RECORDED"&&uuid.test(order.reconciliationId||"")
      &&uuid.test(order.paidConsentReceiptId||"")){
      const video=document.createElement("div"),heading=document.createElement("h4");
      heading.textContent="Starter video — owner-approved Treatment C";video.appendChild(heading);section.appendChild(video);
      const explanation=document.createElement("p");
      explanation.textContent="Vertical 1080×1920 · 10 seconds · 24 fps H.264/yuv420p · silent · no added text or logo. Uses one exact PASS-approved square artwork, uncropped as foreground over its blurred cover-crop backdrop. Local FFmpeg only; no paid provider calls. Render remains HELD and is not customer delivery.";
      video.appendChild(explanation);
      const eligible=records.filter(r=>["static_or_carousel_creative_1","static_or_carousel_creative_2"].includes(r.outputId)
        &&r.status==="SUCCEEDED_PENDING_REVIEW"&&r.qualityDecision==="PASS"
        &&uuid.test(r.runId||"")&&uuid.test(r.briefId||"")&&r.briefSha256===manifest.briefSha256&&hex.test(r.artworkSha256||""));
      if(!eligible.length){video.append("Await an original static creative with recorded PASS QA.");}
      else{
        const source=field(video,"Approved source artwork","select");
        eligible.forEach(r=>{const o=document.createElement("option");o.value=r.runId;o.textContent=r.outputId+" — "+r.artworkSha256.slice(0,12);source.appendChild(o);});
        let selected=eligible[0],videoManifest=null,videoManifestSha256=null,authorization=null;
        source.value=selected.runId;
        source.addEventListener("change",()=>{selected=eligible.find(r=>r.runId===source.value)||eligible[0];videoManifest=null;videoManifestSha256=null;authorization=null;factoryPackageVideo=null;el("package-delivered").checked=el("package-copy-approved").checked=false;sync();});
        const videoPreparation={spec:{width:1080,height:1920,durationMilliseconds:10000,codec:"h264"},reviewedAgainstApprovedBrief:true};
        const payload=(action,extra={})=>({...manifest,workspaceId:target.workspaceId,briefId:selected.briefId,
          offerId:order.offerId,reconciliationId:order.reconciliationId,outputId:selected.outputId,
          runId:selected.runId,artworkSha256:selected.artworkSha256,consentReceiptId:order.paidConsentReceiptId,
          operatorBudgetApproved:false,completeIntakeReviewed:false,action,videoPreparation,
          ...(videoManifestSha256?{videoManifestSha256}:{}),...extra});
        const callTo=async(path,body)=>{
          const csrf=await session();if(!still())throw Error("Order changed; reload.");
          const response=await fetch(path,{method:"POST",credentials:"same-origin",cache:"no-store",
            headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});
          if(!response.ok){
            let detail={};try{detail=await response.json();}catch{}
            const next=detail.nextAction?" "+detail.nextAction:"";
            throw Error((detail.error||("Starter video action unavailable (HTTP "+response.status+")."))+next);
          }
          if(!still())throw Error("Order changed; reload.");return response;
        };
        button(video,"Prepare exact video manifest (held)",async()=>{
          const result=await(await call(payload("PREPARE_STARTER_VIDEO"))).json();
          if(result.manifest?.schema!=="alpha-starter-video-preparation/v1"||result.manifest.sourceRunId!==selected.runId
            ||result.manifest.sourceArtworkSha256!==selected.artworkSha256||result.manifest.videoSpec?.width!==1080
            ||result.manifest.videoSpec?.height!==1920||result.manifest.videoSpec?.durationMilliseconds!==10000
            ||result.manifest.videoSpec?.codec!=="h264"||result.manifest.revisionRound!==0
            ||!hex.test(result.manifestSha256||"")||result.renderAuthorized!==false||result.dispatchAuthorized!==false
            ||result.delivery!=="NOT_SENT")throw Error("Unexpected or changed video preparation receipt.");
          videoManifest=result.manifest;videoManifestSha256=result.manifestSha256;authorization=null;
          notice.textContent="Exact video manifest prepared: "+videoManifestSha256+". No render dispatched.";
        });
        button(video,"Admit approved source to private Factory custody",async()=>{
          if(!videoManifest)throw Error("Prepare the exact video manifest first.");
          const result=await(await call(payload("ADMIT_STARTER_VIDEO_SOURCE",{videoSourceTransferApproved:true}))).json();
          if(result.status!=="HELD_SOURCE_STORED"||result.manifestSha256!==videoManifestSha256
            ||result.release!=="HELD"||result.delivery!=="NOT_SENT"||result.renderAuthorized!==false
            ||result.dispatchAuthorized!==false||result.paymentAuthorized!==false)throw Error("Exact private source custody not confirmed.");
          notice.textContent="Factory source custody confirmed and held. No render started.";
        });
        button(video,"Read exact Factory video status",async()=>{
          if(!videoManifest)throw Error("Prepare the exact video manifest first.");
          const result=await(await call(payload("READ_STARTER_VIDEO_STATUS"))).json();
          if(result.manifestSha256!==videoManifestSha256||result.release!=="HELD"||result.delivery!=="NOT_SENT"
            ||!["SOURCE_HELD","RENDER_QUEUED","RENDERED","RENDER_FAILED"].includes(result.state))throw Error("Unexpected Factory status.");
          notice.textContent="Factory video status: "+result.state+". Release HELD; delivery NOT_SENT.";
        });
        const approveOne=field(video,"I approve exactly one render of this order and source artwork");
        approveOne.type="checkbox";
        const approveNoPaid=field(video,"I approve local FFmpeg only; no paid provider calls");
        approveNoPaid.type="checkbox";
        button(video,"Record owner one-render authorization",async()=>{
          if(!videoManifest||!approveOne.checked||!approveNoPaid.checked)
            throw Error("Prepare the manifest and explicitly approve one local render with no paid provider calls.");
          const request={campaignId:manifest.campaignId,offerId:order.offerId,workspaceId:target.workspaceId,
            reconciliationId:order.reconciliationId,sourceRunId:selected.runId,sourceOutputId:selected.outputId,
            sourceArtworkSha256:selected.artworkSha256,briefId:selected.briefId,briefSha256:selected.briefSha256,
            manifestSha256:videoManifestSha256,videoPreparation,ownerApprovedSingleRender:true,noPaidProviderCallsApproved:true};
          const result=await(await callTo("/api/internal/starter-video/render-authorization",request)).json();
          if(!uuid.test(result.authorization?.authorizationId||"")||!hex.test(result.authorizationSha256||"")
            ||result.authorization.manifestSha256!==videoManifestSha256
            ||result.authorization.treatmentSha256!=="6b2324319a305bebabb9b4c3b50548c4326d8db28dd1a10a17199b27fcdf2449"
            ||result.status!=="AUTHORIZED_ONE_RENDER"||result.renderAuthorized!==true||result.dispatchAuthorized!==false
            ||result.paymentAuthorized!==false||result.maxIncrementalProviderCostUsd!==0
            ||result.release!=="HELD"||result.delivery!=="NOT_SENT")throw Error("Owner render authorization was not recorded exactly.");
          authorization={id:result.authorization.authorizationId,sha256:result.authorizationSha256};
          notice.textContent="One-render authorization recorded: "+authorization.id+". Authorization did not dispatch rendering.";
          approveOne.checked=approveNoPaid.checked=false;
        });
        const approveDispatch=field(video,"I separately approve dispatch of this exact one-render authorization now");
        approveDispatch.type="checkbox";
        button(video,"Dispatch the authorized one render",async()=>{
          if(!videoManifest||!authorization||!approveDispatch.checked)
            throw Error("Record the authorization and explicitly approve its one-time dispatch.");
          const request={campaignId:manifest.campaignId,offerId:order.offerId,workspaceId:target.workspaceId,
            reconciliationId:order.reconciliationId,sourceRunId:selected.runId,sourceOutputId:selected.outputId,
            sourceArtworkSha256:selected.artworkSha256,briefId:selected.briefId,briefSha256:selected.briefSha256,
            manifestSha256:videoManifestSha256,videoPreparation,ownerApprovedSingleRender:true,noPaidProviderCallsApproved:true,
            authorizationId:authorization.id,authorizationSha256:authorization.sha256};
          const result=await(await callTo("/api/internal/starter-video/render-dispatch",request)).json();
          if(result.status?.state){notice.textContent="Existing Factory status: "+result.status.state+". No second render request was sent.";approveDispatch.checked=false;
            if(result.status.state==="RENDER_QUEUED"||result.status.state==="RENDERED")await followRender();return;}
          const receipt=result.renderReceipt;
          if(!receipt||receipt.schema!=="alpha.henry-ford.starter-video-render-authorization/v1"
            ||receipt.authorizationId!==authorization.id||receipt.authorizationSha256!==authorization.sha256
            ||receipt.manifestSha256!==videoManifestSha256||receipt.treatmentSha256!=="6b2324319a305bebabb9b4c3b50548c4326d8db28dd1a10a17199b27fcdf2449"
            ||receipt.renderAttempt!==1||!["RENDER_QUEUED","RENDERED","RENDER_FAILED"].includes(receipt.state)
            ||receipt.release!=="HELD"||receipt.delivery!=="NOT_SENT"||receipt.dispatchAuthorized!==false
            ||receipt.paymentAuthorized!==false||result.renderRequestSent!==true)throw Error("Factory did not return the exact one-render receipt.");
          notice.textContent="Render receipt: "+receipt.state+". Attempt 1; release HELD; delivery NOT_SENT.";
          approveDispatch.checked=false;
          if(receipt.state!=="RENDER_FAILED")await followRender();
        });
        // Exact, checksum-verified private playback of the rendered Treatment C MP4.
        const previewMp4=async()=>{
          if(!videoManifest)throw Error("Prepare the exact video manifest first.");
          const previewRun=selected.runId,previewManifest=videoManifestSha256;
          const stillPreview=()=>still()&&selected.runId===previewRun&&videoManifestSha256===previewManifest;
          const state=await(await call(payload("READ_STARTER_VIDEO_STATUS"))).json();
          if(!stillPreview())throw Error("Video source changed; prepare again.");
          if(state.state!=="RENDERED"||state.manifestSha256!==videoManifestSha256||state.treatmentSha256!=="6b2324319a305bebabb9b4c3b50548c4326d8db28dd1a10a17199b27fcdf2449"||state.release!=="HELD"||state.delivery!=="NOT_SENT"||!hex.test(state.videoSha256||"")||!hex.test(state.qaReceiptSha256||"")||state.qaReceipt?.width!==1080||state.qaReceipt?.height!==1920||state.qaReceipt?.durationMilliseconds!==10000||state.qaReceipt?.frameCount!==240||state.qaReceipt?.codec!=="h264"||state.qaReceipt?.videoSha256!==state.videoSha256)throw Error("Exact rendered Treatment C status required.");
          const response=await call(payload("PREVIEW_STARTER_VIDEO"));
          const blob=await response.blob();if(!still()||blob.type!=="video/mp4"||blob.size<12||blob.size>8*1024*1024)
            throw Error("Exact private MP4 preview unavailable.");
          if(blob.size!==state.videoBytes)throw Error("MP4 size differs from Factory receipt.");
          const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await blob.arrayBuffer())),b=>b.toString(16).padStart(2,"0")).join("");
          if(!stillPreview()||digest!==state.videoSha256)throw Error("MP4 source or checksum differs from Factory receipt.");
          const sourceRef={offerId:order.offerId,reconciliationId:order.reconciliationId,videoRunId:selected.runId,videoSourceOutputId:selected.outputId,sourceArtworkSha256:selected.artworkSha256,videoManifestSha256,videoPreparation,sha256:digest};
          const url=URL.createObjectURL(blob);paidPreviewUrls.push(url);
          const player=document.createElement("video");player.controls=true;player.preload="metadata";player.playsInline=true;player.src=url;
          player.style.maxWidth="100%";video.appendChild(player);
          const use=document.createElement("button");use.type="button";use.textContent="Use this reviewed Factory MP4 in the original package";
          use.addEventListener("click",()=>{if(!still()||busy||!review.checked||order.packageRevision||selected.runId!==sourceRef.videoRunId||videoManifestSha256!==sourceRef.videoManifestSha256)return;
            if(order.packageEvidence&&order.packageEvidence.outputs?.[2]?.sha256!==digest){notice.textContent="Rendered MP4 differs from the recorded package.";return;}
            factoryPackageVideo=sourceRef;packageFiles[2].value="";el("package-delivered").checked=el("package-copy-approved").checked=false;sync();
            notice.textContent="Exact Factory MP4 selected: "+digest+". No handoff, approval or delivery recorded.";});
          video.appendChild(use);
          notice.textContent="Private MP4 preview only. Review before selecting it for the package. Customer delivery remains NOT_SENT.";
        };
        // Queued lifecycle: follow the one authorized render with bounded status polling (no new render request),
        // then open the checksum-verified private preview automatically. Nothing is released or delivered.
        // Single follower bound to the selected run and manifest; it only reads status. A long queue is a normal
        // state (Factory may wait behind earlier renders), so the bounded window ends without an error.
        let following=null;
        const followRender=async()=>{
          if(!videoManifest)throw Error("Prepare the exact video manifest first.");
          if(following){notice.textContent="Already following this render.";return;}
          const token={run:selected.runId,manifest:videoManifestSha256};following=token;
          const bound=()=>still()&&following===token&&selected.runId===token.run&&videoManifestSha256===token.manifest;
          try{
            for(let poll=1;poll<=36;poll++){
              if(!bound())throw Error("Selection changed; status polling stopped.");
              const state=await(await call(payload("READ_STARTER_VIDEO_STATUS"))).json();
              if(!bound())throw Error("Selection changed; status polling stopped.");
              if(state.manifestSha256!==token.manifest||state.release!=="HELD"||state.delivery!=="NOT_SENT")throw Error("Unexpected Factory status.");
              if(state.state==="RENDERED"){notice.textContent="Render complete; verifying checksum for private preview.";await previewMp4();return;}
              if(state.state==="RENDER_FAILED")throw Error("Factory reports RENDER_FAILED. No automatic retry; a new owner authorization is required.");
              if(state.state!=="RENDER_QUEUED")throw Error("Factory status is "+state.state+"; no render is in progress.");
              notice.textContent="Render queued at Factory (check "+poll+" of 36). Release HELD; delivery NOT_SENT.";
              if(poll<36)await new Promise(r=>setTimeout(r,5000));
            }
            notice.textContent="Still rendering at Factory (queued behind earlier renders). Not a failure: use Follow render until ready to check again. No further render was requested.";
          }finally{if(following===token)following=null;}
        };
        button(video,"Follow render until ready",followRender);
        button(video,"Preview privately rendered MP4",previewMp4);
      }
    }
  }
  function clearImage(target) {
    imageTarget = target; imageGrant = null; imagePanel.hidden = !target;
    clearArtwork();
    budgetApproval.checked = false; el("image-readiness").textContent = ""; el("image-receipt").textContent = "";
    renderPaidPanel();
  }
  async function imageAction(action) {
    if (!imageTarget || !manifest || !review.checked || busy || (action==="RESERVE" && imageReserve.disabled)) return;
    const current = epoch; busy = true; sync();
    try {
      const csrf = await session();
      const payload = {...manifest,...imageTarget,action};
      if (action==="RESERVE") Object.assign(payload,{consentReceiptId:imageGrant,operatorBudgetApproved:true});
      const response = await fetch("/api/internal/creative-image-reservation",{method:"POST",credentials:"same-origin",cache:"no-store",
        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(payload)});
      if (current !== epoch) return;
      if (!response.ok) throw Error("Reservation unavailable (HTTP "+response.status+"). Check advertiser consent, pilot budget and billing status.");
      const result = await response.json();
      if (result.dispatchAuthorized !== false || result.release !== "HELD" || result.delivery !== "NOT_SENT")
        throw Error("Unexpected reservation response.");
      imageGrant = null; budgetApproval.checked = false;
      if (uuid.test(result.runId)) {
        if (result.workspaceId !== imageTarget.workspaceId || result.briefId !== imageTarget.briefId || !hex.test(result.inputSha256))
          throw Error("Run receipt does not match this recipe.");
        el("image-receipt").textContent = JSON.stringify(result,null,2);
        el("image-readiness").textContent = "Existing image run: "+result.status+". No additional dispatch authorized.";
        clearArtwork();
        if (result.status==="SUCCEEDED_PENDING_REVIEW") {artworkRun=result.runId;artworkPanel.hidden=false;}
      } else {
        if (result.campaignId !== manifest.campaignId || !uuid.test(result.consentReceiptId)) throw Error("Consent receipt could not be verified.");
        const ready = result.imagePilotConfigured === true && result.readiness?.imageReady === true;
        if (ready) imageGrant = result.consentReceiptId;
        el("image-readiness").textContent = ready ? "Consent current. Reserve USD "+result.readiness.imageReservationUsd+" for one image."
          : result.readiness?.billingAnomaly===true ? "Consent recorded; a prior provider billing anomaly requires reconciliation."
          : result.imagePilotConfigured!==true ? "Consent recorded; this exact recipe is not authorized by the current pilot configuration."
          : "Consent recorded; reservation unavailable. Daily requests: "+result.readiness?.callsReservedToday+"/"+result.readiness?.maxCallsPerDay
            +"; daily reserved USD "+result.readiness?.reservedTodayUsd+"/"+result.readiness?.dailyBudgetUsd
            +"; total reserved USD "+result.readiness?.reservedTotalUsd+"/"+result.readiness?.totalBudgetUsd
            +". Daily allowance resets at 00:00 UTC.";
      }
    } catch(e) { imageGrant=null;budgetApproval.checked=false;el("image-readiness").textContent=e.message; }
    finally {busy=false;sync();}
  }
  function clearArtwork() {
    clearPlacement();placementPanel.hidden=true;
    if (artworkUrl) URL.revokeObjectURL(artworkUrl);
    artworkUrl=artworkRun=artworkCandidate=artworkRetry=revisionReviewId=null; artworkVersion=0;
    el("revision-panel").hidden=true;el("revision-status").textContent="";
    el("advertiser-revision-feedback").replaceChildren();el("advertiser-revision-feedback").hidden=true;
    artwork.hidden=artworkPanel.hidden=artworkReview.hidden=el("artwork-release").hidden=true; artwork.removeAttribute("src");
    el("reconciliation-id").value=restoredOrder?.reconciliationId||"";el("release-payment").checked=el("release-scope").checked=false;
    artworkFields.forEach(f=>{if(f.type==="checkbox") f.checked=false;else if(f.tagName==="SELECT") f.selectedIndex=0;else f.value="";});
    el("artwork-status").textContent="";
  }
  async function artworkAction(action) {
    if (busy || !artworkRun || !imageTarget || !manifest || !review.checked) return;
    const current=epoch;busy=true;sync();
    try {
      const csrf=await session();
      const payload={...manifest,...imageTarget,runId:artworkRun,action};
      if(action==="REVIEW"){
        if(!artworkCandidate || !artworkUrl) throw Error("Preview and attach the image first.");
        const gate=k=>el("artwork-"+k).checked?"PASS":"FAIL";
        const data={expectedVersion:artworkVersion,decision:el("artwork-decision").value,
          customization:gate("custom"),qualityParity:gate("quality"),originality:gate("original"),geographicAuthenticity:gate("geo"),
          criticalDefect:el("artwork-defect").checked,rationale:el("artwork-rationale").value.trim(),
          preserve:el("artwork-preserve").value.trim(),repair:el("artwork-repair").value.trim()};
        const fingerprint=JSON.stringify(data);
        if(!artworkRetry || artworkRetry.fingerprint!==fingerprint) artworkRetry={fingerprint,key:crypto.randomUUID()};
        Object.assign(payload,{candidateId:artworkCandidate,review:{...data,idempotencyKey:artworkRetry.key}});
      }
      if(action==="DELIVERY_STATUS"){
        if(!artworkCandidate || !uuid.test(el("reconciliation-id").value.trim()))throw Error("Select the exact reconciliation receipt.");
        Object.assign(payload,{candidateId:artworkCandidate,reconciliationId:el("reconciliation-id").value.trim()});
      }
      if(action==="RELEASE"){        if(!artworkCandidate || !artworkUrl || !uuid.test(el("reconciliation-id").value.trim()) || !el("release-payment").checked || !el("release-scope").checked)throw Error("Complete release checks.");
        Object.assign(payload,{candidateId:artworkCandidate,reconciliationId:el("reconciliation-id").value.trim(),currentPaymentVerified:true,scopeVerified:true});
      }
      const request=async body=>fetch("/api/internal/creative-image-review",{method:"POST",credentials:"same-origin",cache:"no-store",
        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});
      let response=await request(payload);
      let previewBlob=null;
      if(!response.ok) throw Error("Artwork review unavailable (HTTP "+response.status+").");
      if(action==="PREVIEW"){
        if(!response.headers.get("content-type")?.startsWith("image/png")) throw Error("Expected private PNG.");
        const blob=await response.blob();
        if(blob.size>16*1024*1024 || blob.size===0) throw Error("Invalid artwork size.");
        if(current!==epoch)return;
        if(artworkUrl) URL.revokeObjectURL(artworkUrl);
        clearPlacement();placementPanel.hidden=true;
        artworkUrl=null;artwork.hidden=true;artwork.removeAttribute("src");
        previewBlob=blob;
        response=await request({...payload,action:"STATUS"});
        if(!response.ok) throw Error("Candidate history unavailable.");
      }
      const result=await response.json();if(current!==epoch)return;
      if(result.runId!==artworkRun || !hex.test(result.imageSha256) || result.dispatchAuthorized!==false
        || (action==="RELEASE" ? result.release!=="ARTWORK_DOWNLOAD_AVAILABLE" || result.delivery!=="DOWNLOAD_NOT_CONFIRMED" || !uuid.test(result.releaseId)
          : action==="DELIVERY_STATUS" ? !((result.release==="HELD" && result.delivery==="NOT_SENT" && result.releaseId==null) || (result.release==="ARTWORK_DOWNLOAD_AVAILABLE" && result.delivery==="DOWNLOAD_NOT_CONFIRMED" && uuid.test(result.releaseId)))
          : result.release!=="HELD" || result.delivery!=="NOT_SENT") || !Number.isInteger(result.reviewVersion))
        throw Error("Unexpected artwork review receipt.");
      if(action==="DELIVERY_STATUS"){
        if(result.candidateId!==artworkCandidate||typeof result.downloadRequestRecorded!=="boolean"||typeof result.receiptAcknowledged!=="boolean"||
          (result.downloadRequestRecorded?result.release!=="ARTWORK_DOWNLOAD_AVAILABLE"||!Number.isFinite(Date.parse(result.downloadRequestedAt)):result.downloadRequestedAt!=null)||
          (result.receiptAcknowledged?!result.downloadRequestRecorded||!Number.isFinite(Date.parse(result.receiptAcknowledgedAt)):result.receiptAcknowledgedAt!=null))throw Error("Invalid delivery readback.");
        el("artwork-status").textContent=result.receiptAcknowledged?"Customer approval actor acknowledged receipt: "+new Date(result.receiptAcknowledgedAt).toLocaleString()+". Not independent proof of saved file."
          :result.downloadRequestRecorded?"Customer approval actor requested download; receipt not acknowledged."
          :result.release==="HELD"?"No matching artwork release recorded.":"Artwork released; no download request from the approving customer recorded.";
        if(result.release==="ARTWORK_DOWNLOAD_AVAILABLE"&&uuid.test(result.releaseId)){
          const record={schema:"alpha.staff.artwork-delivery-readback.v1",campaignId:manifest.campaignId,candidateId:result.candidateId,imageSha256:result.imageSha256,
            releaseId:result.releaseId,reconciliationId:payload.reconciliationId,downloadRequestRecorded:result.downloadRequestRecorded,downloadRequestedAt:result.downloadRequestedAt,
            receiptAcknowledged:result.receiptAcknowledged,receiptAcknowledgedAt:result.receiptAcknowledgedAt,
            independentDeliveryVerified:false,currentPaymentVerified:false,dispatchAuthorized:false,paymentAuthorized:false};
          const target=el("artwork-status");
          const button=document.createElement("button");button.type="button";button.textContent="Export operator delivery readback";
          button.addEventListener("click",()=>{
            if(current!==epoch||!button.isConnected||busy||!manifest||artworkCandidate!==record.candidateId||
                el("reconciliation-id").value.trim()!==record.reconciliationId)return;
            const url=URL.createObjectURL(new Blob([JSON.stringify(record,null,2)+"\n"],{type:"application/json"}));
            const link=document.createElement("a");link.href=url;link.download="alpha-delivery-readback-"+record.releaseId+".json";link.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
          });
          target.appendChild(document.createTextNode(" "));target.appendChild(button);
        }
        return;
      }
      if(action==="PREVIEW"){
        const digest=Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await previewBlob.arrayBuffer())),x=>x.toString(16).padStart(2,"0")).join("");
        if(digest!==result.imageSha256)throw Error("Artwork integrity verification failed.");
        if(current!==epoch)return;
        const url=URL.createObjectURL(previewBlob);
        try{
          artwork.src=url;await artwork.decode();
          if(current!==epoch){URL.revokeObjectURL(url);return;}
          artworkUrl=url;artwork.hidden=false;placementOptions();
        }catch{URL.revokeObjectURL(url);artwork.removeAttribute("src");artwork.hidden=true;throw Error("Artwork could not be displayed; review remains unavailable.");}
      }
      artworkCandidate=uuid.test(result.candidateId)?result.candidateId:null;artworkVersion=result.reviewVersion;
      const feedbackPanel=el("advertiser-revision-feedback");
      feedbackPanel.replaceChildren();feedbackPanel.hidden=true;
      if(result.advertiserRevisionRequest!=null){
        const feedback=result.advertiserRevisionRequest;
        if(!artworkCandidate || result.decision!=="PASS" || !uuid.test(feedback.decisionId)
            || feedback.reviewId!==result.reviewId || !Number.isInteger(feedback.version) || feedback.version<1
            || typeof feedback.rationale!=="string" || !feedback.rationale.trim() || feedback.rationale.length>2000
            || typeof feedback.recordedAt!=="string" || !Number.isFinite(Date.parse(feedback.recordedAt)))throw Error("Invalid current advertiser revision request.");
        const heading=document.createElement("h3");heading.textContent="Advertiser requested changes";
        const reference=document.createElement("p");reference.textContent="Decision "+feedback.decisionId+" · version "+feedback.version+" · "+new Date(feedback.recordedAt).toLocaleString();
        const notes=document.createElement("p");notes.textContent=feedback.rationale;notes.style.whiteSpace="pre-wrap";
        const explanation=document.createElement("p");explanation.textContent="Review this feedback against the exact private artwork. Copying it creates no review, revised recipe, paid request or release.";
        const use=document.createElement("button");use.type="button";use.textContent="Use feedback in human repair instructions";
        const candidateAtRead=artworkCandidate,reviewAtRead=artworkVersion,urlAtRead=artworkUrl;
        use.disabled=!urlAtRead;
        use.addEventListener("click",()=>{
          if(busy||current!==epoch||!feedbackPanel.contains(use)||!review.checked||artworkCandidate!==candidateAtRead||artworkVersion!==reviewAtRead||!urlAtRead||artworkUrl!==urlAtRead)return;
          const repair=el("artwork-repair");
          if(repair.value.trim()&&repair.value!==feedback.rationale&&!window.confirm("Replace the unsaved repair instructions with the recorded advertiser feedback?"))return;
          repair.value=feedback.rationale;el("artwork-decision").value="REVISE";
          el("artwork-status").textContent="Feedback copied into draft repair instructions. Review the artwork and record your own rationale and quality checks before saving.";
          sync();
        });
        feedbackPanel.append(heading,reference,notes,explanation,use);feedbackPanel.hidden=false;
      }
      revisionReviewId=result.decision==="REVISE" && uuid.test(result.reviewId)?result.reviewId:null;
      el("revision-panel").hidden=!revisionReviewId;
      artworkReview.hidden=el("artwork-release").hidden=!artworkCandidate;
      if(action==="RELEASE"){el("artwork-status").textContent="Private artwork download authorized. Receipt "+result.releaseId+". Customer download not confirmed.";return;}
      if(action==="REVIEW")artworkRetry=null;
      el("artwork-status").textContent=action==="REVIEW"?"Saved review: "+result.decision+" — release remains HELD."
        : (action==="PREVIEW" && typeof result.actualUsd==="number" ? "Verified provider cost: USD "+result.actualUsd+". " : "")+(artworkCandidate?"Candidate attached. Complete human quality review.":"Artwork loaded. Attach to candidate history.");
    }catch(e){if(current===epoch)el("artwork-status").textContent=e.message;}
    finally{busy=false;sync();}
  }
  el("artwork-preview").addEventListener("click",()=>artworkAction("PREVIEW"));
  el("artwork-attach").addEventListener("click",()=>artworkAction("ATTACH"));
  el("artwork-record").addEventListener("click",()=>artworkAction("REVIEW"));
  artworkFields.forEach(f=>f.addEventListener("input",sync));
  ["reconciliation-id","release-payment","release-scope"].forEach(id=>el(id).addEventListener("input",sync));
  el("delivery-readback").addEventListener("click",()=>{if(!el("delivery-readback").disabled)artworkAction("DELIVERY_STATUS");});
  el("release-artwork").addEventListener("click",()=>{if(!el("release-artwork").disabled)artworkAction("RELEASE");});
  imageReview.addEventListener("click",()=>imageAction("REVIEW"));
  imageReserve.addEventListener("click",()=>imageAction("RESERVE"));
  budgetApproval.addEventListener("change",sync);
  ["offer-scope","offer-terms","offer-approved","offer-tax"].forEach(id=>el(id).addEventListener("input",sync));
  el("offer-save").addEventListener("click",async()=>{
    if(el("offer-save").disabled)return;
    busy=true;sync();const current=epoch;
    try{
      const csrf=await session();
      const response=await fetch("/api/internal/creative-preparation/starter-offer",{method:"POST",credentials:"same-origin",cache:"no-store",
        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({...manifest,workspaceId:offerWorkspace,
          scope:el("offer-scope").value.trim(),terms:el("offer-terms").value.trim(),scopeAndTermsApproved:true,taxTreatmentApproved:true})});
      if(!response.ok)throw Error("Offer not accepted (HTTP "+response.status+"). Check terms and permissions.");
      const result=await response.json();if(current!==epoch)return;
      if(!uuid.test(result.offerId)||!hex.test(result.offerSha256)||result.campaignId!==manifest.campaignId||result.amountCents!==14900
          ||result.status!=="OFFERED"||result.paymentAuthorized!==false||result.release!=="HELD")throw Error("Invalid offer receipt.");
      el("offer-status").textContent="Private offer issued. Customer must accept. Reference: "+result.offerId;
      el("checkout-offer-id").value=result.offerId;
    }catch(e){if(current===epoch)el("offer-status").textContent=e.message;}finally{busy=false;sync();}
  });
  ["checkout-offer-id","checkout-merchant","checkout-clear"].forEach(id=>el(id).addEventListener("input",()=>{el("checkout-url").value="";sync();}));
  el("checkout-issue").addEventListener("click",async()=>{
    if(el("checkout-issue").disabled)return;
    const current=epoch,id=el("checkout-offer-id").value.trim(),campaign=manifest.campaignId;
    busy=true;sync();el("checkout-url").value="";
    try{
      const csrf=await session();
      const response=await fetch("/api/internal/creative-preparation/starter-checkout",{method:"POST",credentials:"same-origin",cache:"no-store",
        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({campaignId:campaign,offerId:id,
          merchantPriceAndTaxVerified:true,noPriorOrOpenPaymentVerified:true})});
      if(!response.ok)throw Error("Payment instructions unavailable (HTTP "+response.status+"). Check acceptance and original Stripe checkout before retrying.");
      const result=await response.json();if(current!==epoch)return;
      const url=new URL(result.paymentUrl);
      if(result.offerId!==id||result.campaignId!==campaign||result.amountCents!==14900||result.currency!=="usd"
          ||result.paymentInitiated!==false||result.fulfillmentAuthorized!==false||result.release!=="HELD"||!uuid.test(result.instructionsId||"")
          ||!((result.status==="INSTRUCTIONS_ISSUED"&&result.replay===false)||(result.status==="INSTRUCTIONS_RECOVERED"&&result.replay===true))
          ||url.protocol!=="https:"||url.hostname!=="buy.stripe.com"||url.pathname!=="/14A00j8fN6El79Q8Df0Jq00"
          ||url.searchParams.get("client_reference_id")!==id)throw Error("Invalid payment instructions receipt.");
      el("checkout-url").value=url.href;el("checkout-status").textContent=(result.replay?"Original instructions recovered. No additional issuance.":"Instructions recorded.")+" Send privately only to the accepted customer. No payment initiated.";
      el("checkout-merchant").checked=el("checkout-clear").checked=false;
    }catch(e){if(current===epoch)el("checkout-status").textContent=e.message;}finally{busy=false;sync();}
  });
  packageFiles.forEach(f=>f.addEventListener("change",()=>{el("package-delivered").checked=el("package-copy-approved").checked=false;sync();}));
  ["package-payment","package-delivered"].forEach(id=>el(id).addEventListener("change",sync));
  el("package-record").addEventListener("click",async()=>{
    if(el("package-record").disabled)return;
    const current=epoch,order=restoredOrder,campaign=manifest.campaignId,files=packageFiles.map(f=>f.files[0]);
    busy=true;sync();
    try{
      const sources=approvedPackageSources(order,packageIds,factoryPackageVideo),approvedCopySets=[];
      if(files.some((f,i)=>!sources[i]&&!draftCopy(i)?.trim()&&(!f||f.size<1||f.size>50*1024*1024))||files.reduce((n,f,i)=>n+(sources[i]?0:f?.size??0),0)>150*1024*1024)throw Error("Choose remaining nonempty files, up to 50 MB each and 150 MB total.");
      const outputs=[];
      for(let i=0;i<files.length;i++){
        if(sources[i]){outputs.push({id:packageIds[i],sha256:sources[i].sha256});continue;}
        const typed=draftCopy(i);
        if(typed?.trim()&&files[i])throw Error("Choose either reviewed text or a file for copy set "+(i-2)+", not both.");
        if(typed?.trim())approvedCopySets.push({outputId:packageIds[i],text:typed});
        const digest=await crypto.subtle.digest("SHA-256",typed?.trim()?new TextEncoder().encode(typed):await files[i].arrayBuffer());
        if(current!==epoch)return;
        outputs.push({id:packageIds[i],sha256:Array.from(new Uint8Array(digest),b=>b.toString(16).padStart(2,"0")).join("")});
      }
      if(new Set(outputs.map(x=>x.sha256)).size!==6)throw Error("Each output must be a distinct file.");
      const csrf=await session();if(current!==epoch||order!==restoredOrder)return;
      const response=await fetch("/api/internal/creative-preparation/starter-package-evidence",{method:"POST",credentials:"same-origin",cache:"no-store",
        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({campaignId:campaign,offerId:order.offerId,reconciliationId:order.reconciliationId,outputs,approvedCopySets,currentPaymentReviewed:true,actualHandoffReviewed:true,revisionId:order.packageRevision?.revisionId??null})});
      if(!response.ok)throw Error("Handoff evidence not recorded (HTTP "+response.status+"). Verify the existing order and payment records.");
      const result=await response.json();if(current!==epoch)return;
      const ev=result.packageEvidence;
      if(result.campaignId!==campaign||result.offerId!==order.offerId||!ev||!uuid.test(ev.evidenceId)||!hex.test(ev.manifestSha256)||ev.status!=="HANDOFF_REPORTED"||ev.outputsReported!==6||!Array.isArray(ev.outputs)||ev.outputs.length!==6||ev.outputs.some((o,i)=>o.id!==outputs[i].id||o.sha256!==outputs[i].sha256)||result.deliveryExecuted!==false||result.customerAcknowledged!==false||result.revenueRecognized!==false)throw Error("Unexpected handoff receipt.");
      if(!Array.isArray(result.copySources)||approvedCopySets.some(x=>!result.copySources.some(c=>c.outputId===x.outputId&&uuid.test(c.sourceId||"")&&c.sha256===outputs.find(o=>o.id===x.outputId)?.sha256)))throw Error("Unexpected reviewed copy source receipt.");
      restoredOrder={...order,copySources:result.copySources,packageEvidence:ev,packageRevisionDelivered:!!order.packageRevision};
      el("package-payment").checked=el("package-delivered").checked=el("package-copy-approved").checked=false;
      renderPaidPanel();el("package-status").textContent="Handoff evidence recorded: "+ev.evidenceId+" | Manifest SHA-256: "+ev.manifestSha256+". Store exact private copies next. Customer receipt remains separate.";
    }catch(e){if(current===epoch)el("package-status").textContent=e.message;}finally{busy=false;sync();}
  });
  el("package-copy-approved").addEventListener("change",sync);
  el("package-copy-store").addEventListener("click",async()=>{
    if(el("package-copy-store").disabled)return;
    const current=epoch,order=restoredOrder,ev=order.packageEvidence,campaign=manifest.campaignId,files=packageFiles.map(f=>f.files[0]);
    busy=true;sync();let stored=0;
    try{
      el("package-copy-status").textContent="Checking all six exact source references and remaining files before storage…";
      const checked=await preflightPrivatePackage(files,ev.outputs,()=>current===epoch&&order===restoredOrder,approvedPackageSources(order,packageIds,factoryPackageVideo));
      if(!checked)return;
      const csrf=await session();
      for(let i=0;i<checked.length;i++){
        if(current!==epoch||order!==restoredOrder)return;
        const {bytes,sha,sourceRunId,sourceCopyId,videoRunId,videoSourceOutputId,videoManifestSha256,videoPreparation}=checked[i];
        let binary="";if(!sourceRunId&&!sourceCopyId&&!videoRunId)for(let j=0;j<bytes.length;j+=8192)binary+=String.fromCharCode(...bytes.subarray(j,j+8192));
        if(current!==epoch||order!==restoredOrder)return;
        const response=await fetch("/api/internal/creative-preparation/starter-package-file",{method:"POST",credentials:"same-origin",cache:"no-store",
          headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({campaignId:campaign,offerId:order.offerId,evidenceId:ev.evidenceId,manifestSha256:ev.manifestSha256,outputId:packageIds[i],...(sourceRunId?{sourceRunId}:sourceCopyId?{sourceCopyId}:videoRunId?{videoRunId,videoSourceOutputId,videoManifestSha256,videoPreparation}:{contentBase64:btoa(binary)}),currentPaymentReviewed:true,privateCopyApproved:true})});
        if(!response.ok)throw Error("Private file "+(i+1)+" not stored (HTTP "+response.status+").");
        const result=await response.json();
        if(result.campaignId!==campaign||result.offerId!==order.offerId||result.evidenceId!==ev.evidenceId||result.outputId!==packageIds[i]||result.sha256!==sha||result.status!=="PRIVATE_COPY_STORED"||result.deliveryExecuted!==false)throw Error("Unexpected private copy receipt.");
        if(current!==epoch)return;
        stored++;el("package-copy-status").textContent=stored+"/6 exact private copies stored.";
      }
      el("package-copy-approved").checked=false;
      el("package-copy-status").textContent="6/6 private copies stored. Customer must independently download and acknowledge receipt.";
    }catch(e){if(current===epoch)el("package-copy-status").textContent=stored+"/6 confirmed in this attempt. "+e.message+" Retry only the same exact package.";}finally{busy=false;sync();}
  });
  [...closureFields,...closureChecks,el("closure-evidence"),closureCountry].forEach(x=>x.addEventListener("input",sync));
  closureCountry.addEventListener("change",()=>{el("closure-territory").checked=false;sync();});
  el("closure-record").addEventListener("click",async()=>{
    if(el("closure-record").disabled)return;
    const current=epoch,order=restoredOrder,campaign=manifest.campaignId,amounts=closureFields.map(closureCents);
    const costs=Object.fromEntries(["acquisitionCents","laborCents","creativeCents","thirdPartyCents","otherCents","processorFeeCents","refundCents"].map((k,i)=>[k,amounts[i]]));
    const evidenceReference=el("closure-evidence").value.trim(),countryCode=closureCountry.value;
    busy=true;sync();
    try{
      const csrf=await session();if(current!==epoch||order!==restoredOrder)return;
      const response=await fetch("/api/internal/creative-preparation/starter-order-closure",{method:"POST",credentials:"same-origin",cache:"no-store",
        headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({campaignId:campaign,offerId:order.offerId,reconciliationId:order.reconciliationId,approvalId:order.packageApproval.approvalId,costs,evidenceReference,countryCode,territoryVerified:true,allActualCostsReviewed:true,currentPaymentReviewed:true,noOpenDisputeOrRefundRequest:true})});
      if(!response.ok)throw Error("Closure not recorded (HTTP "+response.status+"). Check actual financial evidence.");
      const result=await response.json();if(current!==epoch)return;const c=result.closure;
      if(result.campaignId!==campaign||result.offerId!==order.offerId||!c||!uuid.test(c.closureId)||c.grossCents!==14900||c.contributionCents!==14900-amounts.reduce((a,b)=>a+b,0)||c.currency!=="USD"||c.status!=="CLOSURE_REPORTED_NOT_LEDGER_POSTED"||c.countryCode!==countryCode||result.revenueRecognized!==false||result.ledgerPosted!==false)throw Error("Unexpected closure receipt.");
      restoredOrder={...order,packageClosure:c};clearClosure();
      el("closure-status").textContent="Closure recorded: "+c.closureId+" | Reported contribution USD "+(c.contributionCents/100).toFixed(2)+". Not ledger posted.";
    }catch(e){if(current===epoch)el("closure-status").textContent=e.message;}finally{busy=false;sync();}
  });

  // Independent commercial proposal desk. Existing staff session and server-side
  // scope/quote validation remain authoritative; no arbitrary quote IDs.
  if(el("commercial-matches-panel")){
    const load=el("commercial-matches-load"),match=el("commercial-match"),quote=el("commercial-quote"),
      model=el("commercial-model"),scope=el("commercial-scope"),evidence=el("commercial-evidence"),
      reviewed=el("commercial-scope-reviewed"),affiliate=el("commercial-affiliate"),affiliateEvidence=el("commercial-affiliate-evidence"),
      affiliateReviewed=el("commercial-affiliate-reviewed"),submitDraft=el("commercial-proposal-prepare"),
      notice=el("commercial-matches-status"),result=el("commercial-proposal-status"),models=el("commercial-models");
    const savedWorkspace=el("commercial-drafts-workspace"),savedLoad=el("commercial-drafts-load"),
      savedStatus=el("commercial-drafts-status"),savedList=el("commercial-drafts-list");
    let savedVersion=0;
    const clearSaved=()=>{savedVersion++;savedList.replaceChildren();savedStatus.textContent="";savedLoad.disabled=false;};
    savedWorkspace.addEventListener("input",clearSaved);
    savedLoad.addEventListener("click",async()=>{
      const id=savedWorkspace.value.trim(),token=++savedVersion;
      savedList.replaceChildren();
      if(!uuid.test(id)){savedStatus.textContent="Enter an existing workspace ID.";return;}
      savedLoad.disabled=true;savedStatus.textContent="Reading recorded private proposals…";
      try{
        await session();const response=await get("/api/internal/commercial-proposal/drafts?workspaceId="+encodeURIComponent(id)+"&limit=50");
        if(!response.ok)throw Error("Saved proposals unavailable (HTTP "+response.status+").");
        const data=await response.json();
        if(token!==savedVersion||savedWorkspace.value.trim()!==id)return;
        if(data.workspaceId!==id||data.scope!=="HISTORICAL_PRIVATE_DRAFTS"||data.status!=="DRAFT_HELD"
          ||data.delivery!=="NOT_SENT"||data.currentEligibilityVerified!==false||data.agreementEstablished!==false
          ||data.paymentAuthorized!==false||data.revenueRecognized!==false||!Array.isArray(data.items)||data.items.length>50
          ||data.recordsReturned!==data.items.length||!Number.isInteger(data.rejectedRecords)||data.rejectedRecords<0||typeof data.hasMore!=="boolean")throw Error("Unexpected saved proposal readback.");
        const allowed=["SPONSORED_PARTNERSHIP","HYBRID_PARTNERSHIP","AFFILIATE_PARTNERSHIP","LEAD_GENERATION_PARTNERSHIP","FLEET_PARTNERSHIP"];
        for(const item of data.items){
          if(!uuid.test(item.proposalId||"")||!hex.test(item.proposalSha256||"")||item.workspaceId!==id||item.proposal?.basis?.workspaceId!==id||!allowed.includes(item.proposal?.model)||!hex.test(item.proposal?.evidenceSha256||""))throw Error("Unexpected proposal identity.");
        }
        for(const item of data.items){
          const card=document.createElement("details"),heading=document.createElement("summary"),body=document.createElement("pre");
          heading.textContent=item.proposal.model+" | "+item.proposalId+" | "+item.recordedAt;
          body.textContent=JSON.stringify(item.proposal,null,2);body.style.whiteSpace="pre-wrap";body.style.overflowWrap="anywhere";
          card.append(heading,body);savedList.appendChild(card);
          // Matched placement: issue one advertiser-facing offer from this exact draft. The server re-checks the whole
          // basis (match, review, quote approval, inventory); no payment link, payment, reservation or delivery.
          if(["SPONSORED_PARTNERSHIP","HYBRID_PARTNERSHIP"].includes(item.proposal.model)&&hex.test(item.proposalSha256||"")){
            const label=document.createElement("label"),box=document.createElement("input"),issue=document.createElement("button"),out=document.createElement("p");
            box.type="checkbox";label.append(box,document.createTextNode(" I reviewed these exact terms for the advertiser offer."));
            issue.type="button";issue.textContent="Issue offer to advertiser";issue.disabled=true;out.setAttribute("role","status");
            box.addEventListener("change",()=>{issue.disabled=!box.checked;});
            issue.addEventListener("click",async()=>{
              if(!box.checked||token!==savedVersion)return;issue.disabled=true;out.textContent="Issuing offer after re-checking the current basis…";
              try{
                const csrf=await session();
                const r=await fetch("/api/internal/commercial-proposal/offer",{method:"POST",credentials:"same-origin",cache:"no-store",
                  headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify({proposalId:item.proposalId,proposalSha256:item.proposalSha256,exactTermsReviewed:true})});
                if(token!==savedVersion)return;
                if(r.status===409)throw Error("Basis no longer current (match, review, quote or inventory changed); no offer issued.");
                if(!r.ok)throw Error("Offer unavailable (HTTP "+r.status+").");
                const d=await r.json();
                if(!uuid.test(d.offerId||"")||d.state!=="OFFERED"||d.inventory!=="NOT_RESERVED"||d.customerNotified!==false)throw Error("Unexpected offer response.");
                out.textContent="Offer "+d.offerId+(d.replay?" (already issued)":"")+" is visible in the advertiser dashboard. No payment, reservation or notification was made.";
              }catch(e){if(token===savedVersion){out.textContent=e.message;issue.disabled=!box.checked;}}
            });
            card.append(label,issue,out);
          }
        }
        savedStatus.textContent=data.items.length+" historical private drafts; "+data.rejectedRecords+" rejected records in bounded result."+(data.hasMore?" More records exist.":"")+" Revalidate current terms before any subsequent action.";
      }catch(e){if(token===savedVersion){savedList.replaceChildren();savedStatus.textContent=e.message;}}
      finally{if(token===savedVersion)savedLoad.disabled=false;}
    });
    const lead=el("commercial-lead"),leadReviewed=el("commercial-lead-reviewed"),leadFields={
      payableLeadDefinition:el("commercial-lead-definition"),rate:el("commercial-lead-rate"),currency:el("commercial-lead-currency"),
      attributionTerms:el("commercial-lead-attribution"),collectionMethod:el("commercial-lead-method"),
      definitionEvidenceSha256:el("commercial-lead-definition-evidence"),rateAttributionEvidenceSha256:el("commercial-lead-rate-evidence"),
      collectionPermissionEvidenceSha256:el("commercial-lead-permission-evidence")};
    const leadTerms=()=>Object.fromEntries(Object.entries(leadFields).map(([key,field])=>[key,key==="rate"?Number(field.value):field.value.trim()]));
    const validLead=t=>Number.isFinite(t.rate)&&t.rate>0&&/^[A-Z]{3}$/.test(t.currency)
      &&[t.payableLeadDefinition,t.attributionTerms,t.collectionMethod].every(v=>v.length>0&&v.length<=500&&!/[\x00-\x1f\x7f]/.test(v))
      &&[t.definitionEvidenceSha256,t.rateAttributionEvidenceSha256,t.collectionPermissionEvidenceSha256].every(v=>hex.test(v));
    const fleet=el("commercial-fleet"),fleetQuote=el("commercial-fleet-quote"),fleetEvidence=el("commercial-fleet-evidence"),fleetReviewed=el("commercial-fleet-reviewed");
    const ratesLoad=el("fleet-rates-load"),ratesList=el("fleet-rate-candidates"),ratesTotal=el("fleet-rate-total"),
      quotePlan=el("fleet-quote-plan"),quoteReviewed=el("fleet-quote-reviewed"),quoteCreate=el("fleet-quote-create"),quoteResult=el("fleet-quote-result");
    const reviewLoad=el("fleet-review-load"),reviewQuote=el("fleet-review-quote"),reviewDetails=el("fleet-review-details"),
      reviewDecision=el("fleet-review-decision"),reviewReason=el("fleet-review-reason"),reviewConfirm=el("fleet-review-confirm"),
      reviewSubmit=el("fleet-review-submit"),reviewResult=el("fleet-review-result");
    let entries=[],selected=null,options=[],fleetOptions=[],workspace=null,version=0,pending=false,rates=[],reviewQuotes=[];
    const resetQuoteReview=()=>{reviewQuotes=[];reviewQuote.replaceChildren();reviewDetails.replaceChildren();reviewDecision.value="";reviewReason.value="";reviewConfirm.checked=false;reviewResult.textContent="";};
    const syncQuoteReview=()=>{
      const active=model.value==="FLEET_PARTNERSHIP"&&selected?.currentApproval&&uuid.test(workspace||"");
      reviewLoad.disabled=pending||!active;reviewQuote.disabled=pending||!active||!reviewQuotes.length;
      reviewSubmit.disabled=pending||!active||!reviewQuotes.some(q=>q.quoteVersionId===reviewQuote.value)
        ||!["APPROVED","REJECTED"].includes(reviewDecision.value)||!reviewReason.value.trim()||reviewReason.value.length>1000||!reviewConfirm.checked;
    };
    const selectedRates=()=>rates.filter(r=>r.control.checked);
    const validRates=rs=>rs.length>=2&&rs.length<=10&&rs.some(r=>r.matchId===selected?.matchId)
      &&new Set(rs.map(r=>r.creatorId)).size===rs.length&&new Set(rs.map(r=>r.inventorySlotId)).size===rs.length
      &&new Set(rs.map(r=>r.currency)).size===1&&Number.isSafeInteger(rs.reduce((sum,r)=>sum+r.cents,0));
    const resetRates=()=>{rates=[];ratesList.replaceChildren();ratesTotal.textContent="";quotePlan.value="";quoteReviewed.checked=false;quoteResult.textContent="";};
    const syncRates=()=>{
      const rs=selectedRates(),active=model.value==="FLEET_PARTNERSHIP"&&selected?.currentApproval&&uuid.test(workspace||"");
      ratesLoad.disabled=pending||!active;rates.forEach(r=>r.control.disabled=pending||!active);
      quoteCreate.disabled=pending||!active||!validRates(rs)||!quoteReviewed.checked||!hex.test(quotePlan.value.trim());
      ratesTotal.textContent=rs.length?rs.length+" selected placements"+(validRates(rs)?" | "+rs[0].currency+" "+(rs.reduce((sum,r)=>sum+r.cents,0)/100).toFixed(2):" — select 2–10 distinct creators and slots in one currency, including the selected match."):"";
    };
    const resetReview=()=>{reviewed.checked=false;affiliateReviewed.checked=false;leadReviewed.checked=false;fleetReviewed.checked=false;result.textContent="";};
    const opt=(select,value,label)=>{const o=document.createElement("option");o.value=value;o.textContent=label;select.appendChild(o);};
    const clearSelection=()=>{resetQuoteReview();resetRates();selected=null;options=[];fleetOptions=[];workspace=null;quote.replaceChildren();fleetQuote.replaceChildren();fleetEvidence.value="";models.replaceChildren();scope.value=evidence.value=affiliateEvidence.value="";Object.values(leadFields).forEach(f=>f.value="");resetReview();};
    const syncDesk=()=>{
      const affiliateModel=model.value==="AFFILIATE_PARTNERSHIP",hybrid=model.value==="HYBRID_PARTNERSHIP",needsAffiliate=affiliateModel||hybrid,leadModel=model.value==="LEAD_GENERATION_PARTNERSHIP",fleetModel=model.value==="FLEET_PARTNERSHIP";
      affiliate.hidden=!needsAffiliate;lead.hidden=!leadModel;fleet.hidden=!fleetModel;
      load.disabled=pending;match.disabled=pending||!entries.length;quote.disabled=pending||!options.length||affiliateModel||leadModel||fleetModel;
      fleetQuote.disabled=pending||!fleetOptions.length||!fleetModel;
      syncRates();syncQuoteReview();
      submitDraft.disabled=pending||!selected?.currentApproval||!uuid.test(workspace||"")||(!affiliateModel&&!leadModel&&!fleetModel&&!options.some(q=>q.quoteId===quote.value))
        ||(fleetModel&&(!fleetOptions.some(q=>q.quoteId===fleetQuote.value)||!fleetReviewed.checked||!hex.test(fleetEvidence.value.trim())))
        ||!scope.value.trim()||scope.value.length>500||!hex.test(evidence.value.trim())||!reviewed.checked
        ||(leadModel&&(!leadReviewed.checked||!validLead(leadTerms())))
        ||(needsAffiliate&&(!affiliateReviewed.checked||!hex.test(affiliateEvidence.value.trim())
          ||selected.affiliateTerms?.commissionType!=="PERCENTAGE"||!(selected.affiliateTerms?.commissionPercentage>0)
          ||selected.affiliateTerms?.programAccessRecorded!==true||selected.affiliateTerms?.networkAccessRecorded!==true||(selected.affiliateTerms?.affiliateFixedFee??0)!==0));
    };
    const read=async(path)=>{await session();const response=await get(path);if(!response.ok)throw Error("Commercial opportunity readback unavailable (HTTP "+response.status+").");
      const data=await response.json();if(data.scope!=="EXISTING_VERIFIED_MATCHES_ONLY"||!Array.isArray(data.items)||data.items.length>100
        ||data.paymentAuthorized!==false||data.revenueRecognized!==false||data.agreementEstablished!==false)throw Error("Unexpected opportunity readback.");return data;};
    load.addEventListener("click",async()=>{
      const token=++version;pending=true;entries=[];match.replaceChildren();clearSelection();syncDesk();notice.textContent="Reading existing verified records…";
      try{const data=await read("/api/internal/commercial-opportunities?limit=100");if(token!==version)return;
        entries=data.items.filter(x=>uuid.test(x.matchId||"")&&uuid.test(x.creatorId||"")&&uuid.test(x.opportunityId||""));
        opt(match,"","Select a match");entries.forEach(x=>opt(match,x.matchId,(x.advertiserName||x.opportunityId)+" — "+(x.creatorName||x.creatorId)+" | "+(x.market||"market unknown")+" | "+x.status));
        notice.textContent=entries.length+" verified match records returned; "+new Set(entries.map(x=>x.creatorId)).size+" distinct creators and "+new Set(entries.map(x=>x.opportunityId)).size+" opportunities in this bounded result. Not a count of agreements or revenue.";
      }catch(e){if(token===version)notice.textContent=e.message;}finally{if(token===version){pending=false;syncDesk();}}
    });
    match.addEventListener("change",async()=>{
      const id=match.value,token=++version;clearSelection();pending=true;syncDesk();
      try{if(!entries.some(x=>x.matchId===id))return;
        const data=await read("/api/internal/commercial-opportunities?limit=1&matchId="+encodeURIComponent(id));
        if(token!==version)return;const item=data.items[0];if(data.items.length!==1||item.matchId!==id)throw Error("Match changed; reload.");
        selected=item;workspace=data.workspaceId;if(uuid.test(workspace||"")){clearSaved();savedWorkspace.value=workspace;};
        for(const m of Array.isArray(item.models)?item.models:[]){const line=document.createElement("p");line.textContent=m.type+" — "+m.status+": "+(Array.isArray(m.missingEvidence)?m.missingEvidence.join(", "):"");models.appendChild(line);}
        const affiliateSummary=document.createElement("p"),terms=item.affiliateTerms||{};
        affiliateSummary.textContent="Affiliate terms: "+(terms.commissionType||"not recorded")+" "+(terms.commissionPercentage??"")+"%; program access "+(terms.programAccessRecorded?"approved":"missing")+"; network access "+(terms.networkAccessRecorded?"approved":"missing")+". Fixed fee currency: "+(terms.fixedFeeCurrency||"not verified")+".";
        models.appendChild(affiliateSummary);
        options=Array.isArray(data.quoteOptions)?data.quoteOptions.filter(q=>uuid.test(q.quoteId||"")&&uuid.test(q.quoteVersionId||"")&&Number.isFinite(q.amount)&&q.amount>0&&/^[A-Z]{3}$/.test(q.currency||"")):[];
        opt(quote,"","Select current quote");for(const q of options)opt(quote,q.quoteId,q.currency+" "+q.amount+" | "+q.quoteVersionId);
        fleetOptions=Array.isArray(data.fleetQuoteOptions)?data.fleetQuoteOptions.filter(q=>uuid.test(q.quoteId||"")&&uuid.test(q.quoteVersionId||"")&&Number.isFinite(q.amount)&&q.amount>0&&/^[A-Z]{3}$/.test(q.currency||"")&&Number.isInteger(q.placementCount)&&q.placementCount>=2&&q.placementCount<=10):[];
        opt(fleetQuote,"","Select approved package quote");for(const q of fleetOptions)opt(fleetQuote,q.quoteId,q.currency+" "+q.amount+" | "+q.placementCount+" placements | "+q.quoteVersionId);
        notice.textContent=options.length+" individual and "+fleetOptions.length+" package quote candidates. Final eligibility is checked on preparation.";
      }catch(e){if(token===version)notice.textContent=e.message;}finally{if(token===version){pending=false;syncDesk();}}
    });
    reviewLoad.addEventListener("click",async()=>{
      if(reviewLoad.disabled)return;const token=version;resetQuoteReview();pending=true;syncDesk();
      try{await session();const r=await get("/api/internal/commercial-fleet-quote/review?opportunityId="+encodeURIComponent(selected.opportunityId)+"&workspaceId="+encodeURIComponent(workspace));
        if(!r.ok)throw Error("Economics review unavailable (HTTP "+r.status+"). Authorized reviewer access required.");
        const data=await r.json();if(token!==version)return;
        if(data.scope!=="FLEET_QUOTE_DRAFTS_ONLY"||data.opportunityId!==selected.opportunityId||data.workspaceId!==workspace
          ||data.inventoryReserved!==false||data.paymentAuthorized!==false||!Array.isArray(data.items)||data.items.length>20)throw Error("Unexpected review readback.");
        reviewQuotes=data.items.filter(q=>uuid.test(q.quoteId||"")&&uuid.test(q.quoteVersionId||"")&&/^[A-Z]{3}$/.test(q.currency||"")&&Number.isFinite(q.amount)&&q.amount>0
          &&typeof q.plan==="string"&&Array.isArray(q.placements)&&q.placements.length>=2&&q.placements.length<=10
          &&q.placements.every(p=>[p.recommendationId,p.creatorId,p.inventorySlotId].every(v=>uuid.test(v||""))&&Number.isFinite(p.amount)&&p.amount>0));
        opt(reviewQuote,"","Select exact draft version");reviewQuotes.forEach(q=>opt(reviewQuote,q.quoteVersionId,q.currency+" "+q.amount+" | "+q.placements.length+" placements | "+q.quoteVersionId));
        reviewResult.textContent=reviewQuotes.length+" Fleet draft quotes available for review.";
      }catch(e){if(token===version)reviewResult.textContent=e.message;}finally{if(token===version){pending=false;syncDesk();}}
    });
    reviewQuote.addEventListener("change",()=>{
      reviewDetails.replaceChildren();reviewConfirm.checked=false;reviewDecision.value="";reviewReason.value="";reviewResult.textContent="";
      const q=reviewQuotes.find(x=>x.quoteVersionId===reviewQuote.value);
      if(q){for(const value of [q.plan,...q.placements.map(p=>(p.creatorName||p.creatorId)+" | "+q.currency+" "+p.amount+" | "+p.inventorySlotId)]){
        const line=document.createElement("p");line.textContent=value;reviewDetails.appendChild(line);}}
      syncQuoteReview();
    });
    [reviewDecision,reviewReason].forEach(f=>f.addEventListener("input",()=>{reviewConfirm.checked=false;syncQuoteReview();}));
    reviewConfirm.addEventListener("change",syncQuoteReview);
    reviewSubmit.addEventListener("click",async()=>{
      if(reviewSubmit.disabled)return;const token=version,q=reviewQuotes.find(x=>x.quoteVersionId===reviewQuote.value);
      const body={opportunityId:selected.opportunityId,workspaceId:workspace,quoteId:q.quoteId,quoteVersionId:q.quoteVersionId,
        decision:reviewDecision.value,rationale:reviewReason.value.trim(),termsReviewed:true};
      pending=true;syncDesk();
      try{const csrf=await session();if(token!==version)return;
        const r=await fetch("/api/internal/commercial-fleet-quote/review",{method:"POST",credentials:"same-origin",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});
        if(!r.ok)throw Error("Economics decision not recorded (HTTP "+r.status+").");
        const data=await r.json();if(token!==version)return;
        if(data.quoteId!==q.quoteId||data.quoteVersionId!==q.quoteVersionId||!uuid.test(data.decisionId||"")||data.status!==body.decision
          ||data.currency!==q.currency||data.amount!==q.amount||data.inventoryReserved!==false||data.paymentAuthorized!==false||data.revenueRecognized!==false)throw Error("Unexpected decision receipt.");
        resetQuoteReview();reviewResult.textContent="Economics decision "+data.status+" recorded for "+q.quoteVersionId+". Reload the match to see approved package choices.";
      }catch(e){if(token===version)reviewResult.textContent=e.message;}finally{if(token===version){pending=false;syncDesk();}}
    });
    ratesLoad.addEventListener("click",async()=>{
      if(ratesLoad.disabled)return;const token=version;resetRates();pending=true;syncDesk();
      try{await session();const r=await get("/api/internal/commercial-fleet-quote?opportunityId="+encodeURIComponent(selected.opportunityId)+"&workspaceId="+encodeURIComponent(workspace));
        if(!r.ok)throw Error("Creator rates unavailable (HTTP "+r.status+").");
        const data=await r.json();if(token!==version)return;
        if(data.scope!=="EXISTING_RATE_CANDIDATES_ONLY"||data.opportunityId!==selected.opportunityId||data.workspaceId!==workspace
          ||data.approvalGranted!==false||data.inventoryReserved!==false||!Array.isArray(data.items)||data.items.length>50)throw Error("Unexpected rate candidate response.");
        rates=data.items.filter(r=>[r.recommendationId,r.matchId,r.creatorId,r.inventorySlotId].every(v=>uuid.test(v||""))
          &&/^[A-Z]{3}$/.test(r.currency||"")&&Number.isFinite(r.amount)&&r.amount>0
          &&Number.isSafeInteger(Math.round(r.amount*100))&&Math.abs(r.amount*100-Math.round(r.amount*100))<0.000001)
          .map(r=>({...r,cents:Math.round(r.amount*100),control:document.createElement("input")}));
        for(const r of rates){const label=document.createElement("label");r.control.type="checkbox";
          label.append(r.control,document.createTextNode(" "+(r.creatorName||r.creatorId)+" | "+r.currency+" "+(r.cents/100).toFixed(2)+" | "+r.inventorySlotId));
          ratesList.append(label,document.createElement("br"));
          r.control.addEventListener("change",()=>{quoteReviewed.checked=false;quoteResult.textContent="";syncRates();});}
        quoteResult.textContent=rates.length+" existing rate candidates. Eligibility is checked when creating the draft.";
      }catch(e){if(token===version)quoteResult.textContent=e.message;}finally{if(token===version){pending=false;syncDesk();}}
    });
    quotePlan.addEventListener("input",()=>{quoteReviewed.checked=false;quoteResult.textContent="";syncRates();});
    quoteReviewed.addEventListener("change",syncRates);
    quoteCreate.addEventListener("click",async()=>{
      if(quoteCreate.disabled)return;const token=version,rs=selectedRates(),currency=rs[0].currency,cents=rs.reduce((sum,r)=>sum+r.cents,0);
      const body={opportunityId:selected.opportunityId,workspaceId:workspace,recommendationIds:rs.map(r=>r.recommendationId),
        planEvidenceSha256:quotePlan.value.trim(),planReviewed:true};
      pending=true;syncDesk();
      try{const csrf=await session();if(token!==version)return;
        const r=await fetch("/api/internal/commercial-fleet-quote",{method:"POST",credentials:"same-origin",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});
        if(!r.ok)throw Error("Quote draft not recorded (HTTP "+r.status+"). Review current rates and match approvals.");
        const data=await r.json();if(token!==version)return;
        if(!uuid.test(data.quoteId||"")||!uuid.test(data.quoteVersionId||"")||data.currency!==currency||data.amount!==cents/100
          ||data.placementCount!==rs.length||data.approvalGranted!==false||data.inventoryReserved!==false||data.paymentAuthorized!==false||data.revenueRecognized!==false
          ||typeof data.replay!=="boolean"||(!data.replay&&data.status!=="DRAFT"))throw Error("Unexpected quote receipt; review recorded evidence.");
        quoteReviewed.checked=false;quoteResult.textContent="Quote "+data.quoteId+" | version "+data.quoteVersionId+" | "+data.status+
          ". No approval or booking was made here. Use the existing Economics approval workflow and reload the match.";
      }catch(e){if(token===version)quoteResult.textContent=e.message;}finally{if(token===version){pending=false;syncDesk();}}
    });
    [quote,model,scope,evidence,affiliateEvidence,fleetQuote,fleetEvidence,...Object.values(leadFields)].forEach(x=>x.addEventListener("input",()=>{resetReview();syncDesk();}));
    [reviewed,affiliateReviewed,leadReviewed,fleetReviewed].forEach(x=>x.addEventListener("change",syncDesk));
    submitDraft.addEventListener("click",async()=>{
      if(submitDraft.disabled)return;const token=version,chosen=options.find(q=>q.quoteId===quote.value),affiliateModel=model.value==="AFFILIATE_PARTNERSHIP",hybrid=model.value==="HYBRID_PARTNERSHIP",leadModel=model.value==="LEAD_GENERATION_PARTNERSHIP",fleetModel=model.value==="FLEET_PARTNERSHIP",packageQuote=fleetOptions.find(q=>q.quoteId===fleetQuote.value);
      const body=fleetModel?{matchId:selected.matchId,workspaceId:workspace,quoteId:packageQuote.quoteId,quoteVersionId:packageQuote.quoteVersionId,scope:scope.value.trim(),evidenceSha256:evidence.value.trim(),planEvidenceSha256:fleetEvidence.value.trim(),planReviewed:true}:leadModel?{matchId:selected.matchId,workspaceId:workspace,scope:scope.value.trim(),evidenceSha256:evidence.value.trim(),terms:leadTerms(),termsReviewed:true}:affiliateModel
        ?{matchId:selected.matchId,workspaceId:workspace,scope:scope.value.trim(),evidenceSha256:evidence.value.trim(),
          affiliateTermsEvidenceSha256:affiliateEvidence.value.trim(),affiliateTermsReviewed:true}
        :{matchId:selected.matchId,workspaceId:workspace,quoteId:chosen.quoteId,model:model.value,scope:scope.value.trim(),
          evidenceSha256:evidence.value.trim(),commercialScopeReviewed:true,...(hybrid?{affiliateEvidenceSha256:affiliateEvidence.value.trim(),affiliateTermsReviewed:true}:{})};
      pending=true;syncDesk();try{const csrf=await session();if(token!==version)return;
        const endpoint=fleetModel?"/api/internal/commercial-proposal/fleet":leadModel?"/api/internal/commercial-proposal/lead-generation":affiliateModel?"/api/internal/commercial-proposal/affiliate":"/api/internal/commercial-proposal";
        const r=await fetch(endpoint,{method:"POST",credentials:"same-origin",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-TOKEN":csrf},body:JSON.stringify(body)});
        if(!r.ok)throw Error("Proposal not recorded (HTTP "+r.status+"). Reload current match and verify its approved terms.");
        const data=await r.json();if(token!==version)return;
        const commonInvalid=!uuid.test(data.proposalId||"")||data.status!=="DRAFT_HELD"||data.delivery!=="NOT_SENT"||data.paymentAuthorized!==false
          ||data.agreementEstablished!==false||data.revenueRecognized!==false||(!fleetModel&&data.proposal?.basis?.matchId!==body.matchId)
          ||data.proposal?.basis?.workspaceId!==body.workspaceId;
        const placements=data.proposal?.basis?.placements;
        const modelInvalid=fleetModel
          ?data.proposal?.model!=="FLEET_PARTNERSHIP"||data.inventoryReserved!==false||data.proposal?.basis?.opportunityId!==selected.opportunityId
            ||data.proposal?.basis?.quoteId!==body.quoteId||data.proposal?.basis?.quoteVersionId!==body.quoteVersionId
            ||data.proposal?.basis?.packageAmount!==packageQuote.amount||data.proposal?.basis?.currency!==packageQuote.currency
            ||data.proposal?.planEvidenceSha256!==body.planEvidenceSha256||data.proposal?.evidenceSha256!==body.evidenceSha256||data.proposal?.scope!==body.scope
            ||!Array.isArray(placements)||placements.length!==packageQuote.placementCount||!placements.some(p=>p.matchId===body.matchId&&p.creatorId===selected.creatorId)
            ||placements.some(p=>!uuid.test(p.creatorId||"")||!uuid.test(p.matchId||"")||!uuid.test(p.inventorySlotId||"")||!Number.isFinite(p.amount)||p.amount<=0)
            ||new Set(placements.map(p=>p.creatorId)).size!==placements.length||new Set(placements.map(p=>p.inventorySlotId)).size!==placements.length
          :leadModel
          ?data.proposal?.model!=="LEAD_GENERATION_PARTNERSHIP"||data.leadCollectionAuthorized!==false||data.payableLeadRecorded!==false||data.trackingEnabled!==false
            ||data.proposal?.scope!==body.scope||data.proposal?.evidenceSha256!==body.evidenceSha256
            ||Object.entries(body.terms).some(([key,value])=>data.proposal?.terms?.[key]!==value)
          :affiliateModel
          ?data.proposal?.model!=="AFFILIATE_PARTNERSHIP"||data.proposal?.basis?.commissionType!=="PERCENTAGE"
            ||data.proposal?.basis?.commissionPercentage!==selected.affiliateTerms?.commissionPercentage
            ||!Array.isArray(data.proposal?.basis?.programAccessIds)||!data.proposal.basis.programAccessIds.length
            ||!Array.isArray(data.proposal?.basis?.networkAccessIds)||!data.proposal.basis.networkAccessIds.length
          :data.proposal?.basis?.quoteId!==body.quoteId||data.proposal?.basis?.quoteVersionId!==chosen.quoteVersionId
            ||data.proposal?.model!==body.model||data.proposal?.basis?.fixedAdvertisingFee!==chosen.amount
            ||data.proposal?.basis?.currency!==chosen.currency;
        if(commonInvalid||modelInvalid)throw Error("Unexpected or changed proposal receipt; review recorded evidence.");
        resetReview();result.textContent="Private draft "+data.proposalId+" recorded. No proposal sent, no payment or agreement established.";
      }catch(e){if(token===version)result.textContent=e.message;}finally{if(token===version){pending=false;syncDesk();}}
    });
    window.addEventListener("pagehide",()=>{version++;entries=[];clearSelection();match.replaceChildren();pending=false;syncDesk();});
    syncDesk();
  }

  review.addEventListener("change",sync); fields.forEach(f=>f.addEventListener("input",sync));
  prepare.addEventListener("click",()=>submit("workspace")); save.addEventListener("click",()=>submit("recipe"));
  el("revision-save").addEventListener("click",()=>submit("revision"));
  brandInputs.forEach(f=>f.addEventListener("input",()=>{approval.checked=false;sync();}));
  approval.addEventListener("change",sync);
  draftButton.addEventListener("click",()=>submit("SAVE_DRAFT")); confirmButton.addEventListener("click",()=>submit("CONFIRM_DRAFT"));
  window.addEventListener("pagehide",()=>{epoch++; reset(); file.value=""; queuedCampaigns=[];queueSelect.replaceChildren();panel.hidden=true;});
  reset();
  session().then(()=>{panel.hidden=false;status.textContent="Authorized staff access confirmed.";return readQueue();}).catch(e=>{status.textContent=e.message;});
})();
