(function (root) {
  "use strict";
  const commercial = root?.AlphaCommercial || require("./commercial-quotes.js");
  const uuid = v => typeof v === "string" && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(v) && v !== "00000000-0000-0000-0000-000000000000";
  const hex = v => typeof v === "string" && /^[0-9a-f]{64}$/.test(v);
  const minor = v => Number.isSafeInteger(v) && v >= 0;
  const keys = "idempotencyKey,marginBasisPoints,previewSha256,quoteId,taxBasisPoints,taxJurisdiction,taxSourceReference,taxVerified,termsReviewed,validDays";
  const boundedText = (v, max) => typeof v === "string" && v.trim() === v && v.length > 0 && v.length <= max && !/[\x00-\x1f\x7f]/.test(v);
  function inputProblem(b) {
    if (commercial.commissionInputProblem(b)) return commercial.commissionInputProblem(b);
    if (b && commercial.extraCostsProblem(b.extraCosts)) return commercial.extraCostsProblem(b.extraCosts);
    return !b || !uuid(b.quoteId) || !boundedText(b.taxJurisdiction, 40) || !boundedText(b.taxSourceReference, 200)
      || ![b.marginBasisPoints, b.taxBasisPoints].every(v => Number.isInteger(v) && v >= 0 && v <= 10000)
      || !Number.isInteger(b.validDays) || b.validDays < 1 || b.validDays > 30 || b.taxVerified !== true
      ? "Enter an approved quote ID and reviewed margin, tax evidence and validity." : null;
  }
  function requestProblem(b) {
    return inputProblem(b) || (!hex(b.previewSha256) || !uuid(b.idempotencyKey) || b.termsReviewed !== true
      || Object.keys(b).filter(k => k !== "extraCosts" && k !== "commissionBasisPoints").sort().join(",") !== keys ? "The saved issuance request cannot be verified. Contact ALPHA; do not start another issuance." : null);
  }
  async function sha256(text, cryptoImpl = root?.crypto) {
    if (!cryptoImpl?.subtle) throw Error("Exact-term integrity verification is unavailable.");
    return Array.from(new Uint8Array(await cryptoImpl.subtle.digest("SHA-256", new TextEncoder().encode(text))), b => b.toString(16).padStart(2, "0")).join("");
  }
  async function reviewTerms(p, input, cryptoImpl) {
    if (inputProblem(input) || !p || p.quoteId !== input.quoteId || p.status !== "READY" || !hex(p.previewSha256)
        || p.issuable !== true || !Array.isArray(p.informationRequired) || p.informationRequired.length
        || !Array.isArray(p.issuanceBlockers) || p.issuanceBlockers.length)
      throw Error("The server has not authorized issuance of this preview.");
    if (commercial.commissionPreviewProblem(p, input)) throw Error(commercial.commissionPreviewProblem(p, input));
    // Hash the server's original document bytes, not a re-serialization that can change escaping or key order.
    if (!boundedText(p.termsJson, 50000) || !hex(p.termsSha256) || await sha256(p.termsJson, cryptoImpl) !== p.termsSha256)
      throw Error("Exact server terms and a matching terms SHA-256 are unavailable. Issuance remains disabled.");
    let t;
    try { t = JSON.parse(p.termsJson); } catch { throw Error("Exact server terms cannot be read. Issuance remains disabled."); }
    if (t?.schema !== "alpha.custom-quote-terms/v1" || commercial.termsScopeProblem(t)
        || t.scope !== (input.extraCosts?.length ? "PLACEMENT_AND_SERVICES" : "SINGLE_PLACEMENT_ONLY")
        || !boundedText(t.orderReference, 200) || t.offerVersion !== p.offerVersion || t.currency !== p.currency
        || !/^[A-Z]{3}$/.test(t.currency) || !minor(t.servicesMinor) || !minor(t.taxMinor) || !minor(t.totalMinor)
        || t.totalMinor <= 0 || t.totalMinor !== p.totalMinor || t.taxMinor !== p.taxMinor
        || t.servicesMinor !== p.subtotalMinor + p.marginMinor || t.servicesMinor + t.taxMinor !== t.totalMinor
        || t.taxJurisdiction !== input.taxJurisdiction || t.taxBasisPoints !== input.taxBasisPoints || t.validDays !== input.validDays
        || t.agreementOnly !== true || t.paymentInstructionsIncluded !== false
        || !Array.isArray(t.lines) || !t.lines.length || !t.lines.every(l => boundedText(l.description, 5000))
        || JSON.stringify(t.lines.filter(l => l.kind !== "CREATOR_PLACEMENT").map(l => ({kind: l.kind, description: l.description})))
          !== JSON.stringify((input.extraCosts || []).map(l => ({kind: l.kind, description: l.description.trim()}))))
      throw Error("Exact terms do not match this server preview. Issuance remains disabled.");
    return t;
  }
  async function staffStorageKey(session, cryptoImpl) {
    if (session?.authenticationEnabled !== true || session.isAuthenticated !== true || session.advertiserId
        || !Array.isArray(session.roles) || session.roles.length !== 1 || !["bliss.operator", "bliss.admin"].includes(session.roles[0])
        || !boundedText(session.email, 320)) throw Error("A staff session email is required for identity-scoped issuance recovery.");
    return "alpha-staff-issuance:v1:" + await sha256(session.email, cryptoImpl);
  }
  function createIssuanceSession({adapter, storage, storageKey, newKey = () => root.crypto.randomUUID()} = {}) {
    let body = null, busy = false, complete = false;
    if (!storage || !boundedText(storageKey, 200)) throw Error("Safe issuance recovery storage is unavailable. No issuance was sent.");
    try {
      const saved = JSON.parse(storage.getItem(storageKey) || "null");
      if (saved) {
        if (requestProblem(saved)) throw Error("Invalid request");
        if (saved.extraCosts) saved.extraCosts = Object.freeze(saved.extraCosts.map(x => Object.freeze(x)));
        body = Object.freeze(saved);
      }
    } catch { throw Error("Saved issuance recovery cannot be verified. Contact ALPHA; do not start another issuance."); }
    return {
      get body() { return body; }, get pending() { return !!body && !complete; }, get busy() { return busy; }, get complete() { return complete; },
      acknowledgeDisplayed() {
        if (!complete) throw Error("Issuance is not confirmed.");
        try { storage.removeItem(storageKey); } catch { /* Retaining this key permits only the same confirmed replay. */ }
      },
      async submit({input, preview, reviewed = false, retryConfirmed = false, cryptoImpl} = {}) {
        if (busy || complete) throw Error("An issuance is already running or confirmed. No new request was sent.");
        if (typeof adapter?.issue !== "function") throw Error("Issuance is unavailable in this workspace. No request was sent.");
        if (body) {
          if (!retryConfirmed) throw Error("Confirm an explicit retry of the saved request. No request was sent.");
        } else {
          if (!reviewed) throw Error("Review and confirm the exact server terms first.");
          // Legacy shape is recoverable only from a frozen saved request, never a new issuance.
          if (!input || !Object.hasOwn(input, "commissionBasisPoints") || commercial.commissionInputProblem(input))
            throw Error("Enter an explicit commission from 2000 to 2500 basis points (20–25%) and zero legacy margin. No issuance was sent.");
          await reviewTerms(preview, input, cryptoImpl);
          if (busy || body) throw Error("Another issuance has started. No new request was sent.");
          body = Object.freeze({quoteId: input.quoteId, marginBasisPoints: input.marginBasisPoints,
            taxJurisdiction: input.taxJurisdiction, taxBasisPoints: input.taxBasisPoints, taxSourceReference: input.taxSourceReference,
            taxVerified: input.taxVerified, validDays: input.validDays, previewSha256: preview.previewSha256,
            idempotencyKey: newKey(), termsReviewed: true,
            commissionBasisPoints: input.commissionBasisPoints,
            ...(input.extraCosts?.length ? {extraCosts: Object.freeze(input.extraCosts.map(x => Object.freeze({...x})))} : {})});
          if (requestProblem(body)) { body = null; throw Error("Invalid issuance request. No request was sent."); }
        }
        // Retain even a definitive refusal; a response received after pagehide must remain recoverable until displayed.
        try { storage.setItem(storageKey, JSON.stringify(body)); }
        catch { throw Error("Recovery storage could not be saved. No issuance was sent. Keep this workspace open."); }
        busy = true;
        try {
          const result = await adapter.issue(body);
          complete = true;
          return result;
        } catch (e) {
          throw Error("Issuance is not confirmed. The exact request and key are retained. Refresh access or explicitly retry the same request; do not create a replacement. " + e.message);
        } finally { busy = false; }
      }
    };
  }
  const api = {inputProblem, requestProblem, reviewTerms, sha256, staffStorageKey, createIssuanceSession};
  if (typeof module !== "undefined") module.exports = api;
  if (root) root.AlphaCommercialDesk = api;
})(typeof window === "undefined" ? null : window);
