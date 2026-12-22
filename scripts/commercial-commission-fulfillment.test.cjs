"use strict";
// Fictional, dependency-free regression harness for the commission-aware desk and read-only fulfillment.
// Run with: node scripts/commercial-commission-fulfillment.test.cjs
// No network requests, browser launches, or live payment actions.
const assert = (x, message) => { if (!x) throw Error(message); };
const equal = (a, b, message) => assert(JSON.stringify(a) === JSON.stringify(b), message);
async function run(c, desk, {cryptoImpl, executeDesk, html, yieldTick = () => Promise.resolve(), clone = x => JSON.parse(JSON.stringify(x))}) {
  let passed = 0;
  const check = async (name, fn) => { try { await fn(); passed++; } catch (e) { throw Error(name + ": " + e.message); } };
  const rejects = async fn => { let failed = false; try { await fn(); } catch { failed = true; } assert(failed, "expected refusal"); };
  const id = "12345678-1234-1234-1234-123456789abc", key = "abcdefab-1234-1234-1234-abcdefabcdef";
  const baseInput = {quoteId: id, marginBasisPoints: 0, commissionBasisPoints: 2000, taxJurisdiction: "ES",
    taxBasisPoints: 1000, taxSourceReference: "synthetic:review", taxVerified: true, validDays: 2};
  const terms = {schema:"alpha.custom-quote-terms/v1", scope:"SINGLE_PLACEMENT_ONLY", orderReference:"FICTIONAL",
    offerVersion:1, currency:"EUR", servicesMinor:10000, taxMinor:1000, totalMinor:11000,
    taxJurisdiction:"ES", taxBasisPoints:1000, validDays:2, agreementOnly:true,paymentInstructionsIncluded:false,
    lines:[{kind:"CREATOR_PLACEMENT",description:"Synthetic placement"}]};
  const termsJson = JSON.stringify(terms);
  const p = {quoteId:id, status:"READY", issuable:true, previewSha256:"a".repeat(64), termsJson,
    termsSha256:await desk.sha256(termsJson,cryptoImpl), informationRequired:[], issuanceBlockers:[],
    offerVersion:1, currency:"EUR", subtotalMinor:10000, marginMinor:0,taxMinor:1000,totalMinor:11000,
    offered:false,shownToCustomer:false,paymentInitiated:false,scope:terms.scope,customerBudget:"WITHIN_BUDGET",
    costs:[{kind:"CREATOR_PLACEMENT",description:"Synthetic placement",amountMinor:10000,evidence:"fictional"}],
    commission:{requestedBasisPoints:2000,alphaMinor:2000,creatorMinor:8000,
    placements:[{placementMinor:10000,alphaMinor:2000,creatorMinor:8000}]}};
  const staff = {authenticationEnabled:true,isAuthenticated:true,roles:["bliss.operator"],
    email:"synthetic@example.invalid",csrfToken:"synthetic-token"};
  const response = body => ({ok:true,status:200,json:async()=>clone(body)});
  const stages = ["IN_PRODUCTION","PRODUCTION_ON_HOLD","DELIVERED","COMPLETED"];
  const markets = ["EUR","EUR","EUR","RON","COP","DOP","PHP","MYR"];
  for (let i=0;i<markets.length;i++) for (const stage of stages) {
    const currency=markets[i], o={offerId:key,quoteId:id,offerDigest:"b".repeat(64),termsSha256:"a".repeat(64),
      state:"ACCEPTED",offerVersion:1,currentVersion:1,orderReference:"FICTIONAL",amountMinor:11000,currency,
      issuedAt:"2026-12-11T00:00:00Z",expiresAt:"2026-12-13T00:00:00Z",acceptedAt:"2026-12-11T00:00:01Z",
      terms:{...terms,currency},fulfillment:{stage,nextStep:"Read evidence",nextActor:stage==="DELIVERED"?"CUSTOMER":stage==="COMPLETED"?"NONE":"ALPHA",
        productionAuthorized:false,deliveredArtifactSha256:stage==="DELIVERED"?"d".repeat(64):null},
      capabilities:{acceptOffer:false,startCheckout:false,resumeCheckout:false,acceptDelivery:stage==="DELIVERED"}};
    await check(i+" "+stage+" advertiser readback",()=>equal(c.offerProblem(o),null,"stage rejected"));
    await check(i+" "+stage+" checkout disabled",()=>assert(c.checkoutProblem(o,Date.parse("2026-12-12")),"checkout permitted"));
    for(const cap of ["acceptOffer","startCheckout","resumeCheckout"])await check(i+" "+stage+" contradictory "+cap,()=>{
      assert(c.offerProblem({...o,capabilities:{...o.capabilities,[cap]:true}}),"contradictory capability accepted");
    });
    await check(i+" "+stage+" adapter refuses customer mutations",async()=>{
      let writes=0;
      const a=c.createAdapter({advertiserId:id,fetchImpl:async(path,opt)=>{
        if(opt.method==="POST") writes++;
        return response(path==="/api/auth/session"?staff:path==="/api/advertisers/me"?{advertiserId:id,authorityStatus:"VERIFIED"}:{items:[o],paymentInitiated:false});
      }});
      await a.list();
      await rejects(()=>a.accept(c.acceptanceBody(o,id)));
      await rejects(()=>a.checkout(o));
      equal(writes,0,"post-fulfillment mutation requested");
    });
    await check(i+" "+stage+" staff list readback",async()=>{
      let writes=0;
      const events=[{event:"BRIEF_RECORDED",artifactSha256:null},{event:"IN_PRODUCTION",artifactSha256:null}];
      if(stage==="PRODUCTION_ON_HOLD")events.push({event:"ON_HOLD",artifactSha256:null});
      if(["DELIVERED","COMPLETED"].includes(stage))events.push({event:"QA_PASSED",artifactSha256:"d".repeat(64)},{event:"DELIVERED",artifactSha256:"d".repeat(64)});
      if(stage==="COMPLETED")events.push({event:"CUSTOMER_ACCEPTED",artifactSha256:null});
      const order={...o,advertiserId:id,offerState:"ACCEPTED",capabilities:{reconcile:false,startProduction:false,resolvePaymentReview:false,recordProduction:stage!=="COMPLETED"},
        production:{orderId:key,events},
        payment:{available:true,attempts:[],observations:[]}};
      const a=c.createAdapter({fetchImpl:async(path,opt)=>{
        if(opt.method==="POST") writes++;
        return response(path==="/api/auth/session"?staff:{schema:"PRESENT",items:[order]});
      }});
      const recorded=(await a.orders()).items[0];
      equal(recorded.fulfillment.stage,stage,"staff stage mismatch");
      equal(recorded.production.events,events,"production history mismatch");
      equal(writes,0,"staff read wrote data");
    });
  }
  await check("explicit commission input",()=>equal(desk.inputProblem(baseInput),null,"valid input rejected"));
  for(const rate of [null,-1,0,0.5,1000,1999,2501,10000,10001,"2000",NaN,undefined]) {
    await check("invalid rate "+String(rate),async()=>{
      const x={...baseInput,commissionBasisPoints:rate};
      assert(desk.inputProblem(x),"invalid input accepted");
      let calls=0; const a=c.createAdapter({fetchImpl:async()=>{calls++;throw Error("unexpected fetch");}});
      await rejects(()=>a.preview(x)); await rejects(()=>a.issue({...x,idempotencyKey:key,previewSha256:p.previewSha256,termsReviewed:true}));
      equal(calls,0,"invalid request fetched");
    });
  }
  await check("zero legacy margin required",()=>assert(desk.inputProblem({...baseInput,marginBasisPoints:1}),"margin permitted"));
  await check("valid split and exact reviewed terms",async()=>equal(await desk.reviewTerms(p,baseInput,cryptoImpl),terms,"terms mismatch"));
  const badSplits=[null,{...p.commission,requestedBasisPoints:1999},{...p.commission,alphaMinor:2001},
    {...p.commission,creatorMinor:7999},{...p.commission,placements:[]},
    {...p.commission,placements:[{placementMinor:10000,alphaMinor:2001,creatorMinor:8000}]},
    {...p.commission,placements:[{placementMinor:9999,alphaMinor:2000,creatorMinor:7999}]},
    {...p.commission,placements:[{placementMinor:10000,alphaMinor:-1,creatorMinor:10001}]}];
  for(let i=0;i<badSplits.length;i++)await check("tampered split "+i,async()=>{
    const bad={...p,commission:badSplits[i]};
    await rejects(()=>desk.reviewTerms(bad,baseInput,cryptoImpl));
    const a=c.createAdapter({fetchImpl:async(path)=>response(path==="/api/auth/session"?staff:bad)});
    await rejects(()=>a.preview(baseInput));
  });
  await check("cost subtotal mismatch",async()=>rejects(()=>desk.reviewTerms({...p,costs:[{...p.costs[0],amountMinor:9999}]},baseInput,cryptoImpl)));
  await check("original bytes checked",async()=>rejects(()=>desk.reviewTerms({...p,termsJson:termsJson+" "},baseInput,cryptoImpl)));
  await check("lost response preserves exact commission and key",async()=>{
    const entries=new Map(),storage={getItem:k=>entries.get(k)||null,setItem:(k,v)=>entries.set(k,v),removeItem:k=>entries.delete(k)};
    let sent;
    let session=desk.createIssuanceSession({adapter:{issue:async b=>{sent=clone(b);throw Error("lost");}},storage,storageKey:"fake",newKey:()=>key});
    await rejects(()=>session.submit({input:baseInput,preview:p,reviewed:true,cryptoImpl}));
    const before=entries.get("fake");
    session=desk.createIssuanceSession({adapter:{issue:async b=>{equal(b,sent,"replay differs");return {offerId:key};}},storage,storageKey:"fake",newKey:()=>{throw Error("key rotated");}});
    await session.submit({input:{...baseInput,commissionBasisPoints:2250},retryConfirmed:true});
    equal(sent.commissionBasisPoints,2000,"rate changed");equal(sent.idempotencyKey,key,"key changed");equal(entries.get("fake"),before,"stored request changed");
  });
  await check("legacy stored request replays without commission upgrade",async()=>{
    const old={...baseInput,marginBasisPoints:500,idempotencyKey:key,previewSha256:p.previewSha256,termsReviewed:true};
    delete old.commissionBasisPoints;
    let saved=JSON.stringify(old);
    const storage={getItem:()=>saved,setItem:(k,v)=>{saved=v;}};
    const s=desk.createIssuanceSession({adapter:{issue:async b=>{equal(b,old,"legacy request changed");return {};}},
      storage,storageKey:"legacy",newKey:()=>{throw Error("unexpected key");}});
    await s.submit({retryConfirmed:true});
    equal(saved,JSON.stringify(old),"legacy data upgraded");
  });
  await check("out-of-policy historical recovery remains frozen and refuses a replacement",async()=>{
    const old={...baseInput,commissionBasisPoints:1000,idempotencyKey:key,previewSha256:p.previewSha256,termsReviewed:true};
    const saved=JSON.stringify(old); let calls=0, writes=0, keys=0;
    const storage={getItem:()=>saved,setItem:()=>{writes++;},removeItem:()=>{writes++;}};
    let refused=false;
    try { desk.createIssuanceSession({adapter:{issue:async()=>{calls++;}},storage,storageKey:"historical",newKey:()=>{keys++;return key;}}); }
    catch(e) { refused=e.message.includes("do not start another issuance"); }
    assert(refused,"out-of-policy historical recovery not safely blocked");
    equal([calls,writes,keys],[0,0,0],"historical request mutated or dispatched");
    equal(storage.getItem(),saved,"historical bytes changed");
  });
  await check("staff form explicit commission and no default",()=>{
    const field=html.match(/<input id="desk-commission"[^>]*>/)?.[0];
    assert(field&&!field.includes("value=")&&field.includes("required"),"commission field has default or is absent");
    assert(field.includes('min="2000"')&&field.includes('max="2500"'),"owner bounds absent");
    assert(html.includes("commission split"),"commission consent absent");
  });
  // Run actual staff script with minimal DOM, fake HTTP, and identity-scoped session storage.
  await check("staff form event handlers and changed-input invalidation",async()=>{
    const entries=new Map(), nodes=new Map(), requests=[];
    class Node {
      constructor(id=""){this.id=id;this.value="";this.checked=false;this.disabled=false;this.hidden=false;this.children=[];this.events={};
        this.classList={toggle:(name,on)=>{this[name]=on;}};}
      addEventListener(name,fn){this.events[name]=fn;}
      append(n){this.children.push(n);}
      replaceChildren(){this.children=[];}
    }
    for(const match of html.matchAll(/id="([^"]+)"/g))nodes.set(match[1],new Node(match[1]));
    const el=id=>{const n=nodes.get(id);assert(n,"missing real HTML element "+id);return n;};
    for(const id of ["desk-tax-verified","desk-terms-reviewed","desk-retry-confirmed"])el(id).type="checkbox";
    const storage={getItem:k=>entries.get(k)||null,setItem:(k,v)=>entries.set(k,v),removeItem:k=>entries.delete(k)};
    let currentPreview=p;
    const fetchImpl=async(path,opt)=>{
      requests.push({path,opt});if(path==="/api/auth/session")return response(staff);
      if(path==="/api/internal/creative-readiness")return response({commercialConfiguration:{staffPreparation:true}});
      if(path==="/api/internal/custom-quote-desk/preview"){const body=JSON.parse(opt.body);
        equal(body.commissionBasisPoints,2000,"wrong submitted commission");equal(body.marginBasisPoints,0,"legacy margin sent");return response(currentPreview);}
      throw Error("unexpected request "+path);
    };
    const win={AlphaCommercial:{...c,createAdapter:opts=>c.createAdapter({...opts,fetchImpl})},
      AlphaCommercialDesk:{...desk,staffStorageKey:s=>desk.staffStorageKey(s,cryptoImpl),reviewTerms:(d,b)=>desk.reviewTerms(d,b,cryptoImpl)},
      sessionStorage:storage,addEventListener:()=>{}};
    executeDesk(win,{getElementById:el,createElement:()=>new Node()},fetchImpl);
    for(let i=0;i<100&&el("desk-workspace").hidden;i++)await yieldTick();
    assert(!el("desk-workspace").hidden,"not authorized in fake session");
    // Wait for staff identity recovery initialization.
    for(let i=0;i<100&&el("desk-access-refresh").disabled;i++)await yieldTick();
    assert(!el("desk-access-refresh").disabled,"staff initialization incomplete");
    for(const [id,value] of [["desk-quote-id",baseInput.quoteId],["desk-valid-days","2"],["desk-tax-jurisdiction","ES"],
      ["desk-tax-basis","1000"],["desk-tax-source",baseInput.taxSourceReference]])el(id).value=value;
    el("desk-tax-verified").checked=true;
    const submit=()=>el("commercial-preview-form").events.submit({preventDefault(){}});
    await submit(); equal(requests.filter(x=>x.opt.method==="POST").length,0,"blank rate fetched");
    el("desk-commission").value="2000";
    currentPreview={...p,commission:null};await submit();assert(el("desk-issue").disabled,"tampered split enabled issue");
    currentPreview=p;await submit();el("desk-terms-reviewed").checked=true;el("desk-terms-reviewed").events.change();
    assert(!el("desk-issue").disabled,"reviewed valid split did not enable issue");
    el("desk-commission").value="2001";el("commercial-preview-form").events.input();
    assert(el("desk-issue").disabled,"changed input retained issuance readiness");
  });
  return passed;
}
module.exports=run;
if(require.main===module){
  const fs=require("node:fs"),path=require("node:path"),{webcrypto}=require("node:crypto");
  const dir=path.join(__dirname,"../frontend/public"),c=require(path.join(dir,"commercial-quotes.js")),desk=require(path.join(dir,"commercial-desk-model.js"));
  const source=fs.readFileSync(path.join(dir,"commercial-desk.js"),"utf8");
  run(c,desk,{cryptoImpl:webcrypto,html:fs.readFileSync(path.join(dir,"commercial-desk.html"),"utf8"),
    yieldTick:()=>new Promise(setImmediate),executeDesk:(window,document,fetch)=>new Function("window","document","fetch",source)(window,document,fetch)})
    .then(n=>console.log(n+" isolated regression cases passed")).catch(e=>{console.error(e);process.exitCode=1;});
}
