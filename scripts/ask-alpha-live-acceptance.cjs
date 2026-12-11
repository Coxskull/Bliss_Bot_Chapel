#!/usr/bin/env node
// AGM-ASK-ALPHA-PUBLIC-001 bounded live acceptance (owner-authorized, #571).
// Uses the REAL Ask Alpha widget on each official homepage, exactly like a visitor:
//   1. consent unchecked  -> guided answer, NO gateway request;
//   2. explicit human-help -> local answer, NO gateway request;
//   3. ONE ordinary consented question -> must reach the gateway once and return ANSWERED + receipt.
// Hard cap: at most ONE ask_alpha gateway POST per origin and MAX_PROVIDER_POSTS per run; any further
// gateway request (or any non-ask_alpha action, e.g. images) is aborted in the browser before it leaves.
// No credentials, no contact data, no forms, no illustration, no retries.
"use strict";
const fs = require("node:fs");
const path = require("node:path");
const { chromium } = require("playwright");

const ORIGINS = ["https://app.alphacreativecontent.com", "https://alphacreativecontent.com"];
const GATEWAY = "https://bkutbglzivfdnoerigyb.supabase.co/functions/v1/alpha-public-intake";
const MAX_PROVIDER_POSTS = 2;
const QUESTION = "How does Bliss Bot Chapel help an advertiser and a creator plan a campaign together?";
const HUMAN = "Can I talk to a human?";
const UNCONSENTED = "What is Bliss Bot Chapel?";
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

const args = process.argv.slice(2);
const out = path.resolve(args[args.indexOf("--out") + 1] || "BrowserEvidence/ask-alpha-live");
const dryRun = args.includes("--dry-run-base");
const dryBase = dryRun ? args[args.indexOf("--dry-run-base") + 1] : null; // local fixture server only

function isGateway(url) { try { const u = new URL(url); return u.origin + u.pathname === GATEWAY; } catch { return false; } }
const sensitive = s => /[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}/i.test(s) || /(?:\+?\d[\s().-]?){8,}/.test(s);

(async () => {
  fs.mkdirSync(out, { recursive: true });
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined });
  const report = { startedAt: new Date().toISOString(), question: QUESTION, origins: [], failures: [], providerPosts: 0 };
  const watchdog = setTimeout(() => { console.error("WATCHDOG: 240s"); process.exit(2); }, 240000);

  for (const origin of (dryRun ? [dryBase] : ORIGINS)) {
    const r = { origin, gatewayRequests: [] };
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    const page = await context.newPage();
    let originPosts = 0;
    await page.route(u => isGateway(u.toString()), async route => {
      const req = route.request();
      if (req.method() === "OPTIONS") return route.continue();
      let body = {}; try { body = JSON.parse(req.postData() || "{}"); } catch { /* aborted below */ }
      const allowed = req.method() === "POST" && body.action === "ask_alpha" && originPosts < 1
        && report.providerPosts < MAX_PROVIDER_POSTS && body.ai_processing_consent === true && body.message === QUESTION;
      r.gatewayRequests.push({ action: body.action ?? null, allowed, consent: body.ai_processing_consent === true,
        historyTurns: Array.isArray(body.history) ? body.history.length : null });
      if (!allowed) return route.abort("blockedbyclient");
      originPosts++; report.providerPosts++;
      // Local dry run never reaches production: answer with a fixture instead.
      if (dryRun) return route.fulfill({ status: 200, contentType: "application/json",
        headers: { "access-control-allow-origin": new URL(dryBase).origin },
        body: JSON.stringify({ status: "ANSWERED", answer: "Fixture: Bliss Bot Chapel lets reviewed advertisers and creators plan together.",
          model: "fixture", receipt_id: "00000000-0000-4000-8000-000000000000", support_case_created: false }) });
      return route.continue();
    });
    if (dryRun) await page.route("**/index.html", r2 => r2.fulfill({ status: 200, contentType: "text/html",
      body: fs.readFileSync(path.resolve(__dirname, "../frontend/public/index.html"), "utf8").replace('data-ask-alpha-ai="false"', 'data-ask-alpha-ai="true"') }));

    await page.goto(origin + (dryRun ? "/index.html" : "/"), { waitUntil: "domcontentloaded" });
    await page.waitForTimeout(1200);
    r.aiFlag = await page.evaluate(() => document.querySelector("#ask-alpha")?.dataset.askAlphaAi ?? null);
    if (r.aiFlag !== "true") { report.failures.push(`${origin}: data-ask-alpha-ai is ${r.aiFlag}, not live`); report.origins.push(r); await context.close(); continue; }
    await page.locator("[data-ask-alpha-widget] .ask-alpha-launcher").first().click();
    await page.waitForTimeout(300);
    const consent = page.locator("#ask-alpha-ai-consent");
    r.consentVisible = await consent.isVisible();
    r.consentInitiallyChecked = await consent.isChecked();
    if (!r.consentVisible || r.consentInitiallyChecked) report.failures.push(`${origin}: consent control missing or pre-checked`);

    const status = () => page.evaluate(() => document.querySelector("#ask-alpha-ai-status")?.textContent?.trim() ?? "");
    const ask = async q => { await page.fill("#ask-alpha-input", q); await page.click("#ask-alpha-send"); };

    // 1. Consent unchecked: guided only.
    const before1 = r.gatewayRequests.length;
    await ask(UNCONSENTED); await page.waitForTimeout(2500);
    r.unconsented = { gatewayRequests: r.gatewayRequests.length - before1, status: await status() };
    if (r.unconsented.gatewayRequests !== 0) report.failures.push(`${origin}: gateway contacted without consent`);

    // 2. Consent checked, explicit human help: stays local.
    await consent.check();
    const before2 = r.gatewayRequests.length;
    await ask(HUMAN); await page.waitForTimeout(2500);
    r.humanHelp = { gatewayRequests: r.gatewayRequests.length - before2, status: await status() };
    if (r.humanHelp.gatewayRequests !== 0 || !/answered locally/i.test(r.humanHelp.status)) report.failures.push(`${origin}: human-help question did not stay local`);

    // 3. One ordinary consented question: genuine model answer with a receipt.
    const respP = page.waitForResponse(res => isGateway(res.url()) && res.request().method() === "POST", { timeout: 30000 }).catch(() => null);
    await ask(QUESTION);
    const res = await respP;
    let json = null; if (res) { try { json = await res.json(); } catch { json = null; } }
    await page.waitForTimeout(800);
    const answerText = await page.evaluate(() => {
      const bubbles = [...document.querySelectorAll("#ask-alpha-thread .ask-alpha-bubble, #ask-alpha-thread > *")];
      return (bubbles.at(-1)?.textContent || "").trim(); });
    r.genuine = { httpStatus: res ? res.status() : null, status: json?.status ?? null, error: json?.error ?? null,
      receiptId: UUID.test(json?.receipt_id || "") ? json.receipt_id : null, model: json?.model ?? null,
      supportCaseCreated: json?.support_case_created ?? null, answerChars: typeof json?.answer === "string" ? json.answer.length : 0,
      answerExcerpt: typeof json?.answer === "string" ? json.answer.slice(0, 220) : null,
      answerShown: typeof json?.answer === "string" && answerText.includes(json.answer.slice(0, 40)),
      uiStatus: await status() };
    const g = r.genuine;
    if (g.httpStatus !== 200 || g.status !== "ANSWERED" || !g.receiptId) report.failures.push(`${origin}: no ANSWERED receipt (http=${g.httpStatus} error=${g.error})`);
    else {
      if (!g.answerShown) report.failures.push(`${origin}: answer not rendered in the widget`);
      if (!g.uiStatus.includes(g.receiptId)) report.failures.push(`${origin}: UI status does not show the receipt`);
      if (g.supportCaseCreated !== false) report.failures.push(`${origin}: support_case_created not false`);
      if (sensitive(json.answer)) report.failures.push(`${origin}: answer contains contact-like data`);
    }
    r.blockedRequests = r.gatewayRequests.filter(x => !x.allowed).length;
    await page.screenshot({ path: path.join(out, `ask-alpha-live-${new URL(origin).host}.png`) });
    report.origins.push(r);
    await context.close();
  }
  clearTimeout(watchdog);
  await browser.close();
  report.finishedAt = new Date().toISOString();
  fs.writeFileSync(path.join(out, "ask-alpha-live-acceptance.json"), JSON.stringify(report, null, 2));
  for (const r of report.origins) {
    console.log(`ORIGIN ${r.origin} aiFlag=${r.aiFlag} consentVisible=${r.consentVisible} consentPrechecked=${r.consentInitiallyChecked}`);
    if (r.unconsented) console.log(`  UNCONSENTED gatewayRequests=${r.unconsented.gatewayRequests} status="${r.unconsented.status}"`);
    if (r.humanHelp) console.log(`  HUMAN_HELP gatewayRequests=${r.humanHelp.gatewayRequests} status="${r.humanHelp.status}"`);
    if (r.genuine) console.log(`  GENUINE http=${r.genuine.httpStatus} status=${r.genuine.status} error=${r.genuine.error} receipt=${r.genuine.receiptId} model=${r.genuine.model} answerChars=${r.genuine.answerChars} shown=${r.genuine.answerShown}\n  EXCERPT ${JSON.stringify(r.genuine.answerExcerpt)}`);
    console.log(`  BLOCKED_EXTRA_GATEWAY_REQUESTS=${r.blockedRequests ?? 0}`);
  }
  console.log(`PROVIDER_POSTS=${report.providerPosts} (cap ${MAX_PROVIDER_POSTS})`);
  for (const f of report.failures) console.log(`FAIL ${f}`);
  console.log(report.failures.length ? "ASK_ALPHA_LIVE_ACCEPTANCE_FAIL" : "ASK_ALPHA_LIVE_ACCEPTANCE_PASS");
  process.exit(report.failures.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(1); });
