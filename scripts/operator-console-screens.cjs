"use strict";
// AGM-UI-360 visual and functional check of the operator console shell. Local only: serves
// frontend/public on loopback and stubs ONLY /api/auth/session (anonymous or a signed-in operator);
// every other /api call answers 503 like the closed release would. No production, data or credentials.
// Screenshots force-show hidden panels so the layout of every panel can be reviewed ("layout fixture").
const http = require("node:http");
const fs = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");
const { chromium } = require("playwright");

const root = path.resolve(__dirname, "../frontend/public");
const out = path.resolve(process.argv[2] || "BrowserEvidence/operator-console");
const PAGES = ["/staff-creative-preparation.html", "/advertiser-operator-review.html",
  "/creator-operator-review.html", "/internal-academy-assessment.html"];
const VIEWPORTS = { desktop: [1440, 1000], tablet: [768, 1024], mobile: [390, 844] };
const TYPES = { ".html": "text/html", ".js": "text/javascript", ".css": "text/css", ".svg": "image/svg+xml", ".ico": "image/x-icon",
  ".png": "image/png", ".jpg": "image/jpeg", ".json": "application/json" };

function server(signedIn) {
  return http.createServer((req, res) => {
    const url = new URL(req.url, "http://x");
    if (url.pathname === "/api/auth/session") {
      res.writeHead(200, { "content-type": "application/json" });
      return res.end(JSON.stringify(signedIn
        ? { authenticationEnabled: true, isAuthenticated: true, accessAllowed: true, roles: ["bliss.operator"], canWrite: true, canReview: true, csrfToken: "fixture-token-not-a-secret" }
        : { authenticationEnabled: true, isAuthenticated: false, accessAllowed: false, roles: [], canWrite: false, canReview: false }));
    }
    if (url.pathname.startsWith("/api/") || url.pathname === "/preview-status") { res.writeHead(503); return res.end("{}"); }
    const file = path.join(root, path.normalize(url.pathname).replace(/^([/\\])+/, ""));
    if (!file.startsWith(root) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) { res.writeHead(404); return res.end(); }
    res.writeHead(200, { "content-type": TYPES[path.extname(file)] || "application/octet-stream" });
    fs.createReadStream(file).pipe(res);
  });
}

(async () => {
  fs.mkdirSync(out, { recursive: true });
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined });
  const results = [];
  for (const signedIn of [false, true]) {
    const srv = server(signedIn); await new Promise(r => srv.listen(0, "127.0.0.1", r));
    const base = `http://127.0.0.1:${srv.address().port}`;
    for (const p of PAGES) for (const [vp, [w, h]] of Object.entries(VIEWPORTS)) {
      const context = await browser.newContext({ viewport: { width: w, height: h } });
      const page = await context.newPage();
      const errors = [];
      page.on("pageerror", e => errors.push(String(e.message).slice(0, 120)));
      await page.goto(base + p, { waitUntil: "networkidle" });
      await page.waitForSelector(".op-bar", { timeout: 5000 });
      await page.waitForFunction(() => !/Checking session/.test(document.querySelector(".op-session")?.textContent || ""), null, { timeout: 5000 });
      const state = await page.evaluate(() => ({
        session: document.querySelector(".op-bar")?.dataset.session,
        signIn: !!document.querySelector('.op-actions a[href^="/api/auth/login?returnUrl="]'),
        signOut: !!document.querySelector(".op-actions button"),
        current: document.querySelector('.op-switcher a[aria-current="page"]')?.getAttribute("href"),
        navEntries: document.querySelectorAll(".op-sections li").length,
        hasLayout: !!document.querySelector(".op-layout > main"),
      }));
      // Force-show every panel for a layout review; the navigator must follow (MutationObserver).
      await page.evaluate(() => document.querySelectorAll("main [hidden]").forEach(e => e.removeAttribute("hidden")));
      await page.waitForTimeout(150);
      const after = await page.evaluate(() => ({
        visibleEntries: [...document.querySelectorAll(".op-sections li")].filter(li => !li.hidden).length,
        overflowX: document.documentElement.scrollWidth > window.innerWidth + 1,
      }));
      if (vp === "mobile" && state.navEntries) {
        await page.click(".op-sections-toggle");
        const open = await page.evaluate(() => document.querySelector(".op-sections")?.classList.contains("open"));
        assert.ok(open, `${p} mobile toggle opens the navigator`);
        await page.click(".op-sections-toggle");
      }
      const name = `${signedIn ? "operator" : "anonymous"}-${vp}-${p.replace(/[^a-z]+/g, "_")}.png`;
      await page.screenshot({ path: path.join(out, name), fullPage: vp !== "mobile" });
      results.push({ page: p, viewport: vp, signedIn, ...state, ...after, errors });
      assert.equal(state.current, p, `${p} marks itself current in the switcher`);
      assert.equal(state.session, signedIn ? "signed-in" : "anonymous", `${p} session state`);
      assert.equal(state.signOut, signedIn, `${p} sign-out only when signed in`);
      assert.equal(state.signIn, !signedIn, `${p} sign-in only when anonymous`);
      assert.equal(after.overflowX, false, `${p} ${vp} has no horizontal overflow`);
      // Page errors are recorded, not asserted: the consoles' own scripts meet stubbed 503s here.
      if (state.navEntries) assert.ok(state.hasLayout && after.visibleEntries >= 2, `${p} navigator follows unhidden panels`);
      await context.close();
    }
    srv.close();
  }
  await browser.close();
  fs.writeFileSync(path.join(out, "operator-console-report.json"), JSON.stringify(results, null, 2));
  for (const r of results) console.log(`PASS ${r.signedIn ? "operator " : "anonymous"} ${r.viewport.padEnd(7)} ${r.page} nav=${r.navEntries}→${r.visibleEntries} page_errors=${r.errors.length}`);
  console.log(`OPERATOR_CONSOLE_SHELL_PASS ${results.length} views`);
})().catch(e => { console.error(e); process.exitCode = 1; });
