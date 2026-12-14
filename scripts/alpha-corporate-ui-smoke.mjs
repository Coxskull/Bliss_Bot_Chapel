import assert from "node:assert/strict";
import { readFileSync, existsSync } from "node:fs";
import { resolve, dirname } from "node:path";
import { fileURLToPath } from "node:url";
const root=resolve(dirname(fileURLToPath(import.meta.url)),"..");
const read=p=>readFileSync(resolve(root,p),"utf8");
const pub=".vercel-portal/";
const css=read(pub+"alpha-brand-system.css");
assert.match(css,/--agm-navy:\s*#071b33/);
assert.match(css,/--agm-gold:\s*#d4af37/);
// AGM-023 maritime design tokens (owner #575 7676001214).
for (const [token, value] of [["royal","#12365a"],["champagne","#e8d39a"],["ivory","#f5f3ed"]])
  assert.match(css,new RegExp(`--agm-${token}:\\s*${value}`));
assert.match(css,/--agm-radius-md/);
assert.match(css,/\.agm-app-shell/);
assert.match(css,/\.agm-table/);
assert.match(css,/prefers-reduced-motion:\s*reduce/);
assert.match(css,/alpha-global-media-logo\.svg/);
const shell=read(pub+"bliss-ui.css");
for(const token of ["navy","navy-mid","gold","gold-deep","gold-light","paper","white","text","muted","line","shadow","font","logo"]){
  const pattern=new RegExp("--agm-"+token+":\\s*([^;]+);");
  assert.equal(shell.match(pattern)?.[1],css.match(pattern)?.[1],"standalone shell token: "+token);
}
const asset=read(pub+"assets/alpha-global-media-logo.svg");
const encoded=asset.match(/data:image\/webp;base64,([A-Za-z0-9+/=]+)"/)?.[1];
assert.ok(encoded,"supplied wordmark must be embedded");
const image=Buffer.from(encoded,"base64");
assert.equal(image.length,2790);
assert.equal(image.subarray(0,4).toString(),"RIFF");
assert.equal(image.subarray(8,12).toString(),"WEBP");
const page=read(pub+"index.html");
for(const id of ["corporate-services-title","markets-title","ask-alpha","join-alpha","workspaces","journey"])assert.ok(page.includes('id="'+id+'"'),id);
for(const name of ["Bliss Bot Chapel","Fishing Fleet","The Wedding Planner","Creative Academy"])assert.ok(page.includes(name),name);
for(const city of ["Manila","Kuala Lumpur","Medellín","Santo Domingo","Bucharest","Madrid","Lisbon","Vilnius"])assert.ok(page.includes(city),city);
assert.match(page,/Not campaign performance or a guarantee/);
for(const name of ["global-media.css","alpha-intake.css"])assert.match(read(pub+name),/@import url\("\/alpha-brand-system\.css"\)/);
for(const path of ["frontend/public/wedding-planner.css","frontend/public/brand-intake.css","frontend/public/creator-dashboard.css","frontend/operations/app.css"])assert.match(read(path),/@import url\("\/alpha-brand-system\.css"\)/);
for(const name of ["creator-dashboard.html","advertiser-dashboard.html","brand-intake.html","ai-workspace.html","production.html","operations/index.html"])assert.ok(!existsSync(resolve(root,pub+name)),"protected route not published: "+name);
for (const [token, canonical] of [["ink", "navy"], ["ink-2", "royal"], ["panel", "navy"], ["text", "ivory"], ["gold", "gold"], ["gold-soft", "champagne"]])
  assert.match(css, new RegExp(`--agx-${token}:\\s*var\\(--agm-${canonical}\\)`), `public alias: ${token}`);
for (const selector of [".agx-btn--gold", ".agx-header nav a.agx-btn--gold"]) {
  const rule = css.match(new RegExp(`body\\.agm-cinematic ${selector.replaceAll(".", "\\.")} \\{([^}]+)\\}`))?.[1];
  assert.ok(rule, `gold label rule: ${selector}`);
  assert.match(rule, /color:\s*var\(--agm-navy\)/);
  assert.match(rule, /-webkit-text-fill-color:\s*var\(--agm-navy\)/);
}
assert.ok(!css.includes("color: transparent; text-shadow:"), "labels cannot depend on text shadows");
assert.match(css, /-webkit-text-fill-color:\s*var\(--agm-navy\)/);
assert.match(css, /-webkit-text-fill-color:\s*ButtonText/);
assert.match(css, /\.agx-header nav > a\[aria-current="page"\]/);
assert.match(css, /\.menu-button:is\(:hover, \[aria-expanded="true"\]\)/);
assert.match(css, /\.agx-btn:disabled[^}]*opacity:\s*1/);
assert.match(css, /body\.agm-cinematic \.ask-alpha-widget \.ask-alpha-dialog[^}]*var\(--agm-royal\)[^}]*var\(--agm-navy\)/);
assert.match(css, /body\.agm-cinematic > footer[^}]*background:\s*var\(--agx-ink\)/);
for (const file of ["frontend/public/global-media.html", "frontend/public/index.html"]) {
  const html = read(file);
  assert.match(html, /name="theme-color" content="#071b33"/);
  assert.match(html, /name="color-scheme" content="dark"/);
  assert.match(html, /data-ask-alpha-ai="false"/);
  assert.match(html, /id="ask-alpha-ai-consent-panel" hidden/);
}
function luminance(hex) {
  const channels = hex.match(/[a-f\d]{2}/gi).map(value => {
    const channel = parseInt(value, 16) / 255;
    return channel <= .04045 ? channel / 12.92 : ((channel + .055) / 1.055) ** 2.4;
  });
  return channels[0] * .2126 + channels[1] * .7152 + channels[2] * .0722;
}
function contrast(foreground, background) {
  const values = [luminance(foreground), luminance(background)].sort((a, b) => b - a);
  return (values[0] + .05) / (values[1] + .05);
}
for (const background of ["#071b33", "#12365a"]) {
  for (const foreground of ["#d4af37", "#e8d39a", "#f5f3ed", "#b4c2d8"])
    assert.ok(contrast(foreground, background) >= 4.5, `${foreground} on ${background}: normal text AA`);
  assert.ok(contrast("#8fa0b5", background) >= 3, `control border on ${background}: AA`);
}
for (const background of ["#d4af37", "#e8d39a", "#f5f3ed"])
  assert.ok(contrast("#071b33", background) >= 4.5, `navy label on ${background}: normal text AA`);
console.log("ALPHA_PUBLIC_PALETTE_PASS — canonical public aliases, opaque labels, states, consent and AA token pairs");
console.log("ALPHA_CORPORATE_UI_STATIC_PASS — shared logo, palette, public sections and protected publishing boundaries");
