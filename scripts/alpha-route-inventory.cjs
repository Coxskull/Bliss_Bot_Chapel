"use strict";
// P0 premium-UI route inventory (relay #575 8081449326 / 8081471946). Loopback only: serves frontend/public at / and
// frontend/operations at /operations, stubs ONLY /api/auth/session (signed-in admin fixture by default, or anonymous with
// --anonymous); every other /api call answers 503, so pages show their real empty/unavailable states. No production,
// data, credentials or provider calls. For every page and viewport it records page errors, horizontal overflow, whether
// the shared AGM tokens resolve, the brand mark, a level-1 heading, and a screenshot. Mission Control's 29 views are
// covered separately by scripts/mission-control-screens.cjs.
const http = require("node:http");
const fs = require("node:fs");
const path = require("node:path");
const { chromium } = require("playwright");

const pub = path.resolve(__dirname, "../frontend/public");
const ops = path.resolve(__dirname, "../frontend/operations");
const args = process.argv.slice(2);
const anonymous = args.includes("--anonymous");
const out = path.resolve(args.find(a => !a.startsWith("--")) || "BrowserEvidence/route-inventory");
const VIEWPORTS = { desktop: [1440, 1000], tablet: [768, 1024], mobile: [390, 844] };
const TYPES = { ".html": "text/html", ".js": "text/javascript", ".css": "text/css", ".svg": "image/svg+xml", ".ico": "image/x-icon",
  ".png": "image/png", ".jpg": "image/jpeg", ".json": "application/json", ".webp": "image/webp", ".avif": "image/avif",
  ".woff2": "font/woff2", ".mp4": "video/mp4" };

function send(res, file) {
  if (!fs.existsSync(file) || fs.statSync(file).isDirectory()) { res.writeHead(404); return res.end(); }
  res.writeHead(200, { "content-type": TYPES[path.extname(file)] || "application/octet-stream" });
  fs.createReadStream(file).pipe(res);
}
const session = anonymous
  ? { authenticationEnabled: true, isAuthenticated: false, accessAllowed: false, roles: [], canWrite: false, canReview: false, csrfToken: "fixture-token-not-a-secret" }
  : { authenticationEnabled: true, isAuthenticated: true, accessAllowed: true, roles: ["bliss.admin"], canWrite: true, canReview: true,
      csrfToken: "fixture-token-not-a-secret", name: "Fixture Admin" };
const server = http.createServer((req, res) => {
  const p = decodeURIComponent(new URL(req.url, "http://x").pathname);
  if (p === "/api/auth/session") { res.writeHead(200, { "content-type": "application/json" }); return res.end(JSON.stringify(session)); }
  if (p.startsWith("/api/") || p.startsWith("/health") || p === "/preview-status") { res.writeHead(503, { "content-type": "application/json" }); return res.end("{}"); }
  if (p === "/operations" || p === "/operations/") return send(res, path.join(ops, "index.html"));
  if (p.startsWith("/operations/")) {
    const f = path.join(ops, path.normalize(p.slice("/operations/".length)));
    return f.startsWith(ops) ? send(res, f) : (res.writeHead(404), res.end());
  }
  const f = path.join(pub, path.normalize(p).replace(/^([/\\])+/, ""));
  return f.startsWith(pub) ? send(res, f) : (res.writeHead(404), res.end());
});

const pages = fs.readdirSync(pub).filter(f => f.endsWith(".html")).sort().map(f => "/" + f).concat(["/operations"]);
const watchdog = setTimeout(() => { console.error("WATCHDOG: route inventory exceeded 600s"); process.exit(2); }, 600000);
(async () => {
  fs.mkdirSync(out, { recursive: true });
  await new Promise(r => server.listen(0, "127.0.0.1", r));
  const base = `http://127.0.0.1:${server.address().port}`;
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined });
  const rows = [];
  for (const [vp, [w, h]] of Object.entries(VIEWPORTS)) {
    const context = await browser.newContext({ viewport: { width: w, height: h } });
    for (const route of pages) {
      const page = await context.newPage();
      page.setDefaultTimeout(15000);
      page.on("dialog", d => d.dismiss().catch(() => {}));
      const errors = [];
      page.on("pageerror", e => errors.push(String(e.message).slice(0, 160)));
      let status = 0;
      try {
        const response = await page.goto(base + route, { waitUntil: "domcontentloaded" });
        status = response ? response.status() : 0;
        await page.waitForTimeout(900);
      } catch (e) { errors.push("NAVIGATION: " + String(e.message).slice(0, 120)); }
      const facts = await page.evaluate(() => {
        const doc = document.documentElement;
        const visible = el => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el); return r.width > 0 && r.height > 0 && s.visibility !== "hidden" && s.display !== "none"; };
        const h1 = [...document.querySelectorAll("h1")].find(visible);
        const brand = [...document.querySelectorAll("img")].some(img => visible(img) && /alpha|logo|agm/i.test((img.getAttribute("src") || "") + " " + (img.alt || "")));
        return {
          title: document.title,
          overflow: doc.scrollWidth > doc.clientWidth + 1,
          scrollWidth: doc.scrollWidth, clientWidth: doc.clientWidth,
          tokens: getComputedStyle(doc).getPropertyValue("--agm-navy").trim().toLowerCase() === "#071b33",
          brand, h1: h1 ? h1.textContent.trim().slice(0, 80) : "",
          lang: doc.getAttribute("lang") || "",
          // Concise-copy metrics (relay 8083195351): visible words and visible paragraphs over 200 characters.
          words: (document.body.innerText || "").split(/\s+/).filter(Boolean).length,
          longParagraphs: [...document.querySelectorAll("p, li, dd")].filter(el => visible(el) && el.textContent.trim().length > 200).length
        };
      }).catch(e => ({ evaluateError: String(e.message).slice(0, 120) }));
      const name = route === "/operations" ? "operations" : route.slice(1).replace(/\.html$/, "");
      await page.screenshot({ path: path.join(out, `${vp}-${name}.png`), fullPage: false }).catch(() => {});
      rows.push({ viewport: vp, route, status, errors, ...facts });
      console.log(`${vp.padEnd(7)} ${route.padEnd(36)} status=${status} errors=${errors.length} overflow=${facts.overflow} tokens=${facts.tokens} brand=${facts.brand} h1=${facts.h1 ? "yes" : "NO"}`);
      await page.close();
    }
    await context.close();
  }
  await browser.close(); server.close(); clearTimeout(watchdog);
  fs.writeFileSync(path.join(out, "route-inventory.json"), JSON.stringify({ anonymous, pages: pages.length, rows }, null, 2));
  const issues = rows.filter(r => r.status !== 200 || r.errors.length || r.overflow || !r.tokens || !r.h1);
  const md = ["| Viewport | Route | Status | Page errors | Overflow | Shared tokens | Brand mark | H1 |", "|---|---|---|---|---|---|---|---|",
    ...rows.map(r => `| ${r.viewport} | \`${r.route}\` | ${r.status} | ${r.errors.length} | ${r.overflow ? `yes (${r.scrollWidth}/${r.clientWidth})` : "no"} | ${r.tokens ? "yes" : "no"} | ${r.brand ? "yes" : "no"} | ${r.h1 ? "yes" : "no"} |`)];
  fs.writeFileSync(path.join(out, "route-inventory.md"), md.join("\n") + "\n");
  console.log(`ROUTE_INVENTORY ${rows.length} renders across ${pages.length} pages; ${issues.length} renders with at least one defect`);
})().catch(e => { console.error(e); process.exit(1); });
