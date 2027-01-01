// Extension of the private Alpha346 review gallery for actual Factory exports.
// Run only on an extracted authorized private Actions artifact. Never upload
// its images, receipts or generated HTML to the public Bliss site/repository.
import {createHash} from "node:crypto";
import {readFile,lstat,realpath,writeFile} from "node:fs/promises";
import {join,resolve} from "node:path";
import {pathToFileURL} from "node:url";
const sha=b=>createHash("sha256").update(b).digest("hex");
const UUID=/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;
const HEX=/^[a-f0-9]{64}$/;
function recordedCost(value){
 if(value==null)return null;
 if(!Number.isSafeInteger(value)||value<0)throw Error("FACTORY_EXPORT_COST_INVALID");
 return value;
}
function costLabel(value){
 if(value==null)return "Unavailable";
 const n=BigInt(recordedCost(value));
 return "USD "+n/1000000n+"."+String(n%1000000n).padStart(6,"0");
}
const escape=s=>String(s??"").replace(/[&<>"']/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));
async function safeRead(root,path,max){
 const p=join(root,path),st=await lstat(p);
 if(!st.isFile()||st.isSymbolicLink()||st.size<1||st.size>max||await realpath(p)!==p)throw Error("PRIVATE_EXPORT_FILE_INVALID");
 return readFile(p);
}
async function proofImages(root,job,receipt,e){
 if(e===undefined)return [];
 const reject=()=>{throw Error("FACTORY_COMPOSITION_INVALID")};
 if(e?.plan?.schema!=="alpha.internal.catalog.v1"||e.plan.mode!=="FICTIONAL_PROTOTYPE"||
    e.release!=="HELD"||e.delivery!=="NOT_SENT"||e.stage!=="AD_COMPOSITION_CANDIDATE"||
    e.acceptedCount!==0||e.incrementalProviderCostMicroUsd!==0||e.plan.source!==receipt.artworkSha256||
    !Array.isArray(e.outputs)||e.outputs.length!==2)reject();
 const prefix=job.jobId+"/";
 if(JSON.stringify(JSON.parse(await safeRead(root,prefix+"creative.json",256000)))!==JSON.stringify(e))reject();
 const images=[];
 for(const file of ["landscape.svg","mobile.svg"]){
  const output=e.outputs.find(o=>o.file===file);
  if(output?.review!=="INDEPENDENT_VISUAL_REVIEW_REQUIRED")reject();
  const data=await safeRead(root,prefix+file,24000000);
  if(sha(data)!==output.sha256)reject();
  const text=data.toString("utf8");
  const parts=text.split('xlink:href="data:image/png;base64,');
  if(parts.length!==2||sha(Buffer.from(parts[1].split('"',1)[0],"base64"))!==receipt.artworkSha256)reject();
  // Image context only. Never inline markup, follow SVG links, or run the exported HTML.
  images.push({path:prefix+file,sha256:output.sha256});
 }
 return images;
}
function previews(asset){
 if(!asset.proofs?.length)return "";
 return '<h3>Fictional composition · Held for independent review</h3><div class="media">'+
  asset.proofs.map(p=>'<figure><img loading="lazy" src="'+escape(p.path)+'" alt="Private composition"><figcaption>'+escape(p.path.split("/").pop())+' · Unapproved<details><summary>SHA-256</summary><code>'+escape(p.sha256)+'</code></details></figcaption></figure>').join("")+'</div>';
}
export async function verifyExport(directory){
 const root=await realpath(resolve(directory));
 const m=JSON.parse(await safeRead(root,"manifest.json",256000));
 if(m.schema!=="alpha.owner-github-command/v1"||!["retrieve","illustrate"].includes(m.command)||!Array.isArray(m.jobs)||m.jobs.length<1||m.jobs.length>5)throw Error("FACTORY_EXPORT_MANIFEST_INVALID");
 const seen=new Set(),assets=[],unavailable=[];
 for(const job of m.jobs){
  if(!UUID.test(job.jobId)||seen.has(job.jobId))throw Error("FACTORY_EXPORT_JOB_INVALID");
  seen.add(job.jobId);
  if(job.status!=="COMPLETED"){unavailable.push(job.jobId);continue;}
  if(!Array.isArray(job.files)||job.files.length<1||job.files.length>2)throw Error("FACTORY_EXPORT_FILES_INVALID");
  const paths=new Set(),files=[];
  for(const f of job.files){
   const names=[job.jobId+"/artwork.png",job.jobId+"/branded.png"];
   if(!names.includes(f.file)||paths.has(f.file)||!HEX.test(f.sha256)||!Number.isSafeInteger(f.bytes)||f.bytes<33||f.bytes>12*1024*1024)throw Error("FACTORY_EXPORT_FILE_INVALID");
   paths.add(f.file);
   const b=await safeRead(root,f.file,12*1024*1024);
   if(b.length!==f.bytes||sha(b)!==f.sha256||b.subarray(0,8).toString("hex")!=="89504e470d0a1a0a"||b.readUInt32BE(8)!==13||b.toString("ascii",12,16)!=="IHDR")throw Error("FACTORY_EXPORT_HASH_OR_PNG_INVALID");
   const width=b.readUInt32BE(16),height=b.readUInt32BE(20);
   if(![[1024,1024],[1024,1536],[1536,1024]].some(([w,h])=>w===width&&h===height))throw Error("FACTORY_EXPORT_DIMENSIONS_INVALID");
   files.push({path:f.file,sha256:f.sha256,bytes:f.bytes,width,height,variant:f.file.endsWith("/branded.png")?"Branded":"Original"});
  }
  if(!paths.has(job.jobId+"/artwork.png"))throw Error("FACTORY_EXPORT_ORIGINAL_MISSING");
  const receipt=JSON.parse(await safeRead(root,job.jobId+"/receipt.json",256000));
  if(receipt.jobId!==job.jobId||receipt.status!=="COMPLETED"||receipt.release!=="HELD"||receipt.delivery!=="NOT_SENT"||receipt.providerReceiptId!==job.providerReceiptId||receipt.actualCostMicroUsd!==job.actualCostMicroUsd||receipt.receiptSha256!==job.premiumReceiptSha256)throw Error("FACTORY_EXPORT_RECEIPT_INVALID");
  for(const f of files)if(f.sha256!==(f.variant==="Branded"?receipt.branded?.artworkSha256:receipt.artworkSha256))throw Error("FACTORY_EXPORT_RECEIPT_HASH_MISMATCH");
  if(receipt.brand&&!paths.has(job.jobId+"/branded.png"))throw Error("FACTORY_EXPORT_BRANDED_MISSING");
  const actualCostMicroUsd=recordedCost(receipt.actualCostMicroUsd);
  assets.push({actualCostMicroUsd,proofs:await proofImages(root,job,receipt,m.creative),jobId:job.jobId,brand:typeof receipt.brand==="string"?receipt.brand.slice(0,40):null,createdAt:typeof receipt.createdAt==="string"?receipt.createdAt.slice(0,40):null,files});
 }
 if(!assets.length)throw Error("FACTORY_EXPORT_NO_VERIFIED_ASSETS");
 return {root,assets,unavailable};
}
const script='const q=document.querySelector("#q");q.addEventListener("input",()=>{const s=q.value.toLowerCase().trim();for(const a of document.querySelectorAll("article"))a.hidden=!a.dataset.search.includes(s)});';
export function renderGallery({assets,unavailable}){
 const cards=assets.map(a=>'<article data-search="'+escape([a.brand,a.jobId,a.createdAt].join(" ").toLowerCase())+'"><h2>'+escape(a.brand||"Untitled internal advertisement")+'</h2><p class="meta">'+escape(a.jobId)+' · '+escape(a.createdAt||"Date not supplied")+'</p><p class="meta">Recorded production cost: '+costLabel(a.actualCostMicroUsd)+' · Not a customer quote or profit.</p><div class="media">'+a.files.map(f=>'<figure><a href="'+escape(f.path)+'"><img loading="lazy" src="'+escape(f.path)+'" alt="'+escape((a.brand||"Advertisement")+" — "+f.variant)+'"></a><figcaption><strong>'+f.variant+'</strong> · '+f.width+' × '+f.height+'<br><a download href="'+escape(f.path)+'">Download full-resolution PNG</a><details><summary>SHA-256</summary><code>'+f.sha256+'</code></details></figcaption></figure>').join("")+'</div>'+previews(a)+'</article>').join("");
 const csp="default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; script-src 'sha256-"+createHash("sha256").update(script).digest("base64")+"'; connect-src 'none'; form-action 'none'; base-uri 'none'";
 return '<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta http-equiv="Content-Security-Policy" content="'+escape(csp)+'"><title>ALPHA Private Factory Artwork Review</title><style>body{font:16px system-ui;background:#f3f5f9;color:#182238;margin:0}main{max-width:1050px;margin:auto;padding:24px}article{background:white;padding:20px;margin:20px 0;border:1px solid #dce2ec;border-radius:12px}.meta,code{overflow-wrap:anywhere}.media{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,250px),1fr));gap:12px}figure{margin:0}img{width:100%;height:auto}a{color:#214c96}input{box-sizing:border-box;width:100%;padding:12px}summary{cursor:pointer}</style></head><body><main><h1>ALPHA Private Factory Artwork Review</h1><p>Verified exported PNG bytes. HELD / NOT SENT. Internal review only; no external sharing or approval. Extract the private artifact to an authorized device before opening.</p><p>'+assets.length+' verified job(s); '+unavailable.length+' unavailable. No generation performed.</p><label for="q">Search brand, job ID or date</label><input id="q" type="search">'+cards+'</main><script>'+script+'</script></body></html>';
}
export async function buildGallery(directory){
 const v=await verifyExport(directory);
 await writeFile(join(v.root,"factory-artwork-review.html"),renderGallery(v),{flag:"wx",mode:0o600});
 return {verifiedJobs:v.assets.length,unavailable:v.unavailable.length,providerCalls:0};
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href){
 if(process.argv.length!==3){console.error("Usage: node scripts/alpha346-factory-export-gallery.mjs EXTRACTED_PRIVATE_ARTIFACT");process.exitCode=1;}
 else buildGallery(process.argv[2]).then(s=>console.log(JSON.stringify(s))).catch(()=>{console.error("PRIVATE_FACTORY_GALLERY_REFUSED");process.exitCode=1;});
}

