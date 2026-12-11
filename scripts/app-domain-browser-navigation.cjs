"use strict";
// Task 13 (#571) owner launch directive: verify what a visitor actually sees and can click on the
// official hosts, in a real browser, desktop and mobile. Read-only: no forms are submitted, no
// credentials are used, no cookies are kept between pages, and sign-in stops at the IdP page.
//
//   node scripts/app-domain-browser-navigation.cjs --mode report|launch [--out dir]
//
// report: record the link matrix, banner and disabled-link state, fail only on hard exposure checks.
// launch: additionally require the owner's launch criteria (no blanket preview banner, no disabled
//         navigation, every visible link reaching a public page or the sign-in flow).
const assert = require("node:assert/strict");
const fs = require("node:fs/promises");
const path = require("node:path");

const APP = "https://app.alphacreativecontent.com";
const APEX = "https://alphacreativecontent.com";
const RAILWAY = "https://bliss-bot-production-5eb8.up.railway.app";
const IDP_HOST = "giujjtscdvtpyjpnceag.supabase.co";
const OFFICIAL_HOSTS = new Set([new URL(APP).host, new URL(APEX).host, "www.alphacreativecontent.com"]);
const START_PAGES = [
  [APP, "/"], [APP, "/advertiser-login.html"], [APP, "/creator-login.html"], [APP, "/services.html"],
  [APP, "/contact.html"], [APP, "/advertiser-registration.html"], [APP, "/join-creator.html"], [APEX, "/"],
];
const VIEWPORTS = { desktop: { width: 1440, height: 1000 }, mobile: { width: 390, height: 844 } };
const BANNER = /INTERFACE PREVIEW/i;

const REDIRECTS = new Set([301, 302, 303, 307, 308]);
const isProbeable = target => { const h = new URL(target).host; return OFFICIAL_HOSTS.has(h) || h === new URL(RAILWAY).host; };
// Pure classification, unit-tested offline. `location` is the final hop's Location (bounded official redirects
// are followed by the caller); a remaining redirect is classified by where it points.
function classify(target, status, location) {
  const u = new URL(target);
  if (!OFFICIAL_HOSTS.has(u.host) && u.host !== new URL(RAILWAY).host) return "external";
  if (u.host === new URL(RAILWAY).host) return "railway-host-link";
  if (status === 200) return "public";
  if (REDIRECTS.has(status) && location) {
    const l = new URL(location, target);
    if (l.host === IDP_HOST) return "sign-in";
    if (OFFICIAL_HOSTS.has(l.host)) return "redirect-official";
    return "redirect-foreign";
  }
  if (status === 401 || status === 403) return "protected";
  if (status === 503) return "closed";
  if (status === 404) return "missing";
  return `status-${status}`;
}
function launchProblems(page) {
  const problems = [];
  if (page.banner) problems.push("blanket INTERFACE PREVIEW banner shown");
  for (const l of page.links) {
    if (l.disabled) problems.push(`disabled link: "${l.text}" -> ${l.href ?? "(href removed)"}`);
    else if (["closed", "missing", "redirect-foreign", "railway-host-link"].includes(l.cls) || /^status-/.test(l.cls))
      problems.push(`visible link leads to ${l.cls}: "${l.text}" -> ${l.target}`);
  }
  return problems;
}
// Follow at most 3 redirects, and only while they stay on official hosts; returns the final hop.
async function followOfficial(get, target) {
  let url = target, hop = await get(url), hops = 0;
  while (REDIRECTS.has(hop.status) && hop.location && hops < 3) {
    const next = new URL(hop.location, url);
    if (!OFFICIAL_HOSTS.has(next.host)) break; // IdP or foreign: classify, never fetch
    url = next.href; hop = await get(url); hops++;
  }
  return { url, ...hop, hops };
}
module.exports = { classify, launchProblems, followOfficial, isProbeable, OFFICIAL_HOSTS };

async function main() {
  const args = Object.fromEntries(process.argv.slice(2).reduce((a, v, i, all) => (i % 2 ? a : [...a, [v.replace(/^--/, ""), all[i + 1]]]), []));
  const mode = args.mode ?? "report";
  if (!["report", "launch"].includes(mode)) throw new Error("--mode report|launch");
  const out = path.resolve(args.out ?? "BrowserEvidence/app-domain-navigation");
  await fs.mkdir(out, { recursive: true });
  const { chromium, request } = require("playwright");
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined });
  const api = await request.newContext({ maxRedirects: 0, userAgent: "agm-571-browser-navigation/1" });
  const statusCache = new Map();
  async function get(target) {
    if (!statusCache.has(target)) {
      const r = await api.get(target, { maxRedirects: 0, failOnStatusCode: false });
      statusCache.set(target, { status: r.status(), location: r.headers()["location"] ?? null });
    }
    return statusCache.get(target);
  }
  const probe = target => followOfficial(get, target);
  const report = { mode, at: new Date().toISOString(), pages: [], signIn: [], hardFailures: [], launchFailures: [] };
  for (const [vpName, viewport] of Object.entries(VIEWPORTS)) {
    for (const [origin, p] of START_PAGES) {
      const context = await browser.newContext({ viewport, userAgent: `agm-571-browser-navigation/1 (${vpName})` });
      const page = await context.newPage();
      const consoleErrors = [];
      page.on("console", m => { if (m.type() === "error") consoleErrors.push(m.text().slice(0, 160)); });
      const url = origin + p;
      const resp = await page.goto(url, { waitUntil: "networkidle", timeout: 30000 }).catch(e => ({ status: () => `error ${e.message.slice(0, 80)}` }));
      await page.waitForTimeout(600); // let preview-lock.js finish its fetch and DOM pass
      const snapshot = await page.evaluate(() => {
        const visible = el => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el);
          return r.width > 0 && r.height > 0 && s.visibility !== "hidden" && s.display !== "none"; };
        return {
          banner: document.body.innerText.slice(0, 4000),
          links: [...document.querySelectorAll("a")].filter(visible).map(a => ({
            text: (a.innerText || a.getAttribute("aria-label") || "").trim().replace(/\s+/g, " ").slice(0, 60),
            href: a.getAttribute("href"), abs: a.href || null,
            disabled: a.getAttribute("aria-disabled") === "true" || !a.hasAttribute("href"),
          })).filter(l => l.text || l.href),
          overflow: document.documentElement.scrollWidth > window.innerWidth + 1,
        };
      });
      const startStatus = typeof resp.status() === "number" ? resp.status() : 0;
      if (startStatus !== 200) report.hardFailures.push(`${url} [${vpName}] start page did not load (status ${resp.status()})`);
      const entry = { viewport: vpName, url, finalUrl: page.url(), status: resp.status(), banner: BANNER.test(snapshot.banner),
        overflowX: snapshot.overflow, consoleErrors, links: [] };
      for (const l of snapshot.links) {
        if (l.href && (l.href.startsWith("#") || /^(mailto|tel):/i.test(l.href))) continue;
        const link = { text: l.text, href: l.href, disabled: l.disabled };
        if (!l.disabled && l.abs) {
          const t = new URL(l.abs); t.hash = "";
          link.target = t.origin + t.pathname + (t.pathname.startsWith("/api/auth/login") ? t.search : "");
          if (!isProbeable(t.href)) { link.cls = "external"; entry.links.push(link); continue; } // never probe third parties
          const pr = await probe(t.href);
          link.status = pr.status; link.hops = pr.hops; link.final = new URL(pr.url).origin + new URL(pr.url).pathname;
          link.cls = classify(pr.url, pr.status, pr.location);
          if (link.cls === "redirect-foreign") report.hardFailures.push(`${url} [${vpName}] "${l.text}" redirects off-site`);
        }
        entry.links.push(link);
      }
      await page.screenshot({ path: path.join(out, `${vpName}-${new URL(url).host}${p.replace(/[^a-z0-9]+/gi, "_")}.png`), fullPage: false });
      report.pages.push(entry);
      for (const pr of launchProblems(entry)) report.launchFailures.push(`${url} [${vpName}] ${pr}`);
      if (entry.overflowX) report.launchFailures.push(`${url} [${vpName}] horizontal overflow`);
      await context.close();
    }
  }
  // Ask Alpha widget behaviour (AGM-UI-360-003) on both homepages, desktop and mobile. Never types or sends.
  report.widget = [];
  for (const origin of [APP, APEX]) for (const [vpName, viewport] of Object.entries(VIEWPORTS)) {
    const context = await browser.newContext({ viewport });
    const page = await context.newPage();
    await page.goto(origin + "/", { waitUntil: "domcontentloaded" });
    await page.waitForTimeout(1200);
    const w = { url: origin + "/", viewport: vpName };
    // AGM-UI-360-004 artwork: every homepage image under /assets/agx/ must load from this
    // origin and actually decode (a 200 with a broken or wrong-type body fails here).
    const art = await page.evaluate(async () => {
      const imgs = [...document.querySelectorAll("img")].filter(i => /\/assets\/agx\//.test(i.currentSrc || i.src));
      const rows = [];
      for (const img of imgs) {
        img.loading = "eager"; img.scrollIntoView({ block: "center", behavior: "instant" });
        let decoded = false; try { await Promise.race([img.decode(), new Promise((_, r) => setTimeout(r, 8000))]); decoded = true; } catch { decoded = false; }
        const u = new URL(img.currentSrc || img.src, location.href);
        rows.push({ ok: decoded && img.naturalWidth > 0 && u.origin === location.origin, fmt: (u.pathname.match(/\.(avif|webp)$/) || [, "other"])[1], alt: (img.alt || "").trim().length > 0 });
      }
      window.scrollTo({ top: 0, behavior: "instant" });
      return rows;
    });
    w.artwork = `${art.filter(r => r.ok).length}/${art.length}`;
    w.artworkFormats = [...new Set(art.map(r => r.fmt))].join("+") || "none";
    w.artworkAlt = art.every(r => r.alt);
    if (art.length === 0) report.hardFailures.push(`artwork ${origin}/ [${vpName}] no /assets/agx/ images found`);
    if (art.some(r => !r.ok)) report.hardFailures.push(`artwork ${origin}/ [${vpName}] ${art.length - art.filter(r => r.ok).length} image(s) failed to load or decode`);
    if (!w.artworkAlt) report.hardFailures.push(`artwork ${origin}/ [${vpName}] image without alt text`);
    const launcher = page.locator("[data-ask-alpha-widget] .ask-alpha-launcher");
    w.present = await launcher.count() > 0 && await launcher.first().isVisible();
    if (w.present) {
      const before = await page.evaluate(() => ({
        expanded: document.querySelector(".ask-alpha-launcher").getAttribute("aria-expanded"),
        dialogHidden: document.querySelector(".ask-alpha-dialog").hidden,
        ai: document.querySelector("[data-ask-alpha-widget]").dataset.askAlphaAi,
        mode: document.querySelector("#ask-alpha-mode")?.textContent?.trim() ?? "",
        badge: [...document.querySelectorAll("[data-ask-alpha-widget] [class*=unread], [data-ask-alpha-widget] [class*=badge]")]
          .some(e => /\d/.test(e.textContent)) }));
      w.startsCollapsed = before.expanded === "false" && before.dialogHidden === true;
      w.truthfulMode = before.ai === "true" || /no live ai/i.test(before.mode);
      w.noInventedUnread = !before.badge;
      await launcher.first().click();
      await page.waitForTimeout(400);
      const opened = await page.evaluate(() => {
        const d = document.querySelector(".ask-alpha-dialog"), r = d.getBoundingClientRect();
        return { expanded: document.querySelector(".ask-alpha-launcher").getAttribute("aria-expanded"), hidden: d.hidden,
          focusInside: document.querySelector("[data-ask-alpha-widget]").contains(document.activeElement),
          heightRatio: r.height / window.innerHeight, overflowX: document.documentElement.scrollWidth > window.innerWidth + 1,
          inViewport: r.left >= -1 && r.right <= window.innerWidth + 1 && r.bottom <= window.innerHeight + 1 };
      });
      w.opens = opened.expanded === "true" && opened.hidden === false;
      w.focusMovesIn = opened.focusInside;
      w.panelInViewport = opened.inViewport && !opened.overflowX;
      if (vpName === "mobile") w.mobileSheet = opened.heightRatio >= 0.8;
      await page.screenshot({ path: path.join(out, `widget-open-${vpName}-${new URL(origin).host}.png`) });
      await page.keyboard.press("Escape");
      await page.waitForTimeout(300);
      const closed = await page.evaluate(() => ({ hidden: document.querySelector(".ask-alpha-dialog").hidden,
        focusOnLauncher: document.activeElement === document.querySelector(".ask-alpha-launcher") }));
      w.escapeCloses = closed.hidden === true;
      w.focusReturns = closed.focusOnLauncher;
      const checks = ["startsCollapsed", "truthfulMode", "noInventedUnread", "opens", "focusMovesIn", "panelInViewport", "escapeCloses", "focusReturns"]
        .concat(vpName === "mobile" ? ["mobileSheet"] : []);
      for (const c of checks) if (w[c] !== true) report.hardFailures.push(`widget ${origin}/ [${vpName}] ${c} failed`);
    } else report.launchFailures.push(`widget ${origin}/ [${vpName}] launcher not visible`);
    report.widget.push(w);
    await context.close();
  }
  // Ask Alpha must never cover sign-in controls.
  for (const p of ["/advertiser-login.html", "/creator-login.html"]) for (const [vpName, viewport] of Object.entries(VIEWPORTS)) {
    const context = await browser.newContext({ viewport });
    const page = await context.newPage();
    await page.goto(APP + p, { waitUntil: "domcontentloaded" });
    await page.waitForTimeout(800);
    const covered = await page.evaluate(() => {
      const a = document.querySelector('a[href*="/api/auth/login"]'); if (!a) return "no-signin";
      // Pages use CSS smooth scrolling; measure only after an instant scroll, and never
      // report a point outside the viewport (elementFromPoint returns null) as "covered".
      a.scrollIntoView({ block: "center", behavior: "instant" });
      const r = a.getBoundingClientRect(); const x = r.left + r.width / 2, y = r.top + r.height / 2;
      if (r.width === 0 || r.height === 0) return "not-rendered";
      if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) return "offscreen";
      const top = document.elementFromPoint(x, y);
      return top && (top === a || a.contains(top)) ? "clear" : "covered";
    });
    if (covered !== "clear") report.hardFailures.push(`${APP}${p} [${vpName}] sign-in control is ${covered}`);
    report.widget.push({ url: APP + p, viewport: vpName, signInControl: covered });
    await context.close();
  }

  // Sign-in click-through: follow to the credential page and stop there; never type credentials.
  for (const [p, label] of [["/advertiser-login.html", "advertiser"], ["/creator-login.html", "creator"]]) {
    const context = await browser.newContext({ viewport: VIEWPORTS.desktop });
    const page = await context.newPage();
    await page.goto(APP + p, { waitUntil: "networkidle" });
    await page.waitForTimeout(600);
    const signIn = page.locator('a[href^="/api/auth/login"]').first();
    const result = { flow: label, found: await signIn.count() > 0 };
    if (result.found) {
      const [req] = await Promise.all([
        page.waitForRequest(r => new URL(r.url()).host === IDP_HOST, { timeout: 15000 }).catch(() => null),
        signIn.click(),
      ]);
      if (req) {
        const u = new URL(req.url());
        result.idpHost = u.host; result.idpPath = u.pathname;
        result.redirectUri = u.searchParams.get("redirect_uri");
        result.pkce = u.searchParams.get("code_challenge_method");
        // The IdP's next hop is the page where customers type their password. It must be the official
        // app host, never a platform hostname. Record host + path only (never the query).
        const cred = await page.waitForURL(x => x.searchParams.has("authorization_id"), { timeout: 20000 })
          .then(() => new URL(page.url())).catch(() => null);
        result.credentialPage = cred ? cred.host + cred.pathname : null;
      }
      await page.goto("about:blank");
    }
    result.ok = result.found && result.idpHost === IDP_HOST && result.redirectUri === `${APP}/signin-oidc` && result.pkce === "S256"
      && [`${new URL(APP).host}/oauth-consent.html`, `${new URL(APP).host}/login.html`].includes(result.credentialPage);
    if (!result.ok) report.hardFailures.push(`sign-in ${label}: ${JSON.stringify(result)}`);
    report.signIn.push(result);
    await context.close();
  }
  await browser.close(); await api.dispose();
  await fs.writeFile(path.join(out, "navigation-report.json"), JSON.stringify(report, null, 2));
  const links = report.pages.flatMap(pg => pg.links);
  console.log(`pages=${report.pages.length} links=${links.length} disabled=${links.filter(l => l.disabled).length} ` +
    `banner_pages=${report.pages.filter(pg => pg.banner).length} hard_failures=${report.hardFailures.length} launch_failures=${report.launchFailures.length}`);
  for (const f of report.hardFailures) console.log(`HARD ${f}`);
  for (const f of report.launchFailures) console.log(`${mode === "launch" ? "FAIL" : "NOTE"} ${f}`);
  for (const w of report.widget) console.log(`WIDGET ${w.url} ${w.viewport} ` + Object.entries(w).filter(([k]) => !["url", "viewport"].includes(k)).map(([k, v]) => `${k}=${v}`).join(" "));
  for (const s of report.signIn) console.log(`SIGNIN ${s.flow} ok=${s.ok} idp=${s.idpHost ?? "-"} redirect_uri=${s.redirectUri ?? "-"} pkce=${s.pkce ?? "-"} credential_page=${s.credentialPage ?? "-"}`);
  const failed = report.hardFailures.length > 0 || (mode === "launch" && report.launchFailures.length > 0);
  process.exitCode = failed ? 1 : 0;
}
if (require.main === module) main().catch(e => { console.error(e); process.exitCode = 1; });
