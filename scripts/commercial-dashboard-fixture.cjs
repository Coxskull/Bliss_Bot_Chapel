"use strict";
const http = require("node:http"), fs = require("node:fs"), path = require("node:path"), {createHash} = require("node:crypto");
const root = path.resolve(__dirname, "../frontend/public");
const tenant = "00000000-0000-4000-8000-000000000011", other = "00000000-0000-4000-8000-000000000012";
const sha = value => createHash("sha256").update(value).digest("hex");
// Readback-only stage-7 fixture mirrors the existing backend's role-specific projection.
const productionStages = ["IN_PRODUCTION", "PRODUCTION_ON_HOLD", "DELIVERED", "COMPLETED"];
function productionEvidence(stage) {
  return {stage, nextStep: {IN_PRODUCTION:"Your advertisement is in production.", PRODUCTION_ON_HOLD:"Production is paused. ALPHA will contact you.",
    DELIVERED:"Your advertisement has been delivered. Please review it.", COMPLETED:"Your order is complete."}[stage],
    nextActor: stage === "DELIVERED" ? "CUSTOMER" : stage === "COMPLETED" ? "NONE" : "ALPHA"};
}
const productionOrderId = "00000000-0000-4000-8000-000000000892";
function productionHistory(stage) {
  const events = [{event:"BRIEF_RECORDED",artifactSha256:null},{event:"IN_PRODUCTION",artifactSha256:null}];
  if (stage === "PRODUCTION_ON_HOLD") events.push({event:"ON_HOLD",artifactSha256:null});
  if (["DELIVERED","COMPLETED"].includes(stage)) events.push({event:"QA_PASSED",artifactSha256:"d".repeat(64)},
    {event:"DELIVERED",artifactSha256:"d".repeat(64)});
  if (stage === "COMPLETED") events.push({event:"CUSTOMER_ACCEPTED",artifactSha256:null});
  return {orderId:productionOrderId,events};
}
function offer(currency = "PHP", state = "AWAITING_ACCEPTANCE") {
  const amountMinor = currency === "PHP" ? 115500 : 11550, taxMinor = currency === "PHP" ? 10500 : 1050;
  const result = {offerId: "00000000-0000-4000-8000-000000000891", quoteId: tenant, offerDigest: "a".repeat(64),
    offerVersion: 1, currentVersion: state === "SUPERSEDED" ? 2 : 1, currency, amountMinor, amountFormatted: "UNTRUSTED DISPLAY",
    orderReference: "AQ-TEST-V1", issuedAt: "2026-12-11T06:00:00Z",
    expiresAt: state === "EXPIRED" ? "2026-12-11T06:01:00Z" : "2026-12-13T06:00:00Z", state,
    acceptedAt: state === "ACCEPTED" ? "2026-12-11T07:00:00Z" : null,
    terms: {schema: "alpha.custom-quote-terms/v1", scope: "SINGLE_PLACEMENT_ONLY", orderReference: "AQ-TEST-V1",
      offerVersion: 1, currency, lines: [{kind: "CREATOR_PLACEMENT", description: "Explicitly synthetic placement, not a service promise."}],
      servicesMinor: amountMinor - taxMinor, taxJurisdiction: "SYNTHETIC", taxBasisPoints: 1000, taxMinor, totalMinor: amountMinor,
      validDays: 2, agreementOnly: true, paymentInstructionsIncluded: false}};
  result.termsSha256 = sha(JSON.stringify(result.terms)); return result;
}
function serve(port = 18772) {
  const counts = {syntheticWrites: 0, previews: 0, quotationReads: 0, accepts: [], checkouts: [], issues: [], reconciliations: []};
  const records = new Map();
  const server = http.createServer((req, res) => {
    const url = new URL(req.url, "http://127.0.0.1"), p = url.pathname;
    const cookies = Object.fromEntries((req.headers.cookie || "").split(";").map(v => v.trim().split("=")));
    const lane = cookies.fixtureLane || "anonymous", scenario = cookies.fixtureScenario || "AWAITING_ACCEPTANCE";
    const json = (status, value) => {res.writeHead(status, {"Content-Type": "application/json", "Cache-Control": "no-store"}); res.end(JSON.stringify(value));};
    function interrupted() {
      // A complete HTTP response prevents Chromium transport replay from masking an unknown client outcome.
      res.writeHead(200, {"Content-Type": "application/json", "Cache-Control": "no-store"});
      res.end('{"interrupted":');
    }
    const record = records.get(lane) || {accepted: false, checkedOut: false, lostAcceptance: false, lostCheckout: false};
    records.set(lane, record);
    function body(action) {
      let text = "";
      req.on("data", b => {text += b; if (text.length > 8192) req.destroy();});
      req.on("end", () => {try {action(JSON.parse(text));} catch {if (!res.headersSent) json(400, {});}});
    }
    if (p === "/__fixture") {
      const laneValue = ["anonymous", "advertiser", "advertiser-b", "creator", "staff"].includes(url.searchParams.get("lane")) ? url.searchParams.get("lane") : "anonymous";
      const state = url.searchParams.get("state") || "AWAITING_ACCEPTANCE", currency = url.searchParams.get("currency") || "PHP";
      records.set(laneValue, {accepted: state === "ACCEPTED" || state.startsWith("CHECKOUT_") || state === "PAYMENT_LINKED",
        checkedOut: false, lostAcceptance: false, lostCheckout: false});
      res.setHeader("Set-Cookie", [`fixtureLane=${laneValue}; Path=/; SameSite=Strict`, `fixtureScenario=${state}; Path=/; SameSite=Strict`, `fixtureCurrency=${currency}; Path=/; SameSite=Strict`]);
      return json(200, {synthetic: true, provider: "NONE", lane: laneValue, state});
    }
    if (p === "/__fixture/receipt") return json(200, {synthetic: true, provider: "NONE", database: "NONE", ...counts});
    if (p === "/preview-status") return json(200, {restrictedPreview: false});
    if (p === "/api/auth/session") return json(200, {authenticationEnabled: true, isAuthenticated: lane !== "anonymous",
      roles: lane === "staff" ? ["bliss.operator"] : [], csrfToken: lane === "anonymous" ? null : "synthetic-csrf",
      email: lane === "staff" ? "synthetic-staff@example.invalid" : null,
      canWrite: lane === "staff", canReview: false,
      advertiserId: lane === "advertiser" ? tenant : lane === "advertiser-b" ? other : null});
    if (p === "/api/advertisers/me") return ["advertiser", "advertiser-b"].includes(lane)
      ? json(200, {advertiserId: lane === "advertiser" ? tenant : other, authorityStatus: "VERIFIED", name: "SYNTHETIC TEST BUSINESS", countryCode: "PH"}) : json(403, {});
    function currentOffer() {
      const item = offer(["KWD", "JPY"].includes(cookies.fixtureCurrency) ? cookies.fixtureCurrency : "PHP",
        record.accepted ? "ACCEPTED" : ["EXPIRED", "SUPERSEDED"].includes(scenario) ? scenario : "AWAITING_ACCEPTANCE");
      if (scenario === "CUSTOMER_SERVICES") {
        item.terms.scope = "PLACEMENT_AND_SERVICES";
        item.terms.lines.push({kind: "PRODUCTION", description: "SYNTHETIC approved production service"});
        item.termsSha256 = sha(JSON.stringify(item.terms));
      }
      return item;
    }
    if (p === "/api/advertisers/my-custom-quotes") {
      if (!["advertiser", "advertiser-b"].includes(lane)) return json(403, {});
      counts.quotationReads++;
      if (scenario === "DISABLED") return json(403, {});
      if (scenario === "UNAVAILABLE") return json(503, {});
      const item = currentOffer();
      if (scenario === "MISSING_TERMS") delete item.terms;
      if (scenario === "BAD_DIGEST") item.termsSha256 = "";
      if (scenario === "XSS") item.terms.lines[0].description = '<img src=x onerror="window.fixtureXss=true">';
      if (["PAYMENT_REVIEW", "PAID_READY", "CHECKOUT_UNKNOWN", "READBACK_ACCEPTED"].includes(scenario)) {
        item.state = "ACCEPTED"; item.acceptedAt = "2026-12-11T07:00:00Z";
        const held = scenario === "PAYMENT_REVIEW", paid = scenario === "PAID_READY";
        item.fulfillment = {stage: held ? "PAYMENT_REVIEW" : paid ? "PAID_READY_FOR_PRODUCTION" : "AWAITING_PAYMENT",
          nextStep: held ? "Do not pay again. ALPHA is reviewing payment evidence." : paid ? "ALPHA is preparing production." : "Continue secure checkout.",
          nextActor: held || paid ? "ALPHA" : "CUSTOMER"};
        item.capabilities = {acceptOffer: false, startCheckout: false, resumeCheckout: !held && !paid};
      }
      const productionStage = productionStages.find(stage => scenario === "CUSTOMER_" + stage || scenario === "CONTRADICTORY_" + stage);
      if (productionStage) {
        item.state = "ACCEPTED"; item.acceptedAt = "2026-12-11T07:00:00Z";
        item.fulfillment = {...productionEvidence(productionStage), deliveredArtifactSha256: productionStage === "DELIVERED" ? "d".repeat(64) : null};
        const contradictory = scenario === "CONTRADICTORY_" + productionStage;
        item.capabilities = {acceptOffer: contradictory, startCheckout: contradictory, resumeCheckout: contradictory,
          acceptDelivery: productionStage === "DELIVERED"};
      }
      const blockedPaymentStage = ["PAYMENT_PENDING","PAYMENT_VERIFICATION","PAYMENT_REVIEW","PAID_READY_FOR_PRODUCTION","REVIEW_REQUIRED"]
        .find(stage => scenario === "CONTRADICTORY_" + stage);
      if (blockedPaymentStage) {
        item.state = "ACCEPTED"; item.acceptedAt = "2026-12-11T07:00:00Z";
        item.fulfillment = {stage:blockedPaymentStage,nextStep:"Read payment evidence only.",nextActor:"ALPHA"};
        item.capabilities = {acceptOffer:false,startCheckout:true,resumeCheckout:true};
      }
      if (["CUSTOMER_BAD_DELIVERY_DIGEST","CUSTOMER_WRONG_DELIVERY_FLAG"].includes(scenario)) {
        const stage = scenario === "CUSTOMER_BAD_DELIVERY_DIGEST" ? "DELIVERED" : "IN_PRODUCTION";
        item.state = "ACCEPTED"; item.acceptedAt = "2026-12-11T07:00:00Z";
        item.fulfillment = {...productionEvidence(stage),deliveredArtifactSha256:stage === "DELIVERED" ? "invalid" : null};
        item.capabilities = {acceptOffer:false,startCheckout:false,resumeCheckout:false,acceptDelivery:true};
      }
      return json(200, {items: scenario === "EMPTY" || lane === "advertiser-b" ? [] : [item], paymentInitiated: record.checkedOut || Boolean(item.fulfillment),
        paymentInstructions: "AVAILABLE"});
    }
    if (p === "/api/internal/custom-quote-desk/orders") {
      if (lane !== "staff") return json(403, {});
      const item = offer("PHP", "ACCEPTED"), held = ["STAFF_PAYMENT_REVIEW","STAFF_REVIEW_WITH_PRODUCTION"].includes(scenario);
      const productionStage = ["STAFF_INVALID_PRODUCTION","STAFF_INVALID_RECORD_FLAG"].includes(scenario) ? "DELIVERED"
        : productionStages.find(stage => scenario === "STAFF_" + stage);
      const ready = !held && !productionStage;
      const production = productionStage ? productionHistory(productionStage) : scenario === "STAFF_REVIEW_WITH_PRODUCTION" ? productionHistory("DELIVERED") : null;
      if (scenario === "STAFF_INVALID_PRODUCTION") production.events.at(-1).artifactSha256 = "e".repeat(64);
      if (scenario === "STAFF_INVALID_RECORD_FLAG") production.events.push({event:"CUSTOMER_ACCEPTED",artifactSha256:null});
      return json(200, {schema: "PRESENT", items: [{...item, advertiserId: tenant, offerState: "ACCEPTED",
        fulfillment: {...(productionStage ? productionEvidence(productionStage) : {stage: held ? "PAYMENT_REVIEW" : "PAID_READY_FOR_PRODUCTION",
          nextStep: held ? "Review held payment. Do not manufacture." : "Prepare production.", nextActor: "ALPHA"}), productionAuthorized: ready},
        capabilities: {reconcile: held, startProduction: ready, resolvePaymentReview: held,
          recordProduction: Boolean(productionStage && productionStage !== "COMPLETED")},
        production,
        payment: {available: true, attempts: [{attempt: 1, bound: true, events: held ? ["HELD_FOR_RECONCILIATION"] : ["PAYMENT_LINKED"]}],
          observations: ["MATCHED"]}}]});
    }
    if (p === "/api/internal/creative-readiness") return lane === "staff"
      ? json(200, {commercialConfiguration: {staffPreparation: true}}) : json(403, {});
    if (req.method === "POST" && ["/api/advertisers/my-custom-quotes/accept", "/api/advertisers/my-custom-quotes/checkout",
      "/api/internal/custom-quote-desk/preview", "/api/internal/custom-quote-desk/issue", "/api/internal/custom-quote-desk/reconcile"].includes(p)) {
      const staffRoute = p.startsWith("/api/internal/"), permitted = staffRoute ? lane === "staff" : lane === "advertiser";
      if (!permitted || req.headers["x-csrf-token"] !== "synthetic-csrf") return json(403, {});
      if (!p.endsWith("/preview")) counts.syntheticWrites++;
      return body(b => {
        if (p.endsWith("/accept")) {
          counts.accepts.push(b);
          const item = currentOffer();
          if (Object.keys(b).sort().join(",") !== "acceptedExactTerms,idempotencyKey,offerDigest,offerId,termsSha256"
            || b.offerId !== item.offerId || b.offerDigest !== item.offerDigest || b.termsSha256 !== item.termsSha256
            || b.acceptedExactTerms !== true) return json(400, {});
          if (record.acceptanceKey && record.acceptanceKey !== b.idempotencyKey) return json(409, {error: "IDEMPOTENCY_CONFLICT"});
          const replay = record.accepted; record.accepted = true; record.acceptanceKey = b.idempotencyKey;
          if (scenario === "ACCEPT_UNKNOWN" && !record.lostAcceptance) {record.lostAcceptance = true; return interrupted();}
          return json(200, {offer: currentOffer(), replay, paymentInitiated: false});
        }
        if (p.endsWith("/checkout")) {
          counts.checkouts.push(b);
          if (Object.keys(b).join(",") !== "offerId" || b.offerId !== currentOffer().offerId || !record.accepted) return json(400, {});
          if (scenario === "CHECKOUT_BUSY") return json(409, {error: "CHECKOUT_IN_PROGRESS"});
          if (scenario === "PAYMENT_LINKED") return json(409, {error: "PAYMENT_LINKED_OR_SETTLED"});
          const reused = record.checkedOut; record.checkedOut = true;
          if (scenario === "CHECKOUT_UNKNOWN" && !record.lostCheckout) {record.lostCheckout = true; return interrupted();}
          return json(200, {checkoutUrl: "https://checkout.stripe.com/c/pay/cs_test_SYNTHETIC_NEVER_OPEN#fixture", attempt: 1, reused});
        }
        if (p.endsWith("/preview")) {
          counts.previews++;
          const item = offer(), extras = b.extraCosts || [];
          const commissionMode = Object.hasOwn(b, "commissionBasisPoints");
          if (commissionMode && (!Number.isInteger(b.commissionBasisPoints) || b.commissionBasisPoints < 2000
            || b.commissionBasisPoints > 2500 || b.marginBasisPoints !== 0)) return json(400, {});
          // Exact backend MinimumPlacement vector at 2,000 bps and a 100,000-minor creator floor.
          // Other fictional scenarios preserve their original fixed placement fixtures.
          const grossUp = scenario === "STAFF_CREATOR_FLOOR_GROSS_UP";
          if (grossUp && b.commissionBasisPoints !== 2000) return json(400, {});
          const placementMinor = grossUp ? 125000 : 100000;
          const subtotalMinor = placementMinor + extras.reduce((sum, x) => sum + 20000 * x.quantity, 0);
          const alphaMinor = grossUp ? 25000 : commissionMode ? Math.floor(placementMinor * b.commissionBasisPoints / 10000) : 0;
          const servicesMinor = subtotalMinor + Math.round(subtotalMinor * b.marginBasisPoints / 10000);
          item.terms = {...item.terms, servicesMinor, taxMinor: Math.round(servicesMinor * b.taxBasisPoints / 10000),
            scope: extras.length ? "PLACEMENT_AND_SERVICES" : "SINGLE_PLACEMENT_ONLY",
            lines: [...item.terms.lines, ...extras.map(x => ({kind: x.kind, description: x.description}))],
            taxBasisPoints: b.taxBasisPoints, taxJurisdiction: b.taxJurisdiction, validDays: b.validDays};
          item.terms.totalMinor = item.terms.servicesMinor + item.terms.taxMinor;
          const termsJson = JSON.stringify(item.terms), termsSha256 = sha(termsJson);
          const ready = ["STAFF_READY", "ISSUE_UNKNOWN", "STAFF_BAD_COMMISSION_SPLIT", "STAFF_WRONG_COMMISSION_RATE", "STAFF_MISSING_COMMISSION_SPLIT", "STAFF_CREATOR_FLOOR_GROSS_UP"].includes(scenario);
          const enabled = ready || scenario === "STAFF_MISSING_TERMS";
          const preview = {quoteId: b.quoteId, status: "READY", offerVersion: 1, currency: "PHP", subtotalMinor,
            scope: item.terms.scope, customerBudget: "NOT_EVALUATED",
            costs: [{kind:"CREATOR_PLACEMENT",description:item.terms.lines[0].description,amountMinor:placementMinor,evidence:"synthetic:placement"},
              ...extras.map(x => ({kind: x.kind, description: x.description, amountMinor: 20000 * x.quantity, evidence: "benchmark:" + x.benchmarkObservationId}))],
            ...(commissionMode ? {commission:{requestedBasisPoints:b.commissionBasisPoints,alphaMinor,creatorMinor:placementMinor-alphaMinor,
              placements:[{placementMinor,alphaMinor,creatorMinor:placementMinor-alphaMinor}]}} : {}),
            marginMinor: servicesMinor - subtotalMinor, taxMinor: item.terms.taxMinor, totalMinor: item.terms.totalMinor,
            previewSha256: sha(JSON.stringify(b)), issuable: enabled, informationRequired: [], issuanceBlockers: enabled ? [] : ["CUSTOM_QUOTE_ISSUANCE_DISABLED"],
            offered: false, shownToCustomer: false, paymentInitiated: false};
          if (ready) Object.assign(preview, {termsJson, termsSha256});
          // Leave the original terms valid and issuable=true: only split evidence is contradictory/absent.
          if (scenario === "STAFF_BAD_COMMISSION_SPLIT" && preview.commission) preview.commission.alphaMinor++;
          if (scenario === "STAFF_WRONG_COMMISSION_RATE" && preview.commission) {
            const split = preview.commission, row = split.placements[0];
            split.alphaMinor++; split.creatorMinor--; row.alphaMinor++; row.creatorMinor--;
          }
          if (scenario === "STAFF_MISSING_COMMISSION_SPLIT") delete preview.commission;
          record.preview = preview;
          record.previewInput = b;
          return json(200, preview);
        }
        if (p.endsWith("/issue")) {
          counts.issues.push(b);
          if (!record.preview || b.previewSha256 !== record.preview.previewSha256 || b.termsReviewed !== true
            || record.preview.issuanceBlockers.length || b.marginBasisPoints !== record.previewInput.marginBasisPoints
            || b.commissionBasisPoints !== record.previewInput.commissionBasisPoints) return json(403, {});
          if (record.issueKey && record.issueKey !== b.idempotencyKey) return json(409, {error: "IDEMPOTENCY_CONFLICT"});
          const replay = Boolean(record.issueKey); record.issueKey = b.idempotencyKey;
          const value = {...offer(), quoteId: b.quoteId, amountMinor: record.preview.totalMinor, replay,
            scope: record.preview.scope, shownToCustomer: false, paymentInitiated: false};
          if (scenario === "ISSUE_UNKNOWN" && !record.lostIssue) {record.lostIssue = true; return interrupted();}
          return json(200, value);
        }
        counts.reconciliations.push(b);
        return json(200, {recorded: ["PENDING"]});
      });
    }
    if (req.method !== "GET") return json(403, {});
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
  server.listen(port, "127.0.0.1", () => console.log("SYNTHETIC_COMMERCIAL_UI_FIXTURE_READY port=" + server.address().port));
  return server;
}
if (require.main === module) serve();
module.exports = {offer, tenant, other, serve};
