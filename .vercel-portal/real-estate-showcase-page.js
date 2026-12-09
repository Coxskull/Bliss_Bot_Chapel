"use strict";
document.addEventListener("DOMContentLoaded", async () => {
  const $=id=>document.getElementById(id), status=$("status"), canvas=$("stage");
  let controller=null, paused=false;
  const download=(blob,name)=>{const url=URL.createObjectURL(blob);const a=document.createElement("a");a.href=url;a.download=name;document.body.appendChild(a);a.click();a.remove();setTimeout(()=>URL.revokeObjectURL(url),5000);};
  try {
    if(!window.AlphaAdvertisingRealEstate.validate())throw Error("Invalid geometry");
    let images=await window.AlphaAdvertisingRealEstate.prepare();
    controller=window.AlphaAdvertisingRealEstate.start(canvas,images,$("layout").value);
    $("artwork-briefs").onclick=()=>download(new Blob([JSON.stringify(window.AlphaAdvertisingRealEstate.professionalBriefs(),null,2)],{type:"application/json"}),"ALPHA-FICTIONAL-STREAM-ARTWORK-BRIEFS.json");
    $("artwork-files").onchange=()=>{$("artwork-apply").disabled=!$("artwork-files").files.length||$("layout").disabled;};
    $("artwork-apply").onclick=async()=>{
      $("artwork-apply").disabled=true;$("artwork-files").disabled=true;$("webm").disabled=true;$("play").disabled=true;$("layout").disabled=true;$("png").disabled=true;
      try{
        const next=await window.AlphaAdvertisingRealEstate.prepareProfessional($("artwork-files").files);
        controller.stop();Object.values(images).forEach(image=>image.close());images=next;
        controller=window.AlphaAdvertisingRealEstate.start(canvas,images,$("layout").value);
        paused=false;$("play").textContent="Pause";
        $("artwork-status").textContent="Professional fictional artwork composed with gentle product motion. Local preview only; source rights and review remain operator responsibilities.";
        $("webm").textContent="Record professional 8-second WebM";
      }catch(e){$("artwork-status").textContent="Professional preview blocked: "+e.message;}
      finally{$("artwork-apply").disabled=!$("artwork-files").files.length;$("artwork-files").disabled=false;$("webm").disabled=paused;$("play").disabled=false;$("layout").disabled=false;$("png").disabled=false;}
    };
    $("layout").onchange=()=>controller.choose($("layout").value);
    $("play").onclick=()=>{if(paused){controller=window.AlphaAdvertisingRealEstate.start(canvas,images,$("layout").value);paused=false;}else{controller.stop();paused=true;}$("play").textContent=paused?"Play":"Pause";$("webm").disabled=paused;};
    $("png").onclick=async()=>download(await controller.capture(),`ALPHA-ARE-${canvas.dataset.configuration}-FICTIONAL.png`);
    $("webm").onclick=async()=>{const professional=canvas.dataset.artworkMode==="professional";status.textContent=professional?"Recording eight seconds of animated professional artwork on this device only…":"Recording three fictional configurations on this device only…";$("webm").disabled=true;$("play").disabled=true;$("layout").disabled=true;$("artwork-apply").disabled=true;$("artwork-files").disabled=true;try{download(await controller.record(9400),professional?"ALPHA-PROFESSIONAL-8S-FICTIONAL.webm":"ALPHA-ARE-2-4-6-FICTIONAL.webm");status.textContent="Offline WebM produced. NOT_SENT.";}catch(e){status.textContent=e.message;}finally{$("webm").disabled=paused;$("play").disabled=false;$("layout").disabled=false;$("artwork-files").disabled=false;$("artwork-apply").disabled=!$("artwork-files").files.length;}};
    ["play","png","webm"].forEach(id=>$(id).disabled=false);
    $("inventory").textContent=JSON.stringify(window.AlphaAdvertisingRealEstate.inventory,null,2);
    status.textContent="Existing ALPHA composer loaded: 2, 4 and 6 placements validated. No external API, no price, no consent, no campaign.";
  }catch(e){status.textContent="Demo blocked: "+e.message;}
});
