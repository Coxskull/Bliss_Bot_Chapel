// Separate planning implementation, NOT the original Gemini simulator or a billing ledger.
// All prices are editable assumptions in integer micro-USD, not provider quotes.
(function(root){
 "use strict";
 const models=Object.freeze([
 ["flare-low","GPT Image 2.6 Flare — Low",6500],
 ["flare-medium-batch","GPT Image 2.6 Flare — Medium Batch",6600],
 ["reve","Reve 2.0 API — Standard Raster",6700],
 ["recraft","Recraft V4.1 Flash — Commercial Stylized",7000],
 ["flux-klein","BFL FLUX.2 Klein 4B/9B — Interactive",14500],
 ["sunburst-high","GPT Image 2.6 Sunburst — High",55000]
 ].map(x=>Object.freeze({id:x[0],label:x[1],assumedMicroUsd:x[2]})));
 function calculate({volume,reusePercent,draftPercent,draftMicroUsd,highMicroUsd=55000,baselineMicroUsd=55000,composeMicroUsd=0,days=30,dailyLimit=30}){
  const ints=[[volume,1,1000000],[reusePercent,0,100],[draftPercent,0,100],[draftMicroUsd,0,10000000],[highMicroUsd,0,10000000],[baselineMicroUsd,1,10000000],[composeMicroUsd,0,10000000],[days,1,31],[dailyLimit,1,30]];
  if(ints.some(([v,min,max])=>!Number.isSafeInteger(v)||v<min||v>max))throw Error("INVALID_SCENARIO");
  const reused=Math.floor(volume*reusePercent/100),masters=volume-reused,low=Math.floor(masters*draftPercent/100),high=masters-low;
  const baseline=volume*baselineMicroUsd,provider=low*draftMicroUsd+high*highMicroUsd,composition=volume*composeMicroUsd,total=provider+composition;
  return Object.freeze({volume,reused,masters,low,high,baselineMicroUsd:baseline,providerMicroUsd:provider,compositionMicroUsd:composition,totalMicroUsd:total,savingsMicroUsd:baseline-total,unitMicroUsd:total/volume,reductionPercent:100*(1-total/baseline),monthlyMasterLimit:days*dailyLimit,masterShortfall:Math.max(0,masters-days*dailyLimit),maxNewMasterOutputs:days*dailyLimit*11,estimated:true,authorization:false});
 }
 const api=Object.freeze({models,calculate});
 if(typeof module==="object"&&module.exports)module.exports=api;
 if(typeof document==="undefined")return;
 const el=id=>document.getElementById("economics-"+id);
 if(!el("panel"))return;
 const money=n=>"$"+(n/1e6).toFixed(2),unit=n=>"$"+(n/1e6).toFixed(4);
 for(const model of models){const opt=document.createElement("option");opt.value=model.id;opt.textContent=model.label;el("model").append(opt);}
 el("model").addEventListener("change",()=>{el("draft-price").value=(models.find(m=>m.id===el("model").value).assumedMicroUsd/1e6).toFixed(4);render();});
 function price(id){const s=el(id).value.trim();if(!/^\d{1,2}(?:\.\d{1,6})?$/.test(s))throw Error("INVALID_PRICE");return Math.round(Number(s)*1e6);}
 function draw(rows){
  const svg=el("chart");svg.replaceChildren();
  const ns="http://www.w3.org/2000/svg",make=(name,attrs)=>{const node=document.createElementNS(ns,name);for(const [k,v] of Object.entries(attrs))node.setAttribute(k,String(v));return node;};
  const max=Math.max(1,...rows.flatMap(r=>[r.baselineMicroUsd,r.totalMicroUsd]));
  for(const [key,color] of [["baselineMicroUsd","#ef91b4"],["totalMicroUsd","#54c99b"]]){
   const pts=rows.map((r,i)=>[36+i*440/(rows.length-1),180-150*r[key]/max]);
   svg.append(make("polyline",{points:pts.map(p=>p.join(",")).join(" "),stroke:color,"stroke-width":3,fill:"none"}));
   pts.forEach(([cx,cy])=>svg.append(make("circle",{cx,cy,r:4,fill:color})));
  }
  const axis=make("path",{d:"M36 20V180H476",stroke:"currentColor",fill:"none"});svg.append(axis);
  rows.forEach((r,i)=>{const t=make("text",{x:36+i*440/(rows.length-1),y:200,fill:"currentColor","text-anchor":"middle","font-size":11});t.textContent=(r.volume/1000)+"k";svg.append(t);});
 }
 function render(){
  try{
   const params={volume:Number(el("volume").value),reusePercent:Number(el("reuse").value),draftPercent:Number(el("drafts").value),draftMicroUsd:price("draft-price"),highMicroUsd:price("high-price"),composeMicroUsd:price("compose-price")};
   const r=calculate(params);el("volume-value").textContent=r.volume.toLocaleString();el("reuse-value").textContent=params.reusePercent+"%";el("drafts-value").textContent=params.draftPercent+"%";
   for(const [id,value] of Object.entries({baseline:money(r.baselineMicroUsd),provider:money(r.providerMicroUsd),total:money(r.totalMicroUsd),savings:money(r.savingsMicroUsd),unit:unit(r.unitMicroUsd),reduction:r.reductionPercent.toFixed(2)+"%",masters:r.masters.toLocaleString(),capacity:r.monthlyMasterLimit.toLocaleString()}))el(id).textContent=value;
   el("status").textContent=r.masterShortfall?"Scenario exceeds the 30-day owner-job allowance by "+r.masterShortfall.toLocaleString()+" masters. This is not an authorization to increase it.":"Scenario fits the 30-day modeled owner-job allowance; actual eligibility, budget and capacity still apply.";
   draw([1000,5000,10000,25000,50000].map(volume=>calculate({...params,volume})));
  }catch{el("status").textContent="Enter valid nonnegative prices (up to six decimals). No estimate is displayed for invalid inputs.";for(const id of ["baseline","provider","total","savings","unit","reduction","masters","capacity"])el(id).textContent="—";el("chart").replaceChildren();}
 }
 el("panel").addEventListener("input",render);render();
})(typeof globalThis==="object"?globalThis:this);
