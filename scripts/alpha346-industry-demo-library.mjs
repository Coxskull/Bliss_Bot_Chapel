// REV-003: reusable fictional industry demonstrations, using the existing manual renderer.
// No customer data, network, paid AI, publication or dispatch. Run with Node 22 + FFmpeg/librsvg.
import {renderPack,rasterizePng} from "./alpha-manual-creative-export.mjs";
import {mkdir,writeFile,readFile} from "node:fs/promises";
import {join,resolve} from "node:path";
import {createHash} from "node:crypto";
import {execFile} from "node:child_process";
import {promisify} from "node:util";
import assert from "node:assert/strict";
import {pathToFileURL} from "node:url";
const exec=promisify(execFile);
export const industries=[
 {id:"restaurant-hospitality",brand:"Demo Table",palette:"ember",headline:"Make tonight special",second:"Good food. Great company.",description:"A welcoming table and a menu made for sharing.",cta:"Explore the menu",copy:["Bring everyone together around a good meal.","Make an ordinary evening a little more memorable.","Discover a welcoming place for your next meal."]},
 {id:"beauty-wellness-fitness",brand:"Demo Vital Studio",palette:"ocean",headline:"Make time for yourself",second:"Move. Restore. Repeat.",description:"Build a feel-good routine at your own pace.",cta:"Explore the studio",copy:["Take time for a routine that fits your day.","Discover space to move, recharge and reconnect.","Make your next wellness visit a moment for yourself."]},
 {id:"retail-ecommerce",brand:"Demo Market",palette:"midnight",headline:"Find your next favorite",second:"Everyday style starts here",description:"Explore thoughtfully selected essentials for your day.",cta:"Browse the collection",copy:["Discover everyday finds with a fresh point of view.","Refresh your routine with something that feels like you.","Explore the collection and find your next favorite."]},
 {id:"automotive",brand:"Demo Motor Studio",palette:"midnight",headline:"Ready for the road",second:"Care for every journey",description:"Explore services for your vehicle and your next trip.",cta:"Explore services",copy:["Give your vehicle the attention it deserves.","Prepare for your next journey with confidence.","Explore vehicle care options at your convenience."]},
 {id:"hotels-tourism",brand:"Demo Stay",palette:"ocean",headline:"A place to unwind",second:"Make your next escape",description:"Discover a welcoming stay and time to explore.",cta:"Explore the stay",copy:["Make room for a relaxing change of scenery.","Discover a welcoming base for your next adventure.","Find inspiration for your next getaway."]}
];
function brief(i,headline){return {brand:i.brand,headline,description:i.description,cta:i.cta,palette:i.palette,rightsConfirmed:true};}
function assets(i){return [
 {...renderPack(brief(i,i.headline))[0],name:"creative-01.svg"},
 {...renderPack(brief(i,i.second))[0],name:"creative-02.svg"},
 {...renderPack(brief(i,i.headline))[1],name:"video-frame-01.svg"},
 {...renderPack(brief(i,i.second))[1],name:"video-frame-02.svg"}
];}
export function selfTest(){
 assert.equal(new Set(industries.map(i=>i.id)).size,5);
 for(const i of industries){
  const a=assets(i);assert.equal(i.copy.length,3);assert.equal(a.length,4);
  assert.notEqual(a[0].svg,a[1].svg);
  assert.ok(a.every(x=>x.svg.includes("DRAFT / REVIEW BEFORE PUBLICATION")));
  assert.deepEqual(a.map(x=>[x.width,x.height]),[[1080,1080],[1080,1080],[1080,1920],[1080,1920]]);
 }
 const html=reviewHtml(industries.map(i=>({industry:i.id,brand:i.brand,copy:i.copy})));assert.equal((html.match(/<video controls/g)||[]).length,5);assert.equal((html.match(/proposal-demo-reference.json/g)||[]).length,5);assert.ok(html.includes("Fictional drafts only"));assert.ok(!html.includes("https://"));
 console.log("PASS: five fictional industries, two distinct creatives and three copy sets each, private review page");
}
const sha=data=>createHash("sha256").update(data).digest("hex");
const esc=s=>String(s).replace(/[&<>"']/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));
export function reviewHtml(catalog){
 const cards=catalog.map(i=>{
  assert.match(i.industry,/^[a-z-]+$/);
  const base=i.industry+"/";
  const label=esc(i.industry.replaceAll("-"," "));
  return '<article><h2>'+label+'</h2><p>'+esc(i.brand)+' · fictional English demonstration</p><div class="media"><img loading="lazy" src="'+base+'creative-01.png" alt="First static creative"><img loading="lazy" src="'+base+'creative-02.png" alt="Second static creative"><video controls preload="metadata" playsinline src="'+base+'creative-03.mp4" poster="'+base+'video-frame-01.png">Local MP4 preview unavailable.</video></div><h3>Copy examples</h3><ol>'+i.copy.map(c=>'<li>'+esc(c)+'</li>').join("")+'</ol><p><a href="'+base+'proposal-demo-reference.json" download>Download private proposal reference</a> · <a href="'+base+'manifest.json">Asset manifest</a></p></article>';
 }).join("");
 return '<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta http-equiv="Content-Security-Policy" content="default-src &apos;none&apos;; img-src &apos;self&apos;; media-src &apos;self&apos;; style-src &apos;unsafe-inline&apos;; connect-src &apos;none&apos;; form-action &apos;none&apos;"><title>ALPHA Private Industry Demo Review</title><style>body{font:16px system-ui;background:#f3f5f9;color:#182238;margin:0}main{max-width:1050px;margin:auto;padding:24px}article{background:white;padding:20px;margin:20px 0;border:1px solid #dce2ec;border-radius:12px}h2{text-transform:capitalize}.media{display:grid;grid-template-columns:1fr 1fr .6fr;gap:12px;align-items:start}.media img,.media video{width:100%;height:auto}a{color:#214c96}@media(max-width:600px){.media{grid-template-columns:1fr 1fr}.media video{grid-column:1/-1;max-width:240px}}</style></head><body><main><h1>ALPHA Private Industry Demo Review</h1><p>Fictional drafts only. Extract this private artifact before opening the page. No network, customer delivery or approval. Review all media before selecting a proposal reference.</p>'+cards+'</main></body></html>';
}

export async function build(root){
 await mkdir(root);
 const catalog=[];const review=[];
 for(const i of industries){
  const dir=join(root,i.id);await mkdir(dir);
  const files=[];
  for(const a of assets(i)){
   const svg=join(dir,a.name);await writeFile(svg,a.svg,{flag:"wx"});
   const name=a.name.replace(".svg",".png");
   const png=await rasterizePng(svg,a.width,a.height);
   await writeFile(join(dir,name),png,{flag:"wx"});
   files.push({name,sha256:sha(png),width:a.width,height:a.height});
  }
  const output=resolve(dir,"creative-03.mp4");
  await exec("ffmpeg",["-v","error","-nostdin","-loop","1","-framerate","24","-i",resolve(dir,"video-frame-01.png"),"-loop","1","-framerate","24","-i",resolve(dir,"video-frame-02.png"),"-filter_complex","[0:v]scale=720:1280,setsar=1,format=yuv420p,trim=duration=4,setpts=PTS-STARTPTS[a];[1:v]scale=720:1280,setsar=1,format=yuv420p,trim=duration=4,setpts=PTS-STARTPTS[b];[a][b]concat=n=2:v=1:a=0[v]","-map","[v]","-t","8","-r","24","-c:v","libx264","-threads","2","-movflags","+faststart","-an","-n",output],{timeout:90000});
  const probe=JSON.parse((await exec("ffprobe",["-v","error","-show_entries","format=duration:stream=width,height,codec_name","-of","json",output],{timeout:10000})).stdout);
  assert.equal(probe.streams[0].width,720);assert.equal(probe.streams[0].height,1280);
  assert.equal(probe.streams[0].codec_name,"h264");assert.ok(Math.abs(Number(probe.format.duration)-8)<0.1);
  files.push({name:"creative-03.mp4",sha256:sha(await readFile(output)),width:720,height:1280,durationSeconds:8});
  const copies=i.copy.map((copy,j)=>({id:j+1,copy}));const copyJson=JSON.stringify(copies,null,2)+"\n";
  await writeFile(join(dir,"copy-sets.json"),copyJson,{flag:"wx"});
  files.push({name:"copy-sets.json",sha256:sha(copyJson)});
  const manifest={industry:i.id,brand:i.brand,language:"en",status:"FICTIONAL_DEMONSTRATION_DRAFT",delivery:"NOT_SENT",providerCalls:0,files};
  const manifestJson=JSON.stringify(manifest,null,2)+"\n";
  await writeFile(join(dir,"manifest.json"),manifestJson,{flag:"wx"});
  const reference={schema:"alpha-proposal-demo-reference/v1",industry:i.id,manifestSha256:sha(manifestJson),status:"FICTIONAL_DEMONSTRATION_DRAFT",customerDelivery:"NOT_SENT"};
  await writeFile(join(dir,"proposal-demo-reference.json"),JSON.stringify(reference,null,2)+"\n",{flag:"wx"});
  review.push({industry:i.id,brand:i.brand,copy:i.copy});
  catalog.push({industry:i.id,brand:i.brand,manifest:i.id+"/manifest.json",preview:i.id+"/creative-01.png",video:i.id+"/creative-03.mp4"});
 }
 const index={schema:"alpha-industry-demo-library/v1",status:"FICTIONAL_DEMONSTRATION_DRAFT",providerCalls:0,catalog};
 await writeFile(join(root,"catalog.json"),JSON.stringify(index,null,2)+"\n",{flag:"wx"});
 await writeFile(join(root,"index.html"),reviewHtml(review),{flag:"wx"});
 console.log("Produced five private demo packs: ten static creatives, five 8-second videos and fifteen copy sets.");
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href){
 const arg=process.argv.slice(2);
 if(arg.length===1&&arg[0]==="--self-test")selfTest();
 else if(arg.length===1)build(arg[0]).catch(e=>{console.error(e.message);process.exitCode=1;});
 else {console.error("Usage: node scripts/alpha346-industry-demo-library.mjs NEW_DIRECTORY | --self-test");process.exitCode=1;}
}
