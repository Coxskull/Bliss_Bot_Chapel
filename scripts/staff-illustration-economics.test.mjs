import test from "node:test";
import assert from "node:assert/strict";
import vm from "node:vm";
import {readFileSync} from "node:fs";
const module={exports:{}};
vm.runInNewContext(readFileSync(new URL("../frontend/public/staff-illustration-economics.js",import.meta.url),"utf8"),{module});
const {calculate,models}=module.exports;
const defaults={volume:10000,reusePercent:85,draftPercent:90,draftMicroUsd:6500};
test("explicit scenario reconciles integer master counts and cost components",()=>{
 const r=calculate(defaults);
 assert.equal(r.reused,8500);assert.equal(r.masters,1500);assert.equal(r.low,1350);assert.equal(r.high,150);
 assert.equal(r.baselineMicroUsd,550000000);assert.equal(r.providerMicroUsd,17025000);
 assert.equal(r.savingsMicroUsd,532975000);assert.equal(r.masterShortfall,600);assert.equal(r.maxNewMasterOutputs,9900);
 assert.equal(r.estimated,true);assert.equal(r.authorization,false);
});
test("all six blueprint provider tier targets retained",()=>{
 assert.equal(models.length,6);
 assert.equal(models.map(x=>x.id).join(","),"flare-low,flare-medium-batch,reve,recraft,flux-klein,sunburst-high");
});
test("all reuse and zero reuse; composition counted separately; premium counts exact",()=>{
 const a=calculate({...defaults,reusePercent:100,composeMicroUsd:100});
 assert.equal(a.masters,0);assert.equal(a.providerMicroUsd,0);assert.equal(a.totalMicroUsd,1000000);
 const b=calculate({...defaults,reusePercent:0,draftPercent:0});
 assert.equal(b.high,10000);assert.equal(b.reductionPercent,0);
 const c=calculate({...defaults,volume:7,reusePercent:85,draftPercent:90});
 assert.equal(c.reused+c.masters,7);assert.equal(c.low+c.high,c.masters);
});
test("invalid or unauthorized quota assumptions rejected",()=>{
 for(const bad of [{volume:0},{reusePercent:101},{draftPercent:-1},{draftMicroUsd:NaN},{dailyLimit:31},{composeMicroUsd:-1},{volume:1.5}])assert.throws(()=>calculate({...defaults,...bad}),/INVALID_SCENARIO/);
});
