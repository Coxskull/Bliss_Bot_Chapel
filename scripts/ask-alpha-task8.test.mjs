import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import vm from "node:vm";
import {createRequire} from "node:module";
const navigation = createRequire(import.meta.url)("../frontend/public/launch-navigation.js");
// AGM-019 Task 8: Ask Alpha order navigation (Starter vs matched creator placement), live read-only Advertising
// Real Estate catalog retrieval and latent-demand assistance. Local and deterministic: no provider call, no order
// read, no price, availability or booking claim.
const js=readFileSync("frontend/public/wedding-planner.js","utf8");
const offersJs=readFileSync("frontend/public/advertiser-placement-offers.js","utf8");
const slice=(from,to)=>{const a=js.indexOf(from),b=js.indexOf(to,a);assert.ok(a>=0&&b>a,from);return js.slice(a,b);};
const source=slice("const askAlphaActions = Object.freeze({","// Explicit visual creation intent").replace("const askAlphaActions","var askAlphaActions")
  +slice("// Refunds, cancellations, disputes, complaints","// Commercial facts come from the existing published service catalog");

function context({path="/index.html",meta=null,fetchImpl=null,launchNavigation=false}={}){
  const ctx=vm.createContext({window:launchNavigation ? {alphaLaunchHref:href=>navigation.href(href,"https://alphacreativecontent.com",meta,true)} : {},
    location:{pathname:path},URL,AbortController,setTimeout,clearTimeout,JSON,
    document:{querySelector:sel=>sel==='meta[name="alpha-application-origin"]'&&meta!==null?{getAttribute:()=>meta}:null},
    fetch:fetchImpl??(async()=>{throw Error("no network");})});
  vm.runInContext(source,ctx);
  return ctx;
}
const allowed=ctx=>Object.values(ctx.askAlphaActions);
const noClaims=/\b(?:paid|confirmed|delivered|guarantee[ds]?|booked for you)\b/i;

// 1. Order navigation: exact panel, panel vocabulary, localized, never an order read.
{
  const ctx=context();
  const placementQ=["Is my placement held?","I accepted an offer for a creator placement, what now?","What is the status of my offer?","estado de mi oferta","oferta mea"];
  for(const q of placementQ){
    assert.equal(ctx.isAskAlphaOrderStatusQuestion(q),true,q);
    const r=ctx.askAlphaOrderStatusAnswer(q);
    assert.equal(ctx.askAlphaOrderKind(q),"placement",q);
    assert.ok(r.actions.some(a=>a.href==="/advertiser-dashboard.html#placement-offers"),q);
    assert.ok(!r.actions.some(a=>a.href==="/advertiser-dashboard.html#draft-panel"),q);
    assert.ok(r.actions.every(a=>allowed(ctx).includes(a)),q);
    assert.doesNotMatch(r.answer,noClaims,q);
  }
  // English placement states are exactly the dashboard panel's labels.
  const panel=offersJs.match(/const states = \{([\s\S]*?)\};/)[1];
  const labels=[...panel.matchAll(/:\s*"([^"]+)"/g)].map(m=>m[1]);
  assert.equal(labels.length,4);
  const en=ctx.askAlphaOrderStatusAnswer("Is my placement held?").answer;
  for(const label of labels) assert.ok(en.includes('"'+label+'"'),label);
  assert.match(en,/no payment is taken on that page/);
  assert.match(en,/not reserved until ALPHA confirms it/);
  assert.match(en,/cannot see, change or confirm any order or payment/);
  // Starter only.
  const s=ctx.askAlphaOrderStatusAnswer("Where is my Starter package video?");
  assert.ok(s.actions.some(a=>a.href==="/advertiser-dashboard.html#draft-panel"));
  assert.ok(!s.actions.some(a=>a.href==="/advertiser-dashboard.html#placement-offers"));
  // Unclear: both panels.
  const any=ctx.askAlphaOrderStatusAnswer("Where is my order?");
  assert.ok(["#draft-panel","#placement-offers"].every(h=>any.actions.some(a=>a.href==="/advertiser-dashboard.html"+h)));
  // A page path is not authentication: the same conditional guidance and sign-in action everywhere, dashboard included.
  for(const path of ["/index.html","/advertiser-dashboard.html","/"]){
    const r=context({path}).askAlphaOrderStatusAnswer("Where is my order?");
    assert.equal(r.actions[0].href,"/advertiser-login.html",path);
    assert.match(r.answer,/sign in first if you are not signed in/,path);
  }
  assert.doesNotMatch(js,/location\.pathname === "\/advertiser-dashboard\.html"/);
  // The sign-in action resolves to a published page on both origins (Vercel copies it; the Railway gate allows it).
  assert.match(readFileSync("scripts/build-vercel-portal.mjs","utf8"),/'advertiser-login\.html'/);
  assert.match(readFileSync("Bliss.Api/Runtime/PublicAdvertiserRegistrationGate.cs","utf8"),/"\/advertiser-login\.html"/);
  assert.equal(context({meta:"https://bliss-bot-production-5eb8.up.railway.app"}).askAlphaHref("/advertiser-login.html"),"/advertiser-login.html");
  // Localized limits.
  assert.match(ctx.askAlphaOrderStatusAnswer("estado de mi pedido").answer,/no puede ver, cambiar ni confirmar/);
  assert.match(ctx.askAlphaOrderStatusAnswer("comanda mea").answer,/nu poate vedea, modifica sau confirma/);
  assert.match(ctx.askAlphaOrderStatusAnswer("¿Mi oferta con un creador está retenida?").answer,/Ofertas de espacios con creadores/);
  // Creators asking about their own placements are not advertiser order questions.
  assert.equal(ctx.isAskAlphaOrderStatusQuestion("As a creator, where are my placements?"),false);
}

// 2. Dashboard and API links resolve to the application origin on the public portal only.
{
  assert.equal(context().askAlphaHref("/advertiser-dashboard.html#placement-offers"),"/advertiser-dashboard.html#placement-offers");
  const portal=context({meta:"https://bliss-bot-production-5eb8.up.railway.app"});
  assert.equal(portal.askAlphaHref("/advertiser-dashboard.html#draft-panel"),"https://bliss-bot-production-5eb8.up.railway.app/advertiser-dashboard.html#draft-panel");
  assert.equal(portal.askAlphaHref("/api/public/advertising-real-estate/catalog"),"https://bliss-bot-production-5eb8.up.railway.app/api/public/advertising-real-estate/catalog");
  assert.equal(portal.askAlphaHref("/services.html"),"/services.html");
  for(const bad of ["http://insecure.example","https://x.example/path","javascript:alert(1)","https://user:pw@x.example",""])
    assert.equal(context({meta:bad}).askAlphaHref("/advertiser-dashboard.html"),"/advertiser-dashboard.html",bad);
  const build=readFileSync("scripts/build-vercel-portal.mjs","utf8");
  assert.match(build,/<meta name="alpha-application-origin" content="\$\{origin\.origin\}">/);
}

// 3. Live catalog retrieval: exact contract, no price/availability, fail closed.
// Exact owner rectangles (1920x1080, ARE-GEO-V1) as the server projects them.
const R={LEFT_VERTICAL:[0,0,320,1080],RIGHT_VERTICAL:[1600,0,320,1080],TOP_LEFT:[320,0,640,180],TOP_RIGHT:[960,0,640,180],
  BOTTOM_LEFT:[320,900,640,180],BOTTOM_RIGHT:[960,900,640,180],BOTTOM_FULL:[320,900,1280,180]};
const product=(id,tier,slotIds,status="GEOMETRY_VERIFIED",lifecycle="DRAFT")=>{
  const verified=status==="GEOMETRY_VERIFIED";
  const slots=slotIds.map(sid=>verified?{slotId:sid,x:R[sid][0],y:R[sid][1],width:R[sid][2],height:R[sid][3]}:{slotId:sid,x:null,y:null,width:null,height:null});
  const area=verified?slots.reduce((a,x)=>a+x.width*x.height,0):null;
  return {productId:id,version:"V1",tier,exclusivity:"SHARED",maximumAdvertisers:tier==="PREMIUM"?1:4,lifecycle,offeredForSale:lifecycle==="ACTIVE",description:"x",
    geometryStatus:status,canvasWidth:verified?1920:null,canvasHeight:verified?1080:null,advertisingArea:area,coverageBasisPoints:verified?Math.round(area*10000/(1920*1080)):null,slots};
};
const catalog={schema:"alpha.advertising-real-estate-catalog/v1",status:"OK",observedAtUtc:"2026-12-06T09:30:00Z",
  products:[product("ARE-P01","PREMIUM",["LEFT_VERTICAL","BOTTOM_FULL"]),product("ARE-S01","ENTRY",["TOP_LEFT","TOP_RIGHT","BOTTOM_LEFT","BOTTOM_RIGHT"],"GEOMETRY_VERIFIED","ACTIVE"),
    product("ARE-E01","EXCLUSIVE",["LEFT_VERTICAL","BOTTOM_FULL"],"GEOMETRY_UNRECORDED")],
  pricing:"INDIVIDUALLY_QUOTED_NO_PUBLIC_PRICE",availability:"REQUIRES_REVIEW",booking:"NOT_AVAILABLE_FROM_THIS_CATALOG",creatorIdentities:false,modelCalls:0,notice:"x"};
const respond=(body,{status=200,type="application/json"}={})=>async(url,init)=>{
  respond.last={url,init};
  return {ok:status>=200&&status<300,status,headers:{get:()=>type},text:async()=>typeof body==="string"?body:JSON.stringify(body)};
};
{
  const ctx=context({meta:"https://bliss-bot-production-5eb8.up.railway.app",fetchImpl:respond(catalog),launchNavigation:true});
  const r=await ctx.askAlphaRealEstateAnswer("What ad placement formats do you offer?");
  assert.equal(respond.last.url,"https://bliss-bot-production-5eb8.up.railway.app/api/public/advertising-real-estate/catalog");
  assert.equal(respond.last.init.credentials,"omit");
  assert.equal(respond.last.init.method,"GET");
  assert.ok(!("body" in respond.last.init));
  for(const id of ["ARE-P01","ARE-S01","ARE-E01"]) assert.ok(r.answer.includes(id),id);
  assert.match(r.answer,/27\.78% of a 1920×1080 frame/);
  assert.match(r.answer,/ARE-S01 Entry \(4 ad areas, up to 4 advertisers\): exact geometry verified, 22\.22%.*open for sale/);
  assert.match(r.answer,/ARE-P01 Premium .*listed for review, not yet open for sale/);
  assert.match(r.answer,/ARE-E01 Exclusive .*geometry not yet recorded/);
  assert.match(r.answer,/there is no public price/);
  assert.match(r.answer,/Availability requires review/);
  assert.doesNotMatch(r.answer,/\$|USD|available now|in stock/i);
  assert.ok(r.actions.every(a=>allowed(ctx).includes(a)));
  // Spanish framing.
  const es=await ctx.askAlphaRealEstateAnswer("¿Qué espacios publicitarios ofrecen?");
  assert.match(es.answer,/no hay precio público/);
  // Fail closed: network error, 503, wrong content type, invalid contract, price field, huge body.
  const unavailable=/could not verify the current Advertising Real Estate catalog/;
  const cases=[respond({...catalog,status:"UNAVAILABLE",products:[]},{status:503}),respond(catalog,{type:"text/html"}),
    respond({...catalog,pricing:"FROM_99_USD"}),respond({...catalog,availability:"AVAILABLE"}),respond({...catalog,creatorIdentities:true}),
    respond({...catalog,products:[{...catalog.products[0],price:99}]}),respond({...catalog,products:[]}),respond("x".repeat(20001)),
    respond({...catalog,booking:"BOOK_NOW"}),respond({...catalog,extra:true}),
    respond({...catalog,products:[catalog.products[0],catalog.products[0]]}),                                   // duplicate product
    respond({...catalog,products:[{...catalog.products[0],offeredForSale:true}]}),                              // lifecycle mismatch
    respond({...catalog,products:[{...catalog.products[0],canvasWidth:0}]}),                                    // zero canvas
    respond({...catalog,products:[{...catalog.products[0],slots:catalog.products[0].slots.map(x=>({...x,width:null}))}]}), // verified without rectangles
    respond({...catalog,products:[{...catalog.products[0],slots:[catalog.products[0].slots[0],catalog.products[0].slots[0]]}]}), // duplicate slot
    respond({...catalog,products:[{...catalog.products[0],slots:[{...catalog.products[0].slots[0],x:1700}]}]}), // out of canvas
    respond({...catalog,products:[{...catalog.products[0],advertisingArea:1}]}),                                // area mismatch
    respond({...catalog,products:[{...catalog.products[0],coverageBasisPoints:5000}]}),                         // coverage mismatch
    respond({...catalog,products:[{...catalog.products[0],coverageBasisPoints:catalog.products[0].coverageBasisPoints+1}]}), // off by one bp
    // Overlapping areas whose sum still matches advertisingArea (LEFT_VERTICAL moved onto BOTTOM_FULL's columns).
    respond({...catalog,products:[{...catalog.products[0],slots:[{...catalog.products[0].slots[0],x:400},catalog.products[0].slots[1]]}]}),
    respond({...catalog,products:[{...catalog.products[0],canvasWidth:20001}]}),                                // unbounded canvas
    respond({...catalog,products:[{...catalog.products[2],coverageBasisPoints:2778}]}),                         // unverified with coverage
    respond({...catalog,products:[{...catalog.products[2],slots:catalog.products[0].slots}]}),                  // unverified with rectangles
    async()=>{throw Error("offline");}];
  for(const f of cases){
    const c=context({fetchImpl:f});
    assert.match((await c.askAlphaRealEstateAnswer("What are your placement formats?")).answer,unavailable);
  }
  // Coverage equals the server's rounding exactly for every real product (2778/4444/2222).
  for(const [ids,bp] of [[["LEFT_VERTICAL","BOTTOM_FULL"],2778],[["LEFT_VERTICAL","BOTTOM_LEFT","RIGHT_VERTICAL","BOTTOM_RIGHT"],4444],[["TOP_LEFT","TOP_RIGHT","BOTTOM_LEFT","BOTTOM_RIGHT"],2222]])
    assert.equal(product("ARE-X01","PREMIUM",ids).coverageBasisPoints,bp);
  assert.equal(context().askAlphaValidCatalog({...catalog,products:[product("ARE-P02","PREMIUM",["LEFT_VERTICAL","BOTTOM_LEFT","RIGHT_VERTICAL","BOTTOM_RIGHT"])]}),true);
  // Same-origin (Railway page): relative URL.
  const local=context({fetchImpl:respond(catalog)});
  await local.askAlphaRealEstateAnswer("advertising real estate");
  assert.equal(respond.last.url,"/api/public/advertising-real-estate/catalog");
  for(const q of ["What is advertising real estate?","Tell me about your 4-space layout","Which placements do you offer?","espacios publicitarios","formatele de plasare"])
    assert.equal(local.isAskAlphaRealEstateQuestion(q),true,q);
  for(const q of ["As a creator, what ad slots exist?","How much is the Starter Package?","Where is my order?"])
    assert.equal(local.isAskAlphaRealEstateQuestion(q),false,q);
}

// 4. Latent demand: actual process described, no promise of match, timing or price.
{
  const ctx=context();
  for(const q of ["What if there are no creators in my market?","There is no creator available in my city","Can you keep my request until a creator is available?","no hay creadores en mi país","nu sunt creatori în orașul meu"])
    assert.equal(ctx.isAskAlphaLatentDemandQuestion(q),true,q);
  for(const q of ["How much is the Starter Package?","Where is my order?","I am a creator"]) assert.equal(ctx.isAskAlphaLatentDemandQuestion(q),false,q);
  for(const lang of ["en","es","ro"]){
    const r=ctx.askAlphaLatentDemandAnswer(lang);
    assert.ok(r.actions.every(a=>allowed(ctx).includes(a)));
    assert.doesNotMatch(r.answer,/\bwill (?:find|match|book)\b|guarantee|within \d|\$\d/i);
  }
  const en=ctx.askAlphaLatentDemandAnswer("en").answer;
  assert.match(en,/reviewed and recorded as verified demand/);
  assert.match(en,/re-checks retained requests automatically/);
  assert.match(en,/reviewed by a person before an offer is prepared/);
  assert.match(en,/cannot promise that a match will appear, when, or at what price/);
}

// 4b. Support (refund/cancel/dispute/double charge/failed delivery) wins over every other branch, EN/ES/RO, mixed wording.
{
  const ctx=context();
  const support=["I want a refund for my placement offer","Cancel my advertising real estate booking","There are no creators available, I want a refund",
    "I was charged twice for my order","My video was never received","quiero un reembolso de mi oferta","cancelar mi pedido","cobro duplicado",
    "vreau rambursare pentru plasarea mea","anulare comanda mea","am fost taxat de două ori"];
  for(const q of support){
    assert.equal(ctx.isAskAlphaSupportQuestion(q),true,q);
    const r=ctx.askAlphaSupportAnswer(q);
    assert.ok(r.actions.length===1 && r.actions[0]===ctx.askAlphaActions.contact,q);
    assert.doesNotMatch(r.answer,noClaims,q);
  }
  assert.match(ctx.askAlphaSupportAnswer("quiero un reembolso").answer,/Ask Alpha no puede aprobar reembolsos/);
  assert.match(ctx.askAlphaSupportAnswer("vreau rambursare pentru plasarea mea").answer,/Ask Alpha nu poate aproba rambursări/);
  for (const q of ["Can I talk to a human?", "I need customer support", "I want to speak with a representative",
      "quiero hablar con una persona", "vreau să vorbesc cu un om"]) {
    assert.equal(ctx.isAskAlphaHumanHelpQuestion(q), true, q);
    const result = ctx.askAlphaHumanHelpAnswer(q);
    assert.equal(result.actions[0], ctx.askAlphaActions.contact);
    assert.doesNotMatch(result.answer, noClaims);
  }
  assert.equal(ctx.isAskAlphaHumanHelpQuestion("Explain how to organize ideas"), false);
  for(const q of ["Where is my order?","What placement formats do you offer?","What if there are no creators in my market?"])
    assert.equal(ctx.isAskAlphaSupportQuestion(q),false,q);
}

// 5. Routing: local branches run before catalog/provider branches; links rendered via the application origin.
{
  const send=js.slice(js.indexOf("async function sendAskAlpha("));
  const at=s=>{const i=send.indexOf(s);assert.ok(i>=0,s);return i;};
  for(const b of ["isAskAlphaIllustrationRequest(cleaned)) {","isAskAlphaOrderStatusQuestion(cleaned)","isAskAlphaLatentDemandQuestion(cleaned)",
      "isAskAlphaRealEstateQuestion(cleaned)","isAskAlphaCreatorPlacementQuestion(cleaned)","askAlphaCommercialIntent(cleaned)","askAlphaLive"])
    assert.ok(at("isAskAlphaSupportQuestion(cleaned)")<at(b),b);
  assert.ok(at("isAskAlphaOrderStatusQuestion(cleaned)")<at("isAskAlphaLatentDemandQuestion(cleaned)"));
  assert.ok(at("isAskAlphaLatentDemandQuestion(cleaned)")<at("isAskAlphaRealEstateQuestion(cleaned)"));
  assert.ok(at("isAskAlphaRealEstateQuestion(cleaned)")<at("isAskAlphaCreatorPlacementQuestion(cleaned)"));
  assert.ok(at("isAskAlphaRealEstateQuestion(cleaned)")<at("askAlphaLive"));
  assert.ok(at("isAskAlphaSupportQuestion(cleaned)")<at("isAskAlphaHumanHelpQuestion(cleaned)"));
  assert.ok(at("isAskAlphaHumanHelpQuestion(cleaned)")<at("askAlphaLive"));
  assert.ok(send.includes("askAlphaOrderStatusAnswer(cleaned)"));
  assert.match(js,/link\.href = askAlphaHref\(action\.href\);/);
}
// 6. Dashboard deep links: revealed and scrolled only after the authorized own-offer read; never forced open.
{
  const offers=readFileSync("frontend/public/advertiser-placement-offers.js","utf8");
  async function run({hash,status=200,items=[]}){
    const made=[];
    const node=()=>{const n={hidden:false,children:[],attrs:{},textContent:"",className:"",id:"",scrolled:0,disabled:false,
      append(...c){this.children.push(...c);},appendChild(c){this.children.push(c);},replaceChildren(...c){this.children=c;},
      setAttribute(k,v){this.attrs[k]=v;},addEventListener(){},after(n2){this.next=n2;},scrollIntoView(){this.scrolled++;},isConnected:true};made.push(n);return n;};
    const anchor=node(),profile=node();
    const events={};
    const ctx=vm.createContext({location:{hash},Intl,Error,Array,JSON,
      document:{createElement:()=>node(),createTextNode:t=>({t}),getElementById:id=>id==="draft-panel"?anchor:id==="profile-panel"?profile:null,
        addEventListener:(k,f)=>{events[k]=f;}},
      fetch:async()=>({ok:status===200,status,json:async()=>({items,paymentCollected:false})})});
    vm.runInContext(offers,ctx);
    await new Promise(r=>setTimeout(r,10));
    return anchor.next;
  }
  const deep=await run({hash:"#placement-offers"});
  assert.equal(deep.hidden,false); assert.equal(deep.scrolled,1);
  assert.ok(deep.children.some(c=>c.textContent==="You have no creator placement offers right now."));
  const plain=await run({hash:""});
  assert.equal(plain.hidden,true); assert.equal(plain.scrolled,0);
  for(const status of [403,404]){
    const denied=await run({hash:"#placement-offers",status});
    assert.equal(denied.hidden,true,String(status)); assert.equal(denied.scrolled,0,String(status));
  }
  const drafts=readFileSync("frontend/public/advertiser-campaign-drafts.js","utf8");
  const ok=drafts.indexOf('readback.textContent = "Saved campaigns refreshed from your account.";');
  assert.ok(ok>0 && drafts.indexOf('location.hash === "#draft-panel"')>ok,"draft deep link only after the authorized read");
  assert.equal((drafts.match(/scrollIntoView/g)||[]).length,1);
}
console.log("ASK_ALPHA_TASK8_PASS: exact Starter/placement navigation EN/ES/RO, application-origin links, live catalog fail-closed (no price/availability), latent-demand truthfulness, local routing");
