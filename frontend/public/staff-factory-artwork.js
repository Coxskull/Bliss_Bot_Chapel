(() => {
  "use strict";
  const el = id => document.getElementById(id);
  const panel = el("panel"), query = el("factory-library-query"), results = el("factory-library-results");
  const search = el("factory-library-search"), next = el("factory-library-next"), status = el("factory-library-status");
  const preview = el("factory-library-preview"), image = el("factory-library-image"), download = el("factory-library-download");
  const caption = el("factory-library-caption"), receiptLink = el("factory-library-receipt");
  const uuid = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/;
  const hex = /^[a-f0-9]{64}$/;
  const endpoint = "/api/internal/factory-artwork";
  let cursor = null, term = "", campaign = "", rights = "", epoch = 0, request = null, blobUrl = null, receiptUrl = null;
  // Task 4: internal Treatment C previews (Factory #485). Read-only: Bliss lists and plays; a preview is requested only
  // through the existing owner illustrate channel. Never an order deliverable.
  const TREATMENT = "6b2324319a305bebabb9b4c3b50548c4326d8db28dd1a10a17199b27fcdf2449";
  const videoUrls = [];
  const POLL_MS = 5000, POLL_MAX = 36;
  function clearPreview() {
    preview.hidden = true; image.removeAttribute("src"); download.removeAttribute("href"); receiptLink.removeAttribute("href");
    if (blobUrl) URL.revokeObjectURL(blobUrl);
    if (receiptUrl) URL.revokeObjectURL(receiptUrl);
    blobUrl = null; receiptUrl = null; caption.textContent = "";
    while (videoUrls.length) URL.revokeObjectURL(videoUrls.pop());
    for (const box of document.querySelectorAll ? document.querySelectorAll(".factory-preview-videos") : []) box.replaceChildren();
  }
  const sha256 = async b => Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await b.arrayBuffer())),x=>x.toString(16).padStart(2,"0")).join("");
  function validPreviewList(d, id) {
    return d && d.assetId === id && d.treatmentSha256 === TREATMENT && d.purpose === "INTERNAL_PREVIEW" && d.release === "HELD"
      && d.delivery === "NOT_SENT" && d.customerDeliverable === false && d.orderFulfillment === false && d.providerCalls === 0
      && d.requestFromBliss === false && Array.isArray(d.previews) && d.previews.length <= 50 && Array.isArray(d.rendering) && Array.isArray(d.failed)
      && d.previews.every(p => hex.test(p.sourceSha256) && hex.test(p.videoSha256) && Number.isInteger(p.bytes) && p.bytes > 0 && p.bytes <= 8*1024*1024
        && p.width === 1080 && p.height === 1920 && p.durationMilliseconds === 10000 && p.framesPerSecond === 24 && p.frameCount === 240
        && p.codec === "h264" && p.pixelFormat === "yuv420p" && p.audio === "NONE")
      && d.rendering.every(x => hex.test(x)) && d.failed.every(x => hex.test(x));
  }
  async function play(id, p, box, current, signal) {
    const r = await get("/"+id+"/previews/"+p.sourceSha256+".mp4", signal);
    if (!r.ok || r.headers.get("content-type")?.split(";")[0] !== "video/mp4" || r.headers.get("X-Alpha-Video-Sha256") !== p.videoSha256
      || r.headers.get("X-Alpha-Treatment-Sha256") !== TREATMENT) throw Error("Preview unavailable.");
    const b = await r.blob();
    if (b.size !== p.bytes || (await sha256(b)) !== p.videoSha256) throw Error("Preview integrity verification failed.");
    if (!active(current)) return;
    const url = URL.createObjectURL(new Blob([b], {type:"video/mp4"})); videoUrls.push(url);
    const player = document.createElement("video"); player.controls = true; player.playsInline = true; player.preload = "metadata";
    player.muted = true; player.src = url; player.style = "max-width:100%;max-height:70vh";
    const note = document.createElement("p");
    note.textContent = "Verified internal Treatment C preview · 1080 × 1920 · 10 s · 24 fps · H.264 · no audio · SHA-256 "+p.videoSha256+" · HELD · not an order deliverable · not sent.";
    box.replaceChildren(player, note);
  }
  // Task 5: Factory owner quality reviews (read-only). Owner-channel assertions: reviewer unknown, not independently verified,
  // no pixel inspection; Brand DNA not verified. Unavailable is never shown as NOT_REVIEWED.
  async function quality(id, box) {
    if (panel.hidden || !uuid.test(id)) return;
    const {signal,current} = begin(); clearPreview(); status.textContent = "Reading Factory quality reviews…";
    try {
      const r = await get("/"+id+"/quality", signal);
      if (!r.ok) throw Error("unavailable");
      const d = await r.json();
      const decisions = ["PASS","REVISE","FAIL","NOT_REVIEWED"];
      if (!d || d.assetId !== id || d.brandDnaBinding !== "NOT_VERIFIED" || d.reviewAuthority !== "OWNER_CHANNEL_ASSERTION" || d.reviewerPrincipal !== "UNKNOWN"
        || d.independentVerification !== false || d.rationale !== "OWNER_ONLY_NOT_EXPOSED" || d.release !== "HELD" || d.delivery !== "NOT_SENT" || d.providerCalls !== 0
        || !Array.isArray(d.subjects) || !d.subjects.length || !Array.isArray(d.reviews)
        || !d.subjects.every(x => hex.test(x.sha256) && ["PARENT_ARTWORK","CORRECTED_DERIVATIVE"].includes(x.kind) && decisions.includes(x.decision) && Number.isInteger(x.reviews))
        || d.reviews.some(x => "rationale" in x || "evidenceSha256" in x)
        || !d.taxonomy || d.taxonomy.codesMatchBliss !== true || d.taxonomy.commitVerified !== false || !hex.test(d.taxonomy.codesSha256 || "")) throw Error("invalid");
      if (!active(current)) return;
      const lines = d.subjects.map(x => {
        const p = document.createElement("p");
        p.textContent = (x.kind === "PARENT_ARTWORK" ? "Parent artwork " : "Corrected derivative ") + x.sha256.slice(0,12) + ": " + x.decision
          + " (" + x.reviews + " review(s)" + (Number.isInteger(x.correctsReview) ? "; corrects review #" + x.correctsReview : "") + ")";
        return p;
      });
      for (const rv of d.reviews) {
        const p = document.createElement("p");
        p.textContent = "#" + rv.sequence + " " + rv.decision + " of " + String(rv.subjectSha256).slice(0,12) + " · gates " + [rv.customization,rv.qualityParity,rv.originality,rv.geographicAuthenticity].join("/")
          + (rv.criticalDefect ? " · critical defect" : "") + (Array.isArray(rv.rejectionCodes) && rv.rejectionCodes.length ? " · " + rv.rejectionCodes.map(String).join(", ") : "") + " · " + rv.at;
        lines.push(p);
      }
      const note = document.createElement("p");
      note.textContent = "Owner-channel assertions; reviewer unknown; not independently verified; no pixel inspection. Brand DNA not verified. Academy reference: " + (d.academyReferenceId || "none recorded") + ". Rejection taxonomy matches Bliss (codes SHA-256 "+d.taxonomy.codesSha256.slice(0,12)+"); source commit stated, not verified. Rationale is owner-only.";
      box.replaceChildren(...lines, note);
      status.textContent = "Quality reviews read. Held; nothing released.";
    } catch(e) { if (active(current)) { box.replaceChildren(); status.textContent = "Quality reviews unavailable — unknown, not NOT_REVIEWED."; } }
  }
  async function previews(id, box) {
    if (panel.hidden || !uuid.test(id)) return;
    const {signal,current} = begin(); clearPreview(); status.textContent = "Reading internal Treatment C previews…";
    try {
      for (let attempt = 0; ; attempt++) {
        const r = await get("/"+id+"/previews", signal);
        if (!r.ok) throw Error("Previews unavailable.");
        const d = await r.json();
        if (!validPreviewList(d, id)) throw Error("Unexpected preview record.");
        if (!active(current)) return;
        box.replaceChildren();
        if (typeof d.playable !== "boolean" || d.playable !== ["INTERNAL_ONLY","CLEARED_FOR_CLIENT"].includes(d.effectiveRights)) throw Error("Unexpected rights state.");
        for (const p of d.playable ? d.previews : []) {
          const b = document.createElement("button"); b.type = "button";
          b.textContent = "Play verified preview ("+p.sourceKind+" "+p.sourceSha256.slice(0,12)+")";
          b.addEventListener("click", async () => {
            const run = begin(); status.textContent = "Retrieving exact preview MP4…";
            try { await play(id, p, box, run.current, run.signal); if (active(run.current)) status.textContent = "Verified preview. Held for internal review."; }
            catch (e) { if (active(run.current)) { box.replaceChildren(); status.textContent = "Preview unavailable or failed verification. Nothing was rendered or sent."; } }
          });
          box.append(b);
        }
        const pending = d.rendering.length;
        status.textContent = d.previews.length+" verified preview(s); "+pending+" rendering; "+d.failed.length+" failed (no automatic retry). Rights: "+d.effectiveRights+
          ". Bliss is read-only: request a preview through the existing owner illustrate channel.";
        // Read-only status polling while a preview renders; never a request, never a retry.
        if (!pending || attempt + 1 >= POLL_MAX) { if (pending) status.textContent += " Still rendering; read again later."; return; }
        await new Promise(resolve => setTimeout(resolve, POLL_MS));
        if (!active(current)) return;
      }
    } catch(e) { if (active(current)) { box.replaceChildren(); status.textContent = "Internal previews unavailable. No render was requested."; } }
  }
  function reset() {
    epoch++; request?.abort(); request = null; clearPreview(); results.replaceChildren();
    cursor = null; next.disabled = true; status.textContent = "";
  }
  function begin() {
    request?.abort(); request = new AbortController();
    return { signal:request.signal, current:++epoch };
  }
  function active(current) { return current === epoch && !panel.hidden; }
  function get(path, signal) {
    return fetch(endpoint+path,{credentials:"same-origin",cache:"no-store",redirect:"error",signal});
  }
  async function show(id, variant, brand) {
    if (panel.hidden || !uuid.test(id) || !["artwork","branded"].includes(variant)) return;
    const {signal,current} = begin(); clearPreview(); status.textContent = "Retrieving existing PNG…";
    try {
      const r = await get("/"+id+"/"+variant,signal);
      const digest = r.headers.get("X-Alpha-Artwork-Sha256") || "";
      if (!r.ok || r.headers.get("content-type")?.split(";")[0] !== "image/png" || !hex.test(digest)) throw Error("Artwork unavailable.");
      const b = await r.blob();
      if (b.size < 33 || b.size > 10*1024*1024) throw Error("Invalid image size.");
      const actual = Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",await b.arrayBuffer())),x=>x.toString(16).padStart(2,"0")).join("");
      if (actual !== digest) throw Error("Image integrity verification failed.");
      const bitmap = await createImageBitmap(b);
      const width = bitmap.width, height = bitmap.height; bitmap.close();
      if (width < 1 || height < 1 || width > 8192 || height > 8192) throw Error("Invalid image dimensions.");
      if (!active(current)) return;
      blobUrl = URL.createObjectURL(b); image.src = blobUrl; download.href = blobUrl;
      download.download = id+"-"+variant+".png";
      const evidence = {schema:"alpha.bliss.gallery-retrieval/v1",assetId:id,variant,sha256:digest,bytes:b.size,width,height,verifiedAt:new Date().toISOString(),verification:"BROWSER_DECODE_AND_SHA256",release:"HELD",delivery:"NOT_SENT"};
      receiptUrl = URL.createObjectURL(new Blob([JSON.stringify(evidence,null,2)+"\n"],{type:"application/json"}));
      receiptLink.href = receiptUrl; receiptLink.download = id+"-"+variant+"-verification.json";
      caption.textContent = brand+" · "+variant+" · "+width+" × "+height+" · SHA-256 "+digest;
      preview.hidden = false; status.textContent = "Verified original-resolution PNG. Held for internal review.";
    } catch(e) { if (active(current)) { clearPreview(); status.textContent = "Artwork unavailable or access expired. No regeneration was requested."; } }
  }
  async function list(append) {
    if (panel.hidden) return;
    if (!append) { reset(); term=query.value.trim(); campaign=el("factory-library-campaign").value.trim(); rights=el("factory-library-rights").value; }
    const {signal,current} = begin(); next.disabled=true; status.textContent="Loading private artwork…";
    try {
      const params = new URLSearchParams({q:term});
      if(campaign) params.set("campaign",campaign);
      if(rights) params.set("rights",rights);
      if (append && cursor) params.set("cursor",cursor);
      const r = await get("?"+params.toString(),signal);
      if (!r.ok) throw Error("Library unavailable.");
      const data = await r.json();
      if (!Array.isArray(data.assets) || data.assets.length>12 || (data.nextCursor!=null&&!uuid.test(data.nextCursor))) throw Error("Invalid registry page.");
      if (!active(current)) return;
      for (const row of data.assets) {
        if (!uuid.test(row.assetId)||row.release!=="HELD"||row.delivery!=="NOT_SENT") throw Error("Invalid registry entry.");
        const card=document.createElement("article"), h=document.createElement("h3"), meta=document.createElement("p");
        h.textContent=row.brand||"Untitled internal concept";
        meta.textContent=[row.headline,row.assetId,row.createdAt,row.campaign,row.version!=null?"Metadata v"+row.version:null,row.rights||"UNREVIEWED","HELD · NOT SENT"].filter(Boolean).join(" · ");
        card.append(h,meta);
        for(const [variant,label] of [["branded","Preview branded PNG"],["artwork","Preview original PNG"]]){
          const button=document.createElement("button");button.type="button";button.textContent=label;
          button.addEventListener("click",()=>show(row.assetId,variant,h.textContent));card.append(button);
        }
        const videos=document.createElement("div");videos.className="factory-preview-videos";
        const read=document.createElement("button");read.type="button";read.textContent="Internal Treatment C previews";
        read.addEventListener("click",()=>previews(row.assetId,videos));card.append(read,videos);
        const qualityBox=document.createElement("div"),qualityButton=document.createElement("button");qualityButton.type="button";qualityButton.textContent="Quality reviews";
        qualityButton.addEventListener("click",()=>quality(row.assetId,qualityBox));card.append(qualityButton,qualityBox);
        results.append(card);
      }
      cursor=data.nextCursor||null;next.disabled=!cursor;status.textContent=results.children.length+" internal assets loaded.";
    } catch(e) { if(active(current)){status.textContent="Private library unavailable. Sign in or verify its server-side configuration.";cursor=null;next.disabled=true;} }
  }
  // Task 6: read-only parity of the Factory's rendering geometry with the owner geometry file. Geometry only: no stock,
  // availability or price; the Factory's stated source commit is shown as stated, never as verified.
  const parityButton = el("factory-geometry-parity"), parityBox = el("factory-geometry-result");
  async function parity() {
    if (panel.hidden || !parityBox) return;
    const {signal,current} = begin(); status.textContent = "Comparing Factory geometry with the owner geometry file…"; parityBox.replaceChildren();
    const line = t => { const p = document.createElement("p"); p.textContent = t; return p; };
    try {
      const r = await get("/real-estate-geometry", signal);
      const d = await r.json().catch(() => null);
      if (!active(current)) return;
      if (!r.ok || !d) throw Error("unavailable");
      const states = ["MATCH","MISMATCH","FACTORY_CONTRACT_INVALID","LOCAL_GEOMETRY_UNAVAILABLE"];
      if (!states.includes(d.status) || !Array.isArray(d.differences) || d.sourceCommitVerified !== false || d.scope !== "GEOMETRY_ONLY"
        || d.stock !== "NOT_IMPLIED" || d.availability !== "NOT_IMPLIED" || d.pricing !== "NOT_IMPLIED" || d.providerCalls !== 0
        || (d.status === "MATCH") !== (d.differences.length === 0)) throw Error("invalid");
      const head = d.status === "MATCH"
        ? "Geometry MATCH: " + d.comparedSlots + " Factory rectangles, canvas, creator-safe region and package configurations equal the owner geometry file (" + String(d.localFileSha256).slice(0,12) + ")."
        : d.status === "MISMATCH" ? "Geometry MISMATCH — " + d.differences.length + " difference(s):"
        : d.status === "LOCAL_GEOMETRY_UNAVAILABLE" ? "Owner geometry file unavailable on this host — parity unknown, not matched."
        : "Factory geometry contract invalid — parity unknown, not matched.";
      const nodes = [line(head), ...d.differences.map(x => line("· " + String(x))),
        line("Factory version " + String(d.factoryVersion ?? "unknown") + "; Factory states it copied from commit " + String(d.statedSourceCommit ?? "unknown") + " (stated, not verified). Geometry only: no stock, availability or price.")];
      parityBox.replaceChildren(...nodes); status.textContent = "Read-only geometry check.";
    } catch (e) { if (active(current)) { parityBox.replaceChildren(line("Factory geometry unavailable — parity unknown, not matched.")); status.textContent = ""; } }
  }
  parityButton?.addEventListener("click", parity);
  search.addEventListener("click",()=>list(false));next.addEventListener("click",()=>list(true));
  query.addEventListener("keydown",e=>{if(e.key==="Enter"){e.preventDefault();list(false);}});
  new MutationObserver(()=>{if(panel.hidden)reset();else list(false);}).observe(panel,{attributes:true,attributeFilter:["hidden"]});
  if (!panel.hidden) list(false);
  window.addEventListener("pagehide",reset);
})();
