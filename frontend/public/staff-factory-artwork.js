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
  function clearPreview() {
    preview.hidden = true; image.removeAttribute("src"); download.removeAttribute("href"); receiptLink.removeAttribute("href");
    if (blobUrl) URL.revokeObjectURL(blobUrl);
    if (receiptUrl) URL.revokeObjectURL(receiptUrl);
    blobUrl = null; receiptUrl = null; caption.textContent = "";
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
        results.append(card);
      }
      cursor=data.nextCursor||null;next.disabled=!cursor;status.textContent=results.children.length+" internal assets loaded.";
    } catch(e) { if(active(current)){status.textContent="Private library unavailable. Sign in or verify its server-side configuration.";cursor=null;next.disabled=true;} }
  }
  search.addEventListener("click",()=>list(false));next.addEventListener("click",()=>list(true));
  query.addEventListener("keydown",e=>{if(e.key==="Enter"){e.preventDefault();list(false);}});
  new MutationObserver(()=>{if(panel.hidden)reset();else list(false);}).observe(panel,{attributes:true,attributeFilter:["hidden"]});
  if (!panel.hidden) list(false);
  window.addEventListener("pagehide",reset);
})();
