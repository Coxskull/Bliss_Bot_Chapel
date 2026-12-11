import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync, statSync } from "node:fs";

const read = path => readFileSync(new URL(`../${path}`, import.meta.url), "utf8");
const pages = ["frontend/public/global-media.html", "frontend/public/index.html"];
const allowlist = read("Bliss.Api/Runtime/PublicArtwork.cs");
const build = read("scripts/build-vercel-portal.mjs");

test("homepage artwork is local, published on both hosts and within the size budget", () => {
  for (const page of pages) {
    const html = read(page);
    const assets = [...new Set([...html.matchAll(/\/assets\/agx\/([a-z]+-\d+)\.(webp|avif)/g)].map(m => m[0]))];
    assert.ok(assets.length >= 14, `${page} uses responsive WebP and AVIF artwork`);
    for (const asset of assets) {
      const [, name, ext] = asset.match(/\/assets\/agx\/([a-z]+-\d+)\.(webp|avif)/);
      const size = statSync(new URL(`../frontend/public${asset}`, import.meta.url)).size;
      assert.ok(size > 0 && size <= 200_000, `${asset} is ${size} bytes`);
      assert.ok(allowlist.includes(`"${name}"`), `${name} is in the exact Railway allowlist`);
      assert.ok(build.includes(`'${name}'`) && ext, `${name} is copied to the Vercel portal`);
    }
    assert.doesNotMatch(html, /https?:\/\/[^"']+\.(webp|avif|png|jpe?g)/i, "no third-party image dependency");
  }
});

test("artwork has meaningful alt text, lazy cards, and an eager hero", () => {
  for (const page of pages) {
    const imgs = [...read(page).matchAll(/<img [^>]*src="\/assets\/agx\/[^"]+"[^>]*>/g)].map(m => m[0]);
    assert.equal(imgs.length, 7, `${page} has one globe and six card images`);
    for (const img of imgs) {
      assert.match(img, /alt="[^"]{20,}"/);
      assert.match(img, /width="\d+" height="\d+"/);
      if (img.includes("globe-")) assert.match(img, /fetchpriority="high"/);
      else assert.match(img, /loading="lazy"/);
    }
  }
  const css = read("frontend/public/alpha-brand-system.css");
  assert.match(css, /agx-globe-drift/);
  assert.match(css, /prefers-reduced-motion: reduce[\s\S]*animation: none !important/);
});

test("corporate Bliss Bot Chapel links open the official application", () => {
  const html = read("frontend/public/global-media.html");
  assert.match(html, /href="https:\/\/app\.alphacreativecontent\.com\/">Visit Bliss Bot Chapel/);
  assert.match(html, /<li><a href="https:\/\/app\.alphacreativecontent\.com\/">Bliss Bot Chapel<\/a><\/li>/);
});
