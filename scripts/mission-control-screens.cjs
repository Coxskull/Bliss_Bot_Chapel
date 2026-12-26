"use strict";
// AGM-UI-360-003 Mission Control check. Loopback only: serves frontend/public at / and frontend/operations at
// /operations, stubs ONLY /api/auth/session (a signed-in admin fixture); every other /api call answers 503, so
// views show their real empty/unavailable states. No production, data, credentials or provider calls.
const http = require("node:http");
const fs = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");
const { chromium } = require("playwright");

const pub = path.resolve(__dirname, "../frontend/public");
const ops = path.resolve(__dirname, "../frontend/operations");
const out = path.resolve(process.argv[2] || "BrowserEvidence/mission-control");
const VIEWPORTS = { desktop: [1440, 1000], tablet: [768, 1024], mobile: [390, 844] };
const SHOTS = new Set(["overview", "creators", "matches", "economics", "catalog", "academy"]);
const TYPES = { ".html": "text/html", ".js": "text/javascript", ".css": "text/css", ".svg": "image/svg+xml", ".ico": "image/x-icon",
  ".png": "image/png", ".jpg": "image/jpeg", ".json": "application/json", ".webp": "image/webp", ".avif": "image/avif" };

function send(res, file) {
  if (!fs.existsSync(file) || fs.statSync(file).isDirectory()) { res.writeHead(404); return res.end(); }
  res.writeHead(200, { "content-type": TYPES[path.extname(file)] || "application/octet-stream" });
  fs.createReadStream(file).pipe(res);
}
const server = http.createServer((req, res) => {
  const url = new URL(req.url, "http://x");
  const p = decodeURIComponent(url.pathname);
  if (p === "/api/auth/session") {
    res.writeHead(200, { "content-type": "application/json" });
    return res.end(JSON.stringify({ authenticationEnabled: true, isAuthenticated: true, accessAllowed: true,
      roles: ["bliss.admin"], canWrite: true, canReview: true, csrfToken: "fixture-token-not-a-secret" }));
  }
  if (p.startsWith("/api/") || p.startsWith("/health") || p === "/preview-status") { res.writeHead(503, { "content-type": "application/json" }); return res.end("{}"); }
  if (p === "/operations" || p === "/operations/") return send(res, path.join(ops, "index.html"));
  if (p.startsWith("/operations/")) {
    const f = path.join(ops, path.normalize(p.slice("/operations/".length)));
    return f.startsWith(ops) ? send(res, f) : (res.writeHead(404), res.end());
  }
  const f = path.join(pub, path.normalize(p).replace(/^([/\\])+/, ""));
  return f.startsWith(pub) ? send(res, f) : (res.writeHead(404), res.end());
});

let last = "start";
const watchdog = setTimeout(() => { console.error(`WATCHDOG: no completion after 240s; last step: ${last}`); process.exit(2); }, 240000);
(async () => {
  fs.mkdirSync(out, { recursive: true });
  await new Promise(r => server.listen(0, "127.0.0.1", r));
  const base = `http://127.0.0.1:${server.address().port}`;
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined });
  const rows = [];
  for (const [vp, [w, h]] of Object.entries(VIEWPORTS)) {
    const context = await browser.newContext({ viewport: { width: w, height: h } });
    const page = await context.newPage();
    page.setDefaultTimeout(15000);
    page.on("dialog", d => d.dismiss().catch(() => {}));
    const errors = [];
    page.on("pageerror", e => errors.push(String(e.message).slice(0, 120)));
    last = `${vp} goto`; console.log(`… ${last}`);
    await page.goto(base + "/operations", { waitUntil: "domcontentloaded" });
    await page.waitForTimeout(1200); // the SPA may poll; never wait for network idle
    const views = await page.evaluate(() => [...document.querySelectorAll(".nav-item[data-view]")].map(a => a.dataset.view));
    assert.ok(views.length >= 20, `found ${views.length} Mission Control views`);
    // P0 departments: every department link is a same-origin page that exists in this checkout (Financial review is the
    // SPA built into the container image, so only its route is checked). Factory opens the production preparation page.
    const departments = await page.evaluate(() => [...document.querySelectorAll(".nav-item[data-department]")]
      .map(a => ({ id: a.dataset.department, href: a.getAttribute("href")})));
    assert.deepEqual(departments.map(d => d.id), ["planner", "academy", "academy-assessment", "factory", "handoff", "measurement",
      "commercial-desk", "financial-review", "ai-workspace"], `${vp}: department navigation`);
    for (const d of departments) {
      assert.ok(d.href.startsWith("/") && !d.href.startsWith("//"), `${vp} ${d.id}: same-origin link`);
      if (d.id === "financial-review") { assert.equal(d.href, "/operations/financial-review/"); continue; }
      assert.ok(fs.existsSync(path.join(pub, d.href)), `${vp} ${d.id}: ${d.href} exists in frontend/public`);
    }
    assert.equal(departments.find(d => d.id === "factory").href, "/staff-creative-preparation.html");
    const brandVars = await page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue("--agm-navy").trim());
    assert.equal(brandVars.toLowerCase(), "#071b33", "shared AGM-023 maritime tokens resolve inside Mission Control");
    // AGM-UI-360-004 hero artwork: decorative, decoded, and never on top of the overview actions.
    last = `${vp} hero-art`;
    const hero = await page.evaluate(async () => {
      const img = document.querySelector(".welcome-row .mc-hero-art img"); if (!img) return { present: false };
      let decoded = true; try { await img.decode(); } catch { decoded = false; }
      const pic = img.closest("picture");
      const clear = [...document.querySelectorAll(".welcome-row .quick-actions button, .welcome-row h2")].every(b => {
        b.scrollIntoView({ block: "center", behavior: "instant" });
        const r = b.getBoundingClientRect(); const t = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
        return !!t && (t === b || b.contains(t)); });
      return { present: true, decoded: decoded && img.naturalWidth > 0, decorative: img.alt === "" && pic.getAttribute("aria-hidden") === "true", clear };
    });
    assert.ok(hero.present && hero.decoded, `${vp}: Mission Control hero artwork decodes`);
    assert.ok(hero.decorative, `${vp}: hero artwork is decorative (empty alt, aria-hidden)`);
    assert.ok(hero.clear, `${vp}: hero artwork never covers the overview heading or actions`);
    console.log(`HERO ${vp} decoded=${hero.decoded} decorative=${hero.decorative} actionsClear=${hero.clear}`);
    // The check scrolls the inner layout; reload so view screenshots start from the top.
    await page.goto(base + "/operations", { waitUntil: "domcontentloaded" });
    await page.waitForTimeout(800);
    for (const view of views) {
      last = `${vp} ${view}`;
      await page.evaluate(v => { location.hash = "#/" + v; }, view);
      await page.waitForTimeout(250);
      const st = await page.evaluate(v => {
        const el = document.querySelector(`.view[data-view="${v}"], #${v}-view, [data-view-panel="${v}"]`);
        const active = document.querySelector(".view.active");
        return { activeId: active?.id || active?.dataset.view || null, hasActive: !!active,
          activeVisible: !!active && active.getBoundingClientRect().height > 0,
          overflowX: document.documentElement.scrollWidth > window.innerWidth + 1, matched: !!el,
          // Concise-copy metric (relay 8083195351): visible words in the active view.
          words: active ? (active.innerText || "").split(/\s+/).filter(Boolean).length : 0,
          culprits: document.documentElement.scrollWidth > window.innerWidth + 1
            ? [...(active || document.body).querySelectorAll("*")].filter(n => n.getBoundingClientRect().right > window.innerWidth + 1
                && n.getBoundingClientRect().width > 0)
              .sort((a, b) => b.getBoundingClientRect().right - a.getBoundingClientRect().right).slice(0, 3)
              .map(n => `${n.tagName.toLowerCase()}${n.id ? "#" + n.id : ""}${n.className && typeof n.className === "string" ? "." + n.className.trim().split(/\s+/).slice(0, 2).join(".") : ""} right=${Math.round(n.getBoundingClientRect().right)} w=${Math.round(n.getBoundingClientRect().width)}`)
            : [] };
      }, view);
      rows.push({ viewport: vp, view, ...st });
      assert.ok(st.hasActive && st.activeVisible, `${vp} ${view}: an active view renders`);
      if (st.overflowX) console.log(`OVERFLOW ${vp} ${view}: ${st.culprits.join(" | ")}`);
      if (SHOTS.has(view)) await page.screenshot({ path: path.join(out, `${vp}-${view}.png`), fullPage: false });
    }
    rows.push({ viewport: vp, pageErrors: errors.length });
    await context.close();
  }
  last = "close"; clearTimeout(watchdog);
  await browser.close(); server.close();
  fs.writeFileSync(path.join(out, "mission-control-report.json"), JSON.stringify(rows, null, 2));
  const views = rows.filter(r => r.view);
  for (const vp of Object.keys(VIEWPORTS)) {
    const r = views.filter(x => x.viewport === vp);
    console.log(`PASS ${vp.padEnd(7)} ${r.length} views rendered, overflow=${r.filter(x => x.overflowX).length}, page_errors=${rows.find(x => x.viewport === vp && x.pageErrors !== undefined).pageErrors}`);
  }
  const over = views.filter(x => x.overflowX);
  assert.equal(over.length, 0, `horizontal overflow in ${over.length} view renders: ${over.map(x => x.viewport + "/" + x.view).join(", ")}`);
  console.log(`MISSION_CONTROL_PREMIUM_PASS ${views.length} view renders`);
  process.exit(process.exitCode || 0);
})().catch(e => { console.error(`FAILED at ${last}:`, e.message); process.exit(1); });
