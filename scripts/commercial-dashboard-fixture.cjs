"use strict";
const http = require("node:http"), fs = require("node:fs"), path = require("node:path");
const root = path.resolve(__dirname, "../frontend/public");
const tenant = "00000000-0000-4000-8000-000000000011", other = "00000000-0000-4000-8000-000000000012";
function offer(currency = "PHP", state = "AWAITING_ACCEPTANCE") {
  const amountMinor = currency === "PHP" ? 115500 : 11550, taxMinor = currency === "PHP" ? 10500 : 1050;
  return {offerId: "00000000-0000-4000-8000-000000000891", offerDigest: "a".repeat(64), termsSha256: "c".repeat(64),
    offerVersion: 1, currentVersion: state === "SUPERSEDED" ? 2 : 1, currency, amountMinor, amountFormatted: "UNTRUSTED DISPLAY",
    orderReference: "AQ-TEST-V1", issuedAt: "2026-12-11T06:00:00Z",
    expiresAt: state === "EXPIRED" ? "2026-12-11T06:01:00Z" : "2026-12-13T06:00:00Z", state,
    acceptedAt: state === "ACCEPTED" ? "2026-12-11T07:00:00Z" : null,
    terms: {schema: "alpha.custom-quote-terms/v1", scope: "SINGLE_PLACEMENT_ONLY", orderReference: "AQ-TEST-V1",
      offerVersion: 1, currency, lines: [{kind: "CREATOR_PLACEMENT", description: "Explicitly synthetic placement, not a service promise."}],
      servicesMinor: amountMinor - taxMinor, taxJurisdiction: "SYNTHETIC", taxBasisPoints: 1000, taxMinor, totalMinor: amountMinor,
      validDays: 2, agreementOnly: true, paymentInstructionsIncluded: false}};
}
function serve(port = 18772) {
  const counts = {commercialWrites: 0, previews: 0, quotationReads: 0};
  const server = http.createServer((req, res) => {
    const url = new URL(req.url, "http://127.0.0.1"), p = url.pathname;
    const cookies = Object.fromEntries((req.headers.cookie || "").split(";").map(v => v.trim().split("=")));
    const lane = cookies.fixtureLane || "anonymous", scenario = cookies.fixtureScenario || "AWAITING_ACCEPTANCE";
    const json = (status, value) => {res.writeHead(status, {"Content-Type": "application/json", "Cache-Control": "no-store"}); res.end(JSON.stringify(value));};
    if (p === "/__fixture") {
      const laneValue = ["anonymous", "advertiser", "advertiser-b", "creator", "staff"].includes(url.searchParams.get("lane")) ? url.searchParams.get("lane") : "anonymous";
      const state = url.searchParams.get("state") || "AWAITING_ACCEPTANCE", currency = url.searchParams.get("currency") || "PHP";
      res.setHeader("Set-Cookie", [`fixtureLane=${laneValue}; Path=/; SameSite=Strict`, `fixtureScenario=${state}; Path=/; SameSite=Strict`, `fixtureCurrency=${currency}; Path=/; SameSite=Strict`]);
      return json(200, {synthetic: true, lane: laneValue, state});
    }
    if (p === "/__fixture/receipt") return json(200, {synthetic: true, ...counts});
    if (p === "/preview-status") return json(200, {restrictedPreview: false});
    if (p === "/api/auth/session") return json(200, {authenticationEnabled: true, isAuthenticated: lane !== "anonymous",
      roles: lane === "staff" ? ["bliss.operator"] : [], csrfToken: lane === "anonymous" ? null : "synthetic-csrf",
      advertiserId: lane === "advertiser" ? tenant : lane === "advertiser-b" ? other : null});
    if (p === "/api/advertisers/me") return ["advertiser", "advertiser-b"].includes(lane)
      ? json(200, {advertiserId: lane === "advertiser" ? tenant : other, authorityStatus: "VERIFIED", name: "SYNTHETIC TEST BUSINESS", countryCode: "PH"}) : json(403, {});
    if (p === "/api/advertisers/my-custom-quotes") {
      if (!["advertiser", "advertiser-b"].includes(lane)) return json(403, {});
      counts.quotationReads++;
      if (scenario === "DISABLED") return json(403, {});
      if (scenario === "UNAVAILABLE") return json(503, {});
      const item = offer(cookies.fixtureCurrency === "KWD" ? "KWD" : cookies.fixtureCurrency === "JPY" ? "JPY" : "PHP",
        ["ACCEPTED", "EXPIRED", "SUPERSEDED"].includes(scenario) ? scenario : "AWAITING_ACCEPTANCE");
      if (scenario === "MISSING_TERMS") delete item.terms;
      if (scenario === "BAD_DIGEST") item.termsSha256 = "";
      if (scenario === "XSS") item.terms.lines[0].description = '<img src=x onerror="window.fixtureXss=true">';
      return json(200, {items: scenario === "EMPTY" || lane === "advertiser-b" ? [] : [item], paymentInitiated: false});
    }
    if (p === "/api/internal/creative-readiness") return lane === "staff"
      ? json(200, {commercialConfiguration: {staffPreparation: true}}) : json(403, {});
    if (p === "/api/internal/custom-quote-desk/preview") {
      if (lane !== "staff" || req.headers["x-csrf-token"] !== "synthetic-csrf") return json(403, {});
      let input = ""; req.on("data", b => {input += b; if (input.length > 2048) req.destroy();});
      return req.on("end", () => {
        const body = JSON.parse(input); counts.previews++;
        json(200, {quoteId: body.quoteId, status: "READY", offerVersion: 1, currency: "PHP", subtotalMinor: 100000,
          scope: "SINGLE_PLACEMENT_ONLY", customerBudget: "NOT_EVALUATED",
          marginMinor: 5000, taxMinor: 10500, totalMinor: 115500, previewSha256: "b".repeat(64),
          informationRequired: [], issuanceBlockers: ["CUSTOM_QUOTE_ISSUANCE_DISABLED"], offered: false, shownToCustomer: false, paymentInitiated: false});
      });
    }
    if (req.method !== "GET") {counts.commercialWrites++; return json(403, {});}
    if (p.startsWith("/api/")) {
      if (p === "/api/advertisers/my-campaign-drafts" || p === "/api/advertisers/my-placement-offers") return json(200, {items: [], paymentCollected: false});
      if (p === "/api/creators/me" && lane === "creator") return json(200, {creatorId: other, name: "SYNTHETIC CREATOR", verificationStatus: "VERIFIED"});
      return json(403, {});
    }
    const target = path.resolve(root, "." + p);
    if (!target.startsWith(root + path.sep) || !fs.existsSync(target) || !fs.statSync(target).isFile()) return json(404, {});
    const ext = path.extname(target), type = {".html": "text/html", ".js": "text/javascript", ".css": "text/css", ".svg": "image/svg+xml"}[ext] || "application/octet-stream";
    let content = fs.readFileSync(target);
    if (ext === ".html") content = Buffer.from(content.toString().replace(/<body([^>]*)>/, '<body$1><p role="note" style="padding:14px;background:#fff0c2;color:#071c3c">SYNTHETIC LOOPBACK BACKEND TEST · No real account, quotation, payment or deployment.</p>'));
    res.writeHead(200, {"Content-Type": type, "Cache-Control": "no-store"}); res.end(content);
  });
  server.listen(port, "127.0.0.1", () => console.log("SYNTHETIC_COMMERCIAL_UI_FIXTURE_READY port=" + port));
  return server;
}
if (require.main === module) serve();
module.exports = {offer, tenant, other, serve};
