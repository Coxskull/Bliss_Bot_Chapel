import assert from "node:assert/strict";
import {readFileSync,existsSync} from "node:fs";
const read=p=>readFileSync(".vercel-portal/"+p,"utf8");
const robots=read("robots.txt"),sitemap=read("sitemap.xml");
assert.match(robots,/Sitemap: https:\/\/alphacreativecontent\.com\/sitemap\.xml/);
for(const p of ["index.html","services.html","join-advertiser.html"]){
 const html=read(p);
 const route=p==="index.html"?"/":"/"+p;
 assert.ok(html.includes('rel="canonical" href="https://alphacreativecontent.com'+route+'"'));
 assert.ok(html.includes('property="og:title"'));
 assert.ok(html.includes('property="og:description"'));
 assert.ok(html.includes('name="twitter:card"'));
}
const urls=[...sitemap.matchAll(/<loc>([^<]+)<\/loc>/g)].map(m=>new URL(m[1]));
assert.equal(urls.length,8);
for(const u of urls){
 assert.equal(u.origin,"https://alphacreativecontent.com");
 assert.ok(!u.search&&!u.hash&&!/operator|dashboard|login|registration|api\//.test(u.pathname));
 assert.ok(existsSync(".vercel-portal"+(u.pathname==="/"?"/index.html":u.pathname)));
}
assert.ok(!sitemap.includes("support-operator"));
console.log("ALPHA_COMMERCIAL_DISCOVERY_PASS");
