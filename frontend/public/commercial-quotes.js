(function (root) {
  "use strict";
  const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
  const HEX = /^[0-9a-f]{64}$/;
  const states = {AWAITING_ACCEPTANCE: "Awaiting acceptance", SUPERSEDED: "Revised quotation available",
    EXPIRED: "Expired", ACCEPTED: "Accepted"};
  // Neither a URL parameter nor a browser preference can authorize a commercial write.
  const TRANSACTIONS_ENABLED = false;
  const uuid = value => typeof value === "string" && UUID.test(value) && value !== "00000000-0000-0000-0000-000000000000";
  const minor = value => Number.isSafeInteger(value) && value >= 0;
  const label = value => typeof value === "string" && value.trim().length > 0 && value.length <= 128;
  const stages = new Set(["AWAITING_ACCEPTANCE", "AWAITING_PAYMENT_INSTRUCTIONS", "AWAITING_CHECKOUT", "AWAITING_PAYMENT",
    "PAYMENT_PENDING", "PAYMENT_VERIFICATION", "PAYMENT_REVIEW", "PAID_READY_FOR_PRODUCTION", "SUPERSEDED", "EXPIRED", "REVIEW_REQUIRED"]);
  const fulfilledStages = new Set(["IN_PRODUCTION", "PRODUCTION_ON_HOLD", "DELIVERED", "COMPLETED"]);
  fulfilledStages.forEach(stage => stages.add(stage));
  // Owner-approved commercial commission bounds; the server remains authoritative.
  const COMMISSION_MIN_BPS = 2000, COMMISSION_MAX_BPS = 2500;
  function commissionInputProblem(body) {
    if (!body || !Object.hasOwn(body, "commissionBasisPoints")) return null;
    return !Number.isSafeInteger(body.commissionBasisPoints) || body.commissionBasisPoints < COMMISSION_MIN_BPS
      || body.commissionBasisPoints > COMMISSION_MAX_BPS || body.marginBasisPoints !== 0
      ? "Enter an explicit commission from 2000 to 2500 basis points (20–25%) and zero legacy margin." : null;
  }
  function commissionPreviewProblem(d, body) {
    if (!body || !Object.hasOwn(body, "commissionBasisPoints") || d?.status !== "READY") return null;
    const c = d.commission, bad = "Server commission evidence is incomplete or inconsistent. Issuance is unavailable.";
    if (commissionInputProblem(body) || !c || c.requestedBasisPoints !== body.commissionBasisPoints
      || !minor(c.alphaMinor) || !minor(c.creatorMinor) || d.marginMinor !== 0 || !minor(d.subtotalMinor)
      || !Array.isArray(d.costs) || !d.costs.length || d.costs.length > 100
      || !d.costs.every(x => x && minor(x.amountMinor))
      || !Array.isArray(c.placements) || !c.placements.length || c.placements.length > 100
      || !c.placements.every(x => x && minor(x.placementMinor) && minor(x.alphaMinor) && minor(x.creatorMinor)
        && BigInt(x.alphaMinor) + BigInt(x.creatorMinor) === BigInt(x.placementMinor))) return bad;
    // Match PlacementSettlement.Settle for the owner policy, using integer minor units only.
    // Reject balanced-but-wrong allocations and tiny placements with no feasible split.
    if (!c.placements.every(x => {
      if (x.placementMinor === 0) return false;
      const p = BigInt(x.placementMinor), denominator = 10000n;
      const lo = (BigInt(COMMISSION_MIN_BPS) * p + denominator - 1n) / denominator;
      const hi = BigInt(COMMISSION_MAX_BPS) * p / denominator;
      const requested = BigInt(body.commissionBasisPoints) * p / denominator;
      if (lo > hi) return false;
      const expected = requested < lo ? lo : requested > hi ? hi : requested;
      return BigInt(x.alphaMinor) === expected;
    })) return bad;
    const costs = d.costs.filter(x => x.kind === "CREATOR_PLACEMENT");
    const sum = (items, key) => items.reduce((n, x) => n + BigInt(x[key]), 0n);
    if (costs.length !== c.placements.length || costs.some((x, i) => x.amountMinor !== c.placements[i].placementMinor)
      || sum(d.costs, "amountMinor") !== BigInt(d.subtotalMinor)
      || sum(c.placements, "alphaMinor") !== BigInt(c.alphaMinor)
      || sum(c.placements, "creatorMinor") !== BigInt(c.creatorMinor)
      || sum(costs, "amountMinor") !== BigInt(c.alphaMinor) + BigInt(c.creatorMinor)) return bad;
    return null;
  }
  const code = value => typeof value === "string" && /^[A-Z][A-Z0-9_]{0,95}$/.test(value);
  const extraKinds = ["PRODUCTION", "COORDINATION", "MEDIA", "THIRD_PARTY"];
  function extraCostsProblem(extras) {
    if (extras === undefined) return null;
    return !Array.isArray(extras) || extras.length > 10 || !extras.every(x => x && extraKinds.includes(x.kind)
      && typeof x.description === "string" && x.description.trim().length > 0 && x.description.length <= 200
      && !/[\u0000-\u001f\u007f]/.test(x.description) && uuid(x.benchmarkObservationId)
      && Number.isInteger(x.quantity) && x.quantity >= 1 && x.quantity <= 1000
      && Object.keys(x).sort().join(",") === "benchmarkObservationId,description,kind,quantity")
      ? "Enter at most ten service costs with kind, description, verified benchmark reference and quantity (1–1000), never an amount." : null;
  }
  function termsScopeProblem(t) {
    if (!t || !["SINGLE_PLACEMENT_ONLY", "PLACEMENT_AND_SERVICES"].includes(t.scope) || !Array.isArray(t.lines) || !t.lines.length
      || !t.lines.every(l => l && ["CREATOR_PLACEMENT", ...extraKinds].includes(l.kind) && typeof l.description === "string" && l.description.trim())
      || !t.lines.some(l => l.kind === "CREATOR_PLACEMENT")
      || (t.scope === "SINGLE_PLACEMENT_ONLY" && t.lines.some(l => l.kind !== "CREATOR_PLACEMENT"))
      || (t.scope === "PLACEMENT_AND_SERVICES" && !t.lines.some(l => l.kind !== "CREATOR_PLACEMENT"))) return "Unsupported or inconsistent quotation scope.";
    return null;
  }
  // Positive flags are allowed only at the server's matching action stage (disabled is always safe).
  const customerCapabilityStages = {acceptOffer: ["AWAITING_ACCEPTANCE"], startCheckout: ["AWAITING_CHECKOUT"],
    resumeCheckout: ["AWAITING_PAYMENT"]};
  const staffCapabilityStages = {reconcile: ["AWAITING_PAYMENT", "PAYMENT_PENDING", "PAYMENT_VERIFICATION", "PAYMENT_REVIEW"],
    startProduction: ["PAID_READY_FOR_PRODUCTION"], resolvePaymentReview: ["PAYMENT_REVIEW", "REVIEW_REQUIRED"]};
  const productionProgress = ["BRIEF_RECORDED", "IN_PRODUCTION", "QA_PASSED", "DELIVERED", "CUSTOMER_ACCEPTED"];
  function fulfillmentProblem(f, capabilities, staff = false) {
    const allowed = staff ? staffCapabilityStages : customerCapabilityStages;
    if (!f || !stages.has(f.stage) || !label(f.nextStep) || !["CUSTOMER", "ALPHA", "NONE"].includes(f.nextActor)
      || !capabilities || !Object.keys(allowed).every(name => typeof capabilities[name] === "boolean"
        && (!capabilities[name] || allowed[name].includes(f.stage)))) return "Fulfillment evidence is incomplete.";
    if (staff) {
      if (typeof f.productionAuthorized !== "boolean"
        || f.productionAuthorized !== (f.stage === "PAID_READY_FOR_PRODUCTION")
        || ((fulfilledStages.has(f.stage) || Object.hasOwn(capabilities, "recordProduction"))
          && (typeof capabilities.recordProduction !== "boolean"
            || (capabilities.recordProduction && !["IN_PRODUCTION", "PRODUCTION_ON_HOLD", "DELIVERED"].includes(f.stage)))))
        return "Fulfillment evidence is incomplete.";
    } else if (fulfilledStages.has(f.stage) || Object.hasOwn(capabilities, "acceptDelivery") || Object.hasOwn(f, "deliveredArtifactSha256")) {
      if (typeof capabilities.acceptDelivery !== "boolean"
        || (capabilities.acceptDelivery && f.stage !== "DELIVERED")
        || (f.stage === "DELIVERED" ? !HEX.test(f.deliveredArtifactSha256 || "") : f.deliveredArtifactSha256 != null))
        return "Fulfillment evidence is incomplete.";
    }
    return null;
  }
  // Read-only consistency check of the stage-7 projection; it grants no production action.
  // Stage 6 installations have no production object, while late payment holds may retain history.
  function productionProblem(o) {
    const {production, fulfillment: f, capabilities: can} = o;
    const stage7 = fulfilledStages.has(f.stage), bad = "Production history is incomplete or inconsistent.";
    if (production == null) return stage7 || can.recordProduction ? bad : null;
    if (!uuid(production.orderId) || !Array.isArray(production.events) || production.events.length > 1000) return bad;
    let progress = -1, held = false, qa = null;
    for (const item of production.events) {
      if (!item || ![...productionProgress, "ON_HOLD", "RESUMED"].includes(item.event)) return bad;
      const artifactRequired = ["QA_PASSED", "DELIVERED"].includes(item.event);
      if (artifactRequired ? !HEX.test(item.artifactSha256 || "") : item.artifactSha256 != null) return bad;
      if (item.event === "ON_HOLD") {
        if (held || progress === 4) return bad;
        held = true;
      } else if (item.event === "RESUMED") {
        if (!held) return bad;
        held = false;
      } else {
        if (held || productionProgress.indexOf(item.event) !== progress + 1) return bad;
        progress++;
        if (item.event === "QA_PASSED") qa = item.artifactSha256;
        if (item.event === "DELIVERED" && item.artifactSha256 !== qa) return bad;
      }
    }
    const recordedStage = progress === 4 ? "COMPLETED" : held ? "PRODUCTION_ON_HOLD" : progress === 3 ? "DELIVERED" : "IN_PRODUCTION";
    if (stage7 && recordedStage !== f.stage) return bad;
    if (!stage7 && !["PAYMENT_REVIEW", "REVIEW_REQUIRED"].includes(f.stage)) return bad;
    return null;
  }
  function checkoutReturnNotice(search) {
    const values = new URLSearchParams(search).getAll("custom_quote_checkout");
    if (values.length !== 1 || !["returned", "cancelled"].includes(values[0])) return null;
    return "Checkout return link detected. This link does not confirm payment or cancellation. Quotation state comes only from your signed-in service. No checkout request was sent.";
  }
  function money(amount, currency) {
    if (!minor(amount) || !/^[A-Z]{3}$/.test(currency || "")) return null;
    try {
      if (!Intl.supportedValuesOf("currency").includes(currency)) return null;
      const exponent = new Intl.NumberFormat("en", {style: "currency", currency}).resolvedOptions().maximumFractionDigits;
      const digits = String(amount).padStart(exponent + 1, "0");
      return (exponent ? digits.slice(0, -exponent) + "." + digits.slice(-exponent) : digits) + " " + currency;
    } catch { return null; }
  }
  function offerProblem(offer) {
    if (!offer || !uuid(offer.offerId) || !uuid(offer.quoteId) || !HEX.test(offer.offerDigest || "") || !HEX.test(offer.termsSha256 || "")
        || !Object.hasOwn(states, offer.state) || !Number.isInteger(offer.offerVersion) || offer.offerVersion < 1
        || !Number.isInteger(offer.currentVersion) || offer.currentVersion < offer.offerVersion
        || typeof offer.orderReference !== "string" || !offer.orderReference.trim()
        || !minor(offer.amountMinor) || offer.amountMinor === 0 || !money(offer.amountMinor, offer.currency)
        || !Number.isFinite(Date.parse(offer.expiresAt)) || !Number.isFinite(Date.parse(offer.issuedAt))
        || Date.parse(offer.expiresAt) <= Date.parse(offer.issuedAt))
      return "The quotation is incomplete. Acceptance is unavailable.";
    const t = offer.terms;
    if (t?.schema !== "alpha.custom-quote-terms/v1" || termsScopeProblem(t)
        || t.orderReference !== offer.orderReference || t.offerVersion !== offer.offerVersion
        || t.currency !== offer.currency || t.totalMinor !== offer.amountMinor
        || !Array.isArray(t.lines) || !t.lines.length
        || !minor(t.servicesMinor) || t.servicesMinor === 0 || !minor(t.taxMinor)
        || t.servicesMinor + t.taxMinor !== t.totalMinor
        || typeof t.taxJurisdiction !== "string" || !t.taxJurisdiction.trim()
        || !Number.isInteger(t.taxBasisPoints) || t.taxBasisPoints < 0
        || !Number.isInteger(t.validDays) || t.validDays < 1 || t.validDays > 30
        || t.agreementOnly !== true || t.paymentInstructionsIncluded !== false)
      return "Exact issued terms are missing or inconsistent. Acceptance is unavailable.";
    if (offer.state === "ACCEPTED" && !Number.isFinite(Date.parse(offer.acceptedAt)))
      return "Acceptance confirmation is incomplete. Refresh the quotation.";
    if ((offer.fulfillment !== undefined || offer.capabilities !== undefined)
      && fulfillmentProblem(offer.fulfillment, offer.capabilities)) return "Fulfillment evidence is incomplete. Refresh the quotation.";
    return null;
  }
  function acceptanceProblem(offer, now = Date.now()) {
    const invalid = offerProblem(offer);
    if (invalid) return invalid;
    if (offer.state === "ACCEPTED") return "This quotation is already accepted.";
    if (offer.capabilities && !offer.capabilities.acceptOffer) return "The service has not authorized acceptance of this quotation.";
    if (offer.state === "SUPERSEDED" || offer.offerVersion !== offer.currentVersion) return "Review the revised quotation before accepting.";
    if (!Number.isFinite(now) || offer.state === "EXPIRED" || now >= Date.parse(offer.expiresAt)) return "This quotation has expired.";
    return null;
  }
  function acceptanceBody(offer, key) {
    if (offerProblem(offer) || !uuid(key)) throw Error("Invalid acceptance request.");
    return Object.freeze({offerId: offer.offerId, offerDigest: offer.offerDigest, termsSha256: offer.termsSha256,
      idempotencyKey: key, acceptedExactTerms: true});
  }
  function checkoutProblem(offer, now = Date.now()) {
    const invalid = offerProblem(offer);
    if (invalid) return invalid;
    if (offer.state !== "ACCEPTED") return "Accept the exact quotation before requesting payment instructions.";
    if (offer.capabilities && !offer.capabilities.startCheckout && !offer.capabilities.resumeCheckout)
      return "The service has not authorized checkout. Follow the recorded next step or ask ALPHA for payment review.";
    if (offer.offerVersion !== offer.currentVersion) return "This quotation has been revised. Request the current quotation.";
    if (!Number.isFinite(now) || now >= Date.parse(offer.expiresAt)) return "This quotation has expired. Request an updated quotation.";
    return null;
  }
  function checkoutUrl(value) {
    if (typeof value !== "string" || value.length > 4096) return null;
    try {
      const url = new URL(value);
      return url.origin === "https://checkout.stripe.com" && !url.username && !url.password
        && url.pathname.startsWith("/c/pay/") && url.pathname.length > "/c/pay/".length ? url.href : null;
    } catch { return null; }
  }
  class RequestError extends Error {
    constructor(status, code) {
      const messages = {
        CHECKOUT_IN_PROGRESS: "A checkout request is already in progress. Keep this quotation and retry after it completes.",
        PROVIDER_OUTCOME_UNKNOWN: "Payment instruction outcome is unknown. Retry this quotation only; do not start a different checkout.",
        PAYMENT_LINKED_OR_SETTLED: "Payment evidence already exists. Ask ALPHA for the verified payment status; do not request another checkout.",
        RETURN_ORIGIN_NOT_AUTHORIZED: "The payment return destination is not authorized. ALPHA must correct the service configuration.",
        SESSION_WINDOW_TOO_SHORT: "This quotation has too little time remaining for checkout. Request an updated quotation.",
        PROVIDER_CURRENCY_NOT_CONFIGURED: "Payment instructions are not available for this quotation currency. No currency conversion was made.",
        MERCHANT_NOT_VERIFIED: "The service could not verify the merchant. No payment confirmation is available.",
        PAYMENT_PROVIDER_NOT_CONFIGURED: "Individualized checkout is not available from the service.",
        PROVIDER_NOT_CONFIGURED: "Individualized checkout is not available from the service.",
        HELD_FOR_RECONCILIATION: "Payment evidence is held for staff review. Do not request another checkout.",
        PREVIOUS_ATTEMPT_PAYMENT_PENDING: "The prior payment is pending. Do not request another checkout."
      };
      super(messages[code] || (status === 401 ? "Your session expired. Sign in again."
        : status === 403 ? "This commercial feature is disabled or your account is not authorized."
        : status === 404 ? "This quotation is not available to your account."
        : status === 429 ? "Please wait before trying again."
        : "Commercial service unavailable. Try again later."));
      this.status = status; this.code = code || null;
    }
  }
  function createAdapter({fetchImpl = root.fetch.bind(root), advertiserId, staffEmail, transactionsEnabled = TRANSACTIONS_ENABLED} = {}) {
    let customerAuthorized = transactionsEnabled;
    const knownOffers = new Map();
    async function request(path, {method = "GET", body, csrf} = {}) {
      const response = await fetchImpl(path, {method, credentials: "same-origin", cache: "no-store", redirect: "error",
        signal: AbortSignal.timeout(15000), headers: {Accept: "application/json",
          ...(body ? {"Content-Type": "application/json", "X-CSRF-TOKEN": csrf} : {})},
        ...(body ? {body: JSON.stringify(body)} : {})});
      if (!response.ok) {
        let code;
        try {
          const d = await response.json();
          if (typeof d?.error === "string" && /^[A-Z][A-Z0-9_]{0,95}$/.test(d.error)) code = d.error;
        } catch {}
        throw new RequestError(response.status, code);
      }
      return response.json();
    }
    async function session(staff = false) {
      const s = await request("/api/auth/session");
      if (s?.authenticationEnabled !== true || s.isAuthenticated !== true) throw new RequestError(401);
      if (staff && (!Array.isArray(s.roles) || s.roles.length !== 1
          || !["bliss.operator", "bliss.admin"].includes(s.roles[0]) || s.advertiserId)) throw new RequestError(403);
      if (staff && staffEmail !== undefined && s.email !== staffEmail) throw new RequestError(403);
      return s;
    }
    async function customer() {
      const s = await session();
      const profile = await request("/api/advertisers/me");
      if (!uuid(advertiserId) || profile?.advertiserId !== advertiserId || profile.authorityStatus !== "VERIFIED")
        throw new RequestError(403);
      return s;
    }
    return {
      async list() {
        customerAuthorized = transactionsEnabled; knownOffers.clear();
        await customer();
        const d = await request("/api/advertisers/my-custom-quotes");
        if (!Array.isArray(d?.items) || d.items.length > 20 || typeof d.paymentInitiated !== "boolean"
            || !d.items.every(o => !offerProblem(o)) || new Set(d.items.map(o => o.offerId)).size !== d.items.length)
          throw Error("Unable to verify the quotation response.");
        // Mine is itself guarded by the server acceptance switch, binding key and active business.
        customerAuthorized = true;
        for (const offer of d.items) knownOffers.set(offer.offerId, structuredClone(offer));
        return d.items;
      },
      async orders() {
        await session(true);
        const d = await request("/api/internal/custom-quote-desk/orders");
        if (!d || !["PRESENT", "ABSENT"].includes(d.schema) || !Array.isArray(d.items) || d.items.length > 50
          || (d.schema === "ABSENT" && d.items.length) || new Set(d.items.map(o => o?.offerId)).size !== d.items.length
          || !d.items.every(o => uuid(o?.offerId) && uuid(o.quoteId) && uuid(o.advertiserId) && label(o.orderReference)
            && Number.isInteger(o.offerVersion) && o.offerVersion > 0 && Object.hasOwn(states, o.offerState)
            && o.amountMinor > 0 && money(o.amountMinor, o.currency) && Number.isFinite(Date.parse(o.issuedAt))
            && Number.isFinite(Date.parse(o.expiresAt)) && Date.parse(o.expiresAt) > Date.parse(o.issuedAt)
            && (o.offerState !== "ACCEPTED" || Number.isFinite(Date.parse(o.acceptedAt)))
            && !fulfillmentProblem(o.fulfillment, o.capabilities, true) && !productionProblem(o) && typeof o.payment?.available === "boolean"
            && Array.isArray(o.payment.attempts) && o.payment.attempts.length <= 5
            && new Set(o.payment.attempts.map(a => a?.attempt)).size === o.payment.attempts.length
            && o.payment.attempts.every(a => Number.isInteger(a?.attempt) && a.attempt >= 1 && a.attempt <= 5
              && typeof a.bound === "boolean" && Array.isArray(a.events) && a.events.length <= 100 && a.events.every(code))
            && Array.isArray(o.payment.observations) && o.payment.observations.length <= 100 && o.payment.observations.every(code)))
          throw Error("Staff order evidence is incomplete. No payment or production state was inferred.");
        return d;
      },
      get transactionsEnabled() { return customerAuthorized; },
      async accept(body) {
        if (!customerAuthorized) throw Error("Quotation acceptance is not enabled. No request was sent.");
        if (!uuid(body?.offerId) || !uuid(body.idempotencyKey) || !HEX.test(body.offerDigest || "")
            || !HEX.test(body.termsSha256 || "") || body.acceptedExactTerms !== true
            || Object.keys(body).sort().join(",") !== "acceptedExactTerms,idempotencyKey,offerDigest,offerId,termsSha256")
          throw Error("Invalid acceptance request.");
        const known = knownOffers.get(body.offerId);
        if (known?.fulfillment && (known.fulfillment.stage !== "AWAITING_ACCEPTANCE" || !known.capabilities.acceptOffer))
          throw Error("The recorded fulfillment stage does not permit acceptance. No acceptance request was sent.");
        if (!transactionsEnabled && (!known || known.offerDigest !== body.offerDigest || known.termsSha256 !== body.termsSha256))
          throw Error("Refresh and review your own quotation before accepting.");
        const s = await customer();
        if (typeof s.csrfToken !== "string" || !s.csrfToken) throw new RequestError(403);
        const d = await request("/api/advertisers/my-custom-quotes/accept", {method: "POST", body, csrf: s.csrfToken});
        if (d?.paymentInitiated !== false || typeof d.replay !== "boolean" || offerProblem(d.offer)
            || d.offer.state !== "ACCEPTED" || d.offer.offerId !== body.offerId
            || d.offer.offerDigest !== body.offerDigest || d.offer.termsSha256 !== body.termsSha256)
          throw Error("Acceptance outcome is not confirmed. Retry only the same request.");
        knownOffers.set(d.offer.offerId, structuredClone(d.offer));
        return d;
      },
      async checkout(offer) {
        if (!customerAuthorized) throw Error("Read your protected quotation before requesting payment instructions. No request was sent.");
        const invalid = checkoutProblem(offer);
        if (invalid) throw Error(invalid);
        const known = knownOffers.get(offer.offerId);
        if ((known?.fulfillment && checkoutProblem(known)) || (!transactionsEnabled && (!known || checkoutProblem(known) || known.offerDigest !== offer.offerDigest
          || known.termsSha256 !== offer.termsSha256 || known.amountMinor !== offer.amountMinor || known.currency !== offer.currency)))
          throw Error("Refresh your own accepted quotation before requesting payment instructions.");
        const s = await customer();
        if (typeof s.csrfToken !== "string" || !s.csrfToken) throw new RequestError(403);
        const d = await request("/api/advertisers/my-custom-quotes/checkout", {method: "POST", body: {offerId: offer.offerId}, csrf: s.csrfToken});
        const url = checkoutUrl(d?.checkoutUrl);
        if (!url || !Number.isInteger(d.attempt) || d.attempt < 1 || d.attempt > 5 || typeof d.reused !== "boolean"
          || Object.keys(d).sort().join(",") !== "attempt,checkoutUrl,reused")
          throw Error("Payment instruction outcome is unverified. Retry this quotation only.");
        return {...d, checkoutUrl: url};
      },
      async preview(body) {
        if (commissionInputProblem(body) || extraCostsProblem(body?.extraCosts)) throw Error(commissionInputProblem(body) || extraCostsProblem(body.extraCosts));
        const s = await session(true);
        if (typeof s.csrfToken !== "string" || !s.csrfToken) throw new RequestError(403);
        const d = await request("/api/internal/custom-quote-desk/preview", {method: "POST", body, csrf: s.csrfToken});
        if (d?.quoteId !== body.quoteId || !HEX.test(d.previewSha256 || "") || d.offered !== false
            || d.shownToCustomer !== false || d.paymentInitiated !== false
            || !["SINGLE_PLACEMENT_ONLY", "PLACEMENT_AND_SERVICES"].includes(d.scope)
            || (d.status === "READY" && d.scope !== (body.extraCosts?.length ? "PLACEMENT_AND_SERVICES" : "SINGLE_PLACEMENT_ONLY"))
            || !["NOT_EVALUATED", "WITHIN_BUDGET", "EXCEEDS_BUDGET"].includes(d.customerBudget)
            || (d.costs !== undefined && d.costs !== null && (!Array.isArray(d.costs) || d.costs.length > 100
              || !d.costs.every(c => c && ["CREATOR_PLACEMENT", ...extraKinds].includes(c.kind) && typeof c.description === "string"
                && c.description.trim() && c.description.length <= 5000 && minor(c.amountMinor) && typeof c.evidence === "string" && c.evidence.length <= 5000)))
            || !Number.isInteger(d.offerVersion) || d.offerVersion < 1
            || !Array.isArray(d.informationRequired) || !Array.isArray(d.issuanceBlockers)
            || ![...d.informationRequired, ...d.issuanceBlockers].every(v => typeof v === "string")
            || !["READY", "INFORMATION_REQUIRED"].includes(d.status)
            || (d.status === "READY" && (d.informationRequired.length || !money(d.totalMinor, d.currency)
              || d.totalMinor <= 0 || ![d.subtotalMinor, d.marginMinor, d.taxMinor].every(minor)
              || d.subtotalMinor + d.marginMinor + d.taxMinor !== d.totalMinor)))
          throw Error("Unable to verify the server preview.");
        if (commissionPreviewProblem(d, body)) throw Error(commissionPreviewProblem(d, body));
        return d;
      },
      async issue(body) {
        const keys = "idempotencyKey,marginBasisPoints,previewSha256,quoteId,taxBasisPoints,taxJurisdiction,taxSourceReference,taxVerified,termsReviewed,validDays";
        if (!body || Object.keys(body).filter(k => k !== "extraCosts" && k !== "commissionBasisPoints").sort().join(",") !== keys || extraCostsProblem(body.extraCosts) || commissionInputProblem(body)
          || !uuid(body.quoteId) || !uuid(body.idempotencyKey)
          || !HEX.test(body.previewSha256 || "") || body.termsReviewed !== true || body.taxVerified !== true
          || typeof body.taxJurisdiction !== "string" || !body.taxJurisdiction.trim() || body.taxJurisdiction.length > 40
          || typeof body.taxSourceReference !== "string" || !body.taxSourceReference.trim() || body.taxSourceReference.length > 200
          || /[\u0000-\u001f\u007f]/.test(body.taxJurisdiction + body.taxSourceReference)
          || !Number.isInteger(body.marginBasisPoints) || body.marginBasisPoints < 0 || body.marginBasisPoints > 10000
          || !Number.isInteger(body.taxBasisPoints) || body.taxBasisPoints < 0 || body.taxBasisPoints > 10000
          || !Number.isInteger(body.validDays) || body.validDays < 1 || body.validDays > 30)
          throw Error("Invalid reviewed issuance request. No request was sent.");
        const s = await session(true);
        if (typeof s.csrfToken !== "string" || !s.csrfToken) throw new RequestError(403);
        const d = await request("/api/internal/custom-quote-desk/issue", {method: "POST", body, csrf: s.csrfToken});
        if (!uuid(d?.offerId) || d.quoteId !== body.quoteId || !Number.isInteger(d.offerVersion) || d.offerVersion < 1
          || !label(d.orderReference) || !money(d.amountMinor, d.currency) || d.amountMinor <= 0
          || !Number.isFinite(Date.parse(d.issuedAt)) || !Number.isFinite(Date.parse(d.expiresAt))
          || Date.parse(d.expiresAt) <= Date.parse(d.issuedAt) || typeof d.replay !== "boolean"
          || d.shownToCustomer !== false || d.paymentInitiated !== false
          || d.scope !== (body.extraCosts?.length ? "PLACEMENT_AND_SERVICES" : "SINGLE_PLACEMENT_ONLY"))
          throw Error("Issuance outcome is unverified. Retry only the original reviewed request.");
        return d;
      },
      async reconcile(body) {
        if (!body || Object.keys(body).join(",") !== "offerId" || !uuid(body.offerId))
          throw Error("Invalid reconciliation reference. No request was sent.");
        const s = await session(true);
        if (typeof s.csrfToken !== "string" || !s.csrfToken) throw new RequestError(403);
        const d = await request("/api/internal/custom-quote-desk/reconcile", {method: "POST", body, csrf: s.csrfToken});
        if (!Array.isArray(d?.recorded) || d.recorded.length > 100
          || !d.recorded.every(v => typeof v === "string" && /^[A-Z][A-Z0-9_]{0,95}$/.test(v)))
          throw Error("Payment observation response is unverified. No payment or fulfillment was inferred.");
        return d;
      }
    };
  }
  function createAcceptanceSession(offer, {adapter, storage, advertiserId, newKey = () => root.crypto.randomUUID()} = {}) {
    const storageKey = "alpha-custom-quote-request:" + advertiserId + ":" + offer.offerId;
    let body = null, pending = false, busy = false, complete = offer.state === "ACCEPTED";
    try {
      const saved = JSON.parse(storage?.getItem(storageKey) || "null");
      if (saved) {
        if (!uuid(saved.idempotencyKey) || saved.offerId !== offer.offerId || !HEX.test(saved.offerDigest || "")
            || !HEX.test(saved.termsSha256 || "") || saved.acceptedExactTerms !== true
            || Object.keys(saved).sort().join(",") !== "acceptedExactTerms,idempotencyKey,offerDigest,offerId,termsSha256")
          throw Error("Saved request is invalid.");
        body = Object.freeze(saved); pending = true;
        if (complete && body.offerDigest === offer.offerDigest && body.termsSha256 === offer.termsSha256) {
          pending = false;
          try { storage.removeItem(storageKey); } catch {}
        } else if (complete) complete = false;
      }
    } catch { throw Error("A saved acceptance request cannot be verified. Do not start another acceptance; contact ALPHA."); }
    return {
      get pending() { return pending; }, get busy() { return busy; }, get complete() { return complete; }, get body() { return body; },
      async submit(consent) {
        if (adapter.transactionsEnabled === false) throw Error("Quotation acceptance is not enabled. No request was sent.");
        if (busy || complete || consent !== true) throw Error("Review and agree to the exact terms first.");
        if (pending && (body.offerDigest !== offer.offerDigest || body.termsSha256 !== offer.termsSha256))
          throw Error("The displayed quotation changed while acceptance was unresolved. Contact ALPHA; no new request was sent.");
        if (!pending && acceptanceProblem(offer)) throw Error(acceptanceProblem(offer));
        // Persist before sending, so an interrupted response or reload never silently rotates the key.
        if (!storage) throw Error("Safe retry storage is unavailable. No acceptance was sent.");
        body ??= acceptanceBody(offer, newKey());
        storage.setItem(storageKey, JSON.stringify(body));
        busy = true; pending = true;
        try {
          const result = await adapter.accept(body);
          complete = true; pending = false;
          try { storage.removeItem(storageKey); } catch { /* A retained key can only replay the confirmed acceptance. */ }
          return result;
        } catch (error) {
          if (error instanceof RequestError && [400, 401, 403, 404, 409, 429].includes(error.status)) {
            pending = false;
            throw error;
          }
          throw Error("Acceptance outcome unknown. Retry the same request; do not start another acceptance.");
        } finally { busy = false; }
      }
    };
  }
  function createCheckoutSession(offer, {adapter, storage, advertiserId} = {}) {
    if (!uuid(advertiserId) || offerProblem(offer)) throw Error("A verified business and complete quotation are required for checkout recovery.");
    const storageKey = "alpha-custom-quote-checkout:" + advertiserId + ":" + offer.offerId;
    let reference = null, pending = false, busy = false, complete = false;
    try {
      const saved = JSON.parse(storage?.getItem(storageKey) || "null");
      if (saved) {
        if (Object.keys(saved).sort().join(",") !== "offerDigest,offerId,termsSha256" || saved.offerId !== offer.offerId
          || !uuid(saved.offerId) || !HEX.test(saved.offerDigest || "") || !HEX.test(saved.termsSha256 || ""))
          throw Error("Invalid saved checkout reference.");
        reference = Object.freeze(saved); pending = true;
      }
    } catch { throw Error("The prior checkout reference cannot be verified. Contact ALPHA before requesting another checkout."); }
    return {
      get pending() { return pending; }, get busy() { return busy; }, get complete() { return complete; }, get reference() { return reference; },
      async submit() {
        if (busy || complete) throw Error("This checkout request is already in progress or confirmed.");
        if (reference && (reference.offerDigest !== offer.offerDigest || reference.termsSha256 !== offer.termsSha256))
          throw Error("The quotation changed while checkout was unresolved. Contact ALPHA; no different checkout was requested.");
        const invalid = checkoutProblem(offer);
        if (invalid) throw Error(invalid);
        if (!storage || !adapter.transactionsEnabled) throw Error("Safe checkout recovery or protected quotation access is unavailable. No request was sent.");
        reference ??= Object.freeze({offerId: offer.offerId, offerDigest: offer.offerDigest, termsSha256: offer.termsSha256});
        try { storage.setItem(storageKey, JSON.stringify(reference)); }
        catch { throw Error("Safe checkout recovery storage could not be saved. No request was sent."); }
        busy = true; pending = true;
        try {
          const d = await adapter.checkout(offer);
          complete = true; pending = false;
          try { storage.removeItem(storageKey); } catch {}
          return d;
        } catch (e) {
          if (e instanceof RequestError) throw e;
          throw Error("Payment instruction outcome unknown. Retry this quotation only; do not create a different checkout.");
        } finally { busy = false; }
      }
    };
  }
  function add(parent, tag, text, className) {
    const node = document.createElement(tag); node.textContent = text;
    if (className) node.className = className;
    parent.append(node); return node;
  }
  function renderOffer(parent, offer) {
    const card = add(parent, "article", "", "commercial-card");
    add(card, "h3", offer.orderReference);
    add(card, "p", states[offer.state], "badge");
    const invalid = offerProblem(offer);
    if (invalid) { add(card, "p", invalid, "status error"); return card; }
    add(card, "p", money(offer.amountMinor, offer.currency), "commercial-total");
    add(card, "h4", offer.terms.scope === "SINGLE_PLACEMENT_ONLY" ? "One approved creator placement" : "Approved placement and evidence-backed services");
    for (const line of offer.terms.lines) add(card, "p", line.kind + ": " + line.description);
    const dl = add(card, "dl", "");
    const t = offer.terms;
    for (const [label, value] of [["Services", money(t.servicesMinor, t.currency)], ["Tax", money(t.taxMinor, t.currency)],
      ["Tax jurisdiction", t.taxJurisdiction], ["Tax basis", (t.taxBasisPoints / 100) + "%"],
      ["Total", money(t.totalMinor, t.currency)], ["Offer version", offer.offerVersion],
      ["Issued (UTC)", offer.issuedAt], ["Valid until (UTC)", offer.expiresAt], ["Validity period", t.validDays + " days"],
      ...(offer.acceptedAt ? [["Accepted (UTC)", offer.acceptedAt]] : [])]) {
      const row = add(dl, "div", ""); add(row, "dt", label); add(row, "dd", String(value));
    }
    const details = add(card, "details", "");
    add(details, "summary", "Exact issued terms and integrity reference");
    add(details, "pre", JSON.stringify(t, null, 2));
    add(details, "p", "Terms SHA-256: " + offer.termsSha256, "muted");
    add(details, "p", "Offer integrity reference: " + offer.offerDigest, "muted");
    add(card, "p", "Acceptance records agreement only. Payment instructions and fulfillment are separate steps; only authorized service evidence confirms their state.", "commercial-boundary");
    if (offer.fulfillment) {
      add(card, "h4", "Recorded fulfillment stage");
      add(card, "p", offer.fulfillment.stage);
      add(card, "p", "Next step: " + offer.fulfillment.nextStep + " · Actor: " + offer.fulfillment.nextActor);
      if (offer.fulfillment.stage === "DELIVERED") {
        add(card, "p", "Delivered artifact SHA-256: " + offer.fulfillment.deliveredArtifactSha256, "muted");
        add(card, "p", offer.capabilities.acceptDelivery
          ? "Delivery review is available through the service. This dashboard is read-only; no delivery acceptance was sent."
          : "Delivery acceptance is unavailable. Contact ALPHA for the recorded next step.");
      }
    }
    return card;
  }
  const exports = {TRANSACTIONS_ENABLED, states, uuid, money, extraCostsProblem, commissionInputProblem, commissionPreviewProblem, termsScopeProblem, checkoutReturnNotice, offerProblem, acceptanceProblem, acceptanceBody,
    checkoutProblem, checkoutUrl, RequestError, createAdapter, createAcceptanceSession, createCheckoutSession, renderOffer};
  if (typeof module !== "undefined") module.exports = exports;
  if (root) root.AlphaCommercial = exports;
})(typeof window === "undefined" ? null : window);
