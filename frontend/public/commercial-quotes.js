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
    if (!offer || !uuid(offer.offerId) || !HEX.test(offer.offerDigest || "") || !HEX.test(offer.termsSha256 || "")
        || !Object.hasOwn(states, offer.state) || !Number.isInteger(offer.offerVersion) || offer.offerVersion < 1
        || !Number.isInteger(offer.currentVersion) || offer.currentVersion < offer.offerVersion
        || typeof offer.orderReference !== "string" || !offer.orderReference.trim()
        || !minor(offer.amountMinor) || offer.amountMinor === 0 || !money(offer.amountMinor, offer.currency)
        || !Number.isFinite(Date.parse(offer.expiresAt)) || !Number.isFinite(Date.parse(offer.issuedAt))
        || Date.parse(offer.expiresAt) <= Date.parse(offer.issuedAt))
      return "The quotation is incomplete. Acceptance is unavailable.";
    const t = offer.terms;
    if (t?.schema !== "alpha.custom-quote-terms/v1" || t.scope !== "SINGLE_PLACEMENT_ONLY"
        || t.orderReference !== offer.orderReference || t.offerVersion !== offer.offerVersion
        || t.currency !== offer.currency || t.totalMinor !== offer.amountMinor
        || !Array.isArray(t.lines) || !t.lines.length
        || !t.lines.every(l => l?.kind === "CREATOR_PLACEMENT" && typeof l.description === "string" && l.description.trim())
        || !minor(t.servicesMinor) || t.servicesMinor === 0 || !minor(t.taxMinor)
        || t.servicesMinor + t.taxMinor !== t.totalMinor
        || typeof t.taxJurisdiction !== "string" || !t.taxJurisdiction.trim()
        || !Number.isInteger(t.taxBasisPoints) || t.taxBasisPoints < 0
        || !Number.isInteger(t.validDays) || t.validDays < 1 || t.validDays > 30
        || t.agreementOnly !== true || t.paymentInstructionsIncluded !== false)
      return "Exact issued terms are missing or inconsistent. Acceptance is unavailable.";
    if (offer.state === "ACCEPTED" && !Number.isFinite(Date.parse(offer.acceptedAt)))
      return "Acceptance confirmation is incomplete. Refresh the quotation.";
    return null;
  }
  function acceptanceProblem(offer, now = Date.now()) {
    const invalid = offerProblem(offer);
    if (invalid) return invalid;
    if (offer.state === "ACCEPTED") return "This quotation is already accepted.";
    if (offer.state === "SUPERSEDED" || offer.offerVersion !== offer.currentVersion) return "Review the revised quotation before accepting.";
    if (!Number.isFinite(now) || offer.state === "EXPIRED" || now >= Date.parse(offer.expiresAt)) return "This quotation has expired.";
    return null;
  }
  function acceptanceBody(offer, key) {
    if (offerProblem(offer) || !uuid(key)) throw Error("Invalid acceptance request.");
    return Object.freeze({offerId: offer.offerId, offerDigest: offer.offerDigest, termsSha256: offer.termsSha256,
      idempotencyKey: key, acceptedExactTerms: true});
  }
  class RequestError extends Error {
    constructor(status) {
      super(status === 401 ? "Your session expired. Sign in again."
        : status === 403 ? "This commercial feature is disabled or your account is not authorized."
        : status === 404 ? "This quotation is not available to your account."
        : status === 429 ? "Please wait before trying again."
        : "Commercial service unavailable. Try again later.");
      this.status = status;
    }
  }
  function createAdapter({fetchImpl = root.fetch.bind(root), advertiserId, transactionsEnabled = TRANSACTIONS_ENABLED} = {}) {
    async function request(path, {method = "GET", body, csrf} = {}) {
      const response = await fetchImpl(path, {method, credentials: "same-origin", cache: "no-store", redirect: "error",
        signal: AbortSignal.timeout(15000), headers: {Accept: "application/json",
          ...(body ? {"Content-Type": "application/json", "X-CSRF-TOKEN": csrf} : {})},
        ...(body ? {body: JSON.stringify(body)} : {})});
      if (!response.ok) throw new RequestError(response.status);
      return response.json();
    }
    async function session(staff = false) {
      const s = await request("/api/auth/session");
      if (s?.authenticationEnabled !== true || s.isAuthenticated !== true) throw new RequestError(401);
      if (staff && (!Array.isArray(s.roles) || s.roles.length !== 1
          || !["bliss.operator", "bliss.admin"].includes(s.roles[0]) || s.advertiserId)) throw new RequestError(403);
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
        await customer();
        const d = await request("/api/advertisers/my-custom-quotes");
        if (!Array.isArray(d?.items) || d.items.length > 20 || d.paymentInitiated !== false
            || !d.items.every(o => !offerProblem(o)) || new Set(d.items.map(o => o.offerId)).size !== d.items.length)
          throw Error("Unable to verify the quotation response.");
        return d.items;
      },
      get transactionsEnabled() { return transactionsEnabled; },
      async accept(body) {
        if (!transactionsEnabled) throw Error("Quotation acceptance is not enabled. No request was sent.");
        if (!uuid(body?.offerId) || !uuid(body.idempotencyKey) || !HEX.test(body.offerDigest || "")
            || !HEX.test(body.termsSha256 || "") || body.acceptedExactTerms !== true
            || Object.keys(body).sort().join(",") !== "acceptedExactTerms,idempotencyKey,offerDigest,offerId,termsSha256")
          throw Error("Invalid acceptance request.");
        const s = await customer();
        if (typeof s.csrfToken !== "string" || !s.csrfToken) throw new RequestError(403);
        const d = await request("/api/advertisers/my-custom-quotes/accept", {method: "POST", body, csrf: s.csrfToken});
        if (d?.paymentInitiated !== false || typeof d.replay !== "boolean" || offerProblem(d.offer)
            || d.offer.state !== "ACCEPTED" || d.offer.offerId !== body.offerId
            || d.offer.offerDigest !== body.offerDigest || d.offer.termsSha256 !== body.termsSha256)
          throw Error("Acceptance outcome is not confirmed. Retry only the same request.");
        return d;
      },
      async preview(body) {
        const s = await session(true);
        if (typeof s.csrfToken !== "string" || !s.csrfToken) throw new RequestError(403);
        const d = await request("/api/internal/custom-quote-desk/preview", {method: "POST", body, csrf: s.csrfToken});
        if (d?.quoteId !== body.quoteId || !HEX.test(d.previewSha256 || "") || d.offered !== false
            || d.shownToCustomer !== false || d.paymentInitiated !== false
            || d.scope !== "SINGLE_PLACEMENT_ONLY" || d.customerBudget !== "NOT_EVALUATED"
            || !Number.isInteger(d.offerVersion) || d.offerVersion < 1
            || !Array.isArray(d.informationRequired) || !Array.isArray(d.issuanceBlockers)
            || ![...d.informationRequired, ...d.issuanceBlockers].every(v => typeof v === "string")
            || !["READY", "INFORMATION_REQUIRED"].includes(d.status)
            || (d.status === "READY" && (d.informationRequired.length || !money(d.totalMinor, d.currency)
              || d.totalMinor <= 0 || ![d.subtotalMinor, d.marginMinor, d.taxMinor].every(minor)
              || d.subtotalMinor + d.marginMinor + d.taxMinor !== d.totalMinor)))
          throw Error("Unable to verify the server preview.");
        return d;
      }
    };
  }
  function createAcceptanceSession(offer, {adapter, storage, advertiserId, newKey = () => root.crypto.randomUUID()} = {}) {
    const storageKey = "alpha-custom-quote-request:" + advertiserId + ":" + offer.offerId;
    let body = null, pending = false, busy = false, complete = false;
    try {
      const saved = JSON.parse(storage?.getItem(storageKey) || "null");
      if (saved) {
        if (!uuid(saved.idempotencyKey) || saved.offerId !== offer.offerId || !HEX.test(saved.offerDigest || "")
            || !HEX.test(saved.termsSha256 || "") || saved.acceptedExactTerms !== true
            || Object.keys(saved).sort().join(",") !== "acceptedExactTerms,idempotencyKey,offerDigest,offerId,termsSha256")
          throw Error("Saved request is invalid.");
        body = Object.freeze(saved); pending = true;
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
          if (error instanceof RequestError && [400, 401, 403, 404, 409, 429].includes(error.status)) throw error;
          throw Error("Acceptance outcome unknown. Retry the same request; do not start another acceptance.");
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
    add(card, "h4", "One creator placement");
    for (const line of offer.terms.lines) add(card, "p", line.description);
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
    add(card, "p", "Agreement only. No payment is initiated. Payment instructions and fulfillment are not available for this quotation.", "commercial-boundary");
    return card;
  }
  const exports = {TRANSACTIONS_ENABLED, states, uuid, money, checkoutReturnNotice, offerProblem, acceptanceProblem, acceptanceBody,
    RequestError, createAdapter, createAcceptanceSession, renderOffer};
  if (typeof module !== "undefined") module.exports = exports;
  if (root) root.AlphaCommercial = exports;
})(typeof window === "undefined" ? null : window);
