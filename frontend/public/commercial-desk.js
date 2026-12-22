(() => {
  "use strict";
  const el = id => document.getElementById(id), commercial = window.AlphaCommercial, model = window.AlphaCommercialDesk;
  const access = el("desk-access-status"), workspace = el("desk-workspace"), refresh = el("desk-access-refresh");
  if (!commercial || !model || !access || !workspace) return;
  const form = el("commercial-preview-form"), result = el("desk-preview-result"), status = el("desk-preview-status");
  const previewButton = el("desk-preview"), issueButton = el("desk-issue"), retryButton = el("desk-issue-retry");
  const termsConsent = el("desk-terms-reviewed"), retryConsent = el("desk-retry-confirmed");
  const reconcileButton = el("desk-reconcile"), offerId = el("desk-offer-id"), observations = el("desk-observations");
  const ordersButton = el("desk-orders-refresh"), ordersPanel = el("desk-orders"), ordersStatus = el("desk-orders-status");
  let orders = new Map();
  const fields = ["desk-quote-id", "desk-commission", "desk-valid-days", "desk-tax-jurisdiction", "desk-tax-basis", "desk-tax-source", "desk-tax-verified", "desk-extra-costs"].map(el);
  let adapter = commercial.createAdapter();
  let generation = 0, authorized = false, busy = false, preview = null, exactTerms = null, issuance = null;
  const add = (parent, tag, text) => { const n = document.createElement(tag); n.textContent = text; parent.append(n); return n; };
  const notice = (node, text, error = false) => { node.textContent = text; node.classList.toggle("error", error); };
  function input() {
    let extras;
    try { extras = JSON.parse(el("desk-extra-costs").value.trim() || "[]"); } catch { extras = null; }
    const rate = el("desk-commission").value.trim();
    return {quoteId: el("desk-quote-id").value.trim(), marginBasisPoints: 0,
      commissionBasisPoints: rate === "" ? null : Number(rate),
      taxJurisdiction: el("desk-tax-jurisdiction").value.trim(), taxBasisPoints: Number(el("desk-tax-basis").value),
      taxSourceReference: el("desk-tax-source").value.trim(), taxVerified: el("desk-tax-verified").checked,
      validDays: Number(el("desk-valid-days").value), ...(Array.isArray(extras) && !extras.length ? {} : {extraCosts: extras})};
  }
  function restoreInputs(body) {
    const values = [body.quoteId, Object.hasOwn(body, "commissionBasisPoints") ? body.commissionBasisPoints : "", body.validDays, body.taxJurisdiction, body.taxBasisPoints, body.taxSourceReference, body.taxVerified,
      body.extraCosts ? JSON.stringify(body.extraCosts, null, 2) : ""];
    fields.forEach((f, i) => f.type === "checkbox" ? f.checked = values[i] : f.value = String(values[i]));
  }
  function controls() {
    const pending = issuance?.pending === true;
    fields.forEach(f => f.disabled = !authorized || busy || pending);
    previewButton.disabled = !authorized || busy;
    refresh.disabled = busy;
    termsConsent.disabled = !authorized || busy || !exactTerms || pending || issuance?.complete === true;
    issueButton.disabled = termsConsent.disabled || !termsConsent.checked || !issuance || typeof adapter.issue !== "function";
    retryConsent.disabled = !authorized || busy || !pending;
    retryButton.disabled = retryConsent.disabled || !retryConsent.checked || typeof adapter.issue !== "function";
    reconcileButton.disabled = !authorized || busy || typeof adapter.reconcile !== "function" || !commercial.uuid(offerId.value.trim());
    if (orders.has(offerId.value.trim()) && !orders.get(offerId.value.trim()).capabilities.reconcile) reconcileButton.disabled = true;
    ordersButton.disabled = !authorized || busy;
    offerId.disabled = !authorized || busy;
    el("desk-recovery").hidden = !pending;
    if (pending) el("desk-recovery-reference").textContent = "Saved quote: " + issuance.body.quoteId
      + (Object.hasOwn(issuance.body, "commissionBasisPoints") ? " · Saved commission: " + issuance.body.commissionBasisPoints + " basis points" : " · Legacy request with margin: " + issuance.body.marginBasisPoints + " basis points")
      + " · Preview: " + issuance.body.previewSha256 + " · Request key: " + issuance.body.idempotencyKey;
  }
  function clearPreview() {
    preview = null; exactTerms = null; termsConsent.checked = false;
    result.replaceChildren(); el("desk-exact-terms").replaceChildren();
    notice(el("desk-terms-status"), "Exact server terms have not been verified. Issuance is unavailable.");
  }
  async function load() {
    if (busy) return;
    const current = ++generation;
    authorized = false; workspace.hidden = true; clearPreview(); controls(); refresh.disabled = true;
    orders.clear(); ordersPanel.replaceChildren(); notice(ordersStatus, "No staff orders requested.");
    el("desk-issued-result").replaceChildren(); observations.replaceChildren(); retryConsent.checked = false;
    notice(access, "Checking your secure staff session…");
    try {
      const options = {credentials: "same-origin", cache: "no-store", redirect: "error", signal: AbortSignal.timeout(15000)};
      const response = await fetch("/api/auth/session", options), s = response.ok ? await response.json() : null;
      if (current !== generation) return;
      if (s?.authenticationEnabled !== true || s.isAuthenticated !== true) throw Error("Sign in with your authorized staff account.");
      if (!Array.isArray(s.roles) || s.roles.length !== 1 || !["bliss.operator", "bliss.admin"].includes(s.roles[0]) || s.advertiserId)
        throw Error("This account is not authorized for the staff Commercial Desk.");
      const r = await fetch("/api/internal/creative-readiness", options);
      if (!r.ok) throw Error("Staff access is disabled or unavailable. No commercial data was loaded.");
      const readiness = await r.json();
      if (current !== generation) return;
      if (readiness?.commercialConfiguration?.staffPreparation !== true) throw Error("Staff commercial preparation is not enabled.");
      authorized = true; workspace.hidden = false; issuance = null;
      adapter = commercial.createAdapter({staffEmail: s.email});
      try {
        const key = await model.staffStorageKey(s);
        if (current !== generation) return;
        issuance = model.createIssuanceSession({adapter, storage: window.sessionStorage, storageKey: key});
        if (issuance.pending) {
          restoreInputs(issuance.body);
          notice(el("desk-issue-status"), "An issuance is unconfirmed. The saved request is frozen; refresh reads safely or explicitly retry that same request.", true);
        } else notice(el("desk-issue-status"), "No saved issuance in this tab. If a previous request is unconfirmed, verify protected order readback or contact ALPHA before preparing another.");
      } catch (e) {
        if (current !== generation) return;
        notice(el("desk-issue-status"), e.message + " Preview and explicit reconciliation remain separate.", true);
      }
      notice(access, "Protected staff access confirmed. Every action remains subject to fresh server authorization and commercial gates.");
      notice(status, issuance?.pending ? "Saved inputs restored. Preview is a separate read and does not retry issuance." : "No preview requested.");
      notice(el("desk-reconcile-status"), typeof adapter.reconcile === "function" ? "No reconciliation requested." : "Supported reconciliation is not available in this frontend adapter. No request was sent.");
    } catch (e) { if (current === generation) notice(access, e.message, true); }
    finally { if (current === generation) { controls(); refresh.disabled = false; } }
  }
  function rows(parent, values) {
    const dl = add(parent, "dl", "");
    for (const [label, value] of values) {
      const row = add(dl, "div", ""); add(row, "dt", label); add(row, "dd", value == null ? "Not available" : String(value));
    }
  }
  ordersButton.addEventListener("click", async () => {
    if (!authorized || busy) return;
    const current = generation;
    busy = true; orders.clear(); ordersPanel.replaceChildren(); controls();
    notice(ordersStatus, "Reading protected staff order evidence…");
    try {
      const d = await adapter.orders();
      if (current !== generation) return;
      for (const o of d.items) {
        orders.set(o.offerId, o);
        const card = add(ordersPanel, "article", ""); card.className = "commercial-card";
        add(card, "h3", o.orderReference);
        rows(card, [["Offer ID", o.offerId], ["Offer state", o.offerState], ["Amount", commercial.money(o.amountMinor, o.currency)],
          ["Fulfillment stage", o.fulfillment.stage], ["Next step", o.fulfillment.nextStep], ["Next actor", o.fulfillment.nextActor],
          ["Production authorized", o.fulfillment.productionAuthorized ? "Yes, gate only" : "No"],
          ["Reconciliation available", o.capabilities.reconcile ? "Yes" : "No"],
          ["Payment review required", o.capabilities.resolvePaymentReview ? "Yes" : "No"]]);
        if (o.production) {
          add(card, "h4", "Recorded production history (read-only)");
          rows(card, [["Production order ID", o.production.orderId], ["Production recording capability",
            o.capabilities.recordProduction ? "Reported available; no action in this dashboard" : "Unavailable"]]);
          if (!o.production.events.length) add(card, "p", "No production lifecycle events recorded.");
          for (const e of o.production.events) add(card, "p", "Recorded event: " + e.event
            + (e.artifactSha256 ? " · Artifact SHA-256: " + e.artifactSha256 : ""));
        }
        add(card, "p", o.payment.available ? "Recorded payment evidence available" : "Payment evidence schema unavailable");
        for (const a of o.payment.attempts) add(card, "p", "Attempt " + a.attempt + " · " + (a.bound ? "Bound" : "Unbound") + " · " + a.events.join(", "));
        for (const observation of o.payment.observations) add(card, "p", "Recorded observation: " + observation);
        const select = add(card, "button", "Select offer for explicit reconciliation"); select.type = "button";
        select.disabled = !o.capabilities.reconcile;
        select.addEventListener("click", () => {
          if (!authorized || busy || current !== generation || select.disabled) return;
          offerId.value = o.offerId; observations.replaceChildren(); controls();
          notice(el("desk-reconcile-status"), "Offer selected. Reconciliation requires a separate explicit action.");
        });
      }
      notice(ordersStatus, d.schema === "ABSENT" ? "Custom-quotation schema unavailable. No order state inferred."
        : d.items.length + " staff order(s) read. No reconciliation or manufacture requested.");
      el("desk-list-availability").textContent = "Protected staff order readback is available above when supported by the server. Issuance alone never proves acceptance.";
    } catch (e) { if (current === generation) notice(ordersStatus, e.message, true); }
    finally { if (current === generation) { busy = false; controls(); } }
  });
  async function renderPreview(d, body, current) {
    add(result, "h3", d.status === "READY" ? "Server preview ready" : "More evidence required");
    add(result, "p", "Scope: " + d.scope + ". Customer budget: " + d.customerBudget + ". Budget does not change the price.");
    rows(result, [["Currency", d.currency], ["Sourced cost subtotal", commercial.money(d.subtotalMinor, d.currency)],
      ["Legacy margin", commercial.money(d.marginMinor, d.currency)], ["Tax", commercial.money(d.taxMinor, d.currency)],
      ["Total", commercial.money(d.totalMinor, d.currency)], ["Offer version", d.offerVersion], ["Preview integrity reference", d.previewSha256]]);
    for (const cost of d.costs || []) rows(result, [["Cost kind", cost.kind], ["Description", cost.description],
      ["Sourced cost", commercial.money(cost.amountMinor, d.currency)], ["Evidence reference", cost.evidence]]);
    for (const blocker of [...d.informationRequired, ...d.issuanceBlockers]) add(result, "p", blocker);
    try {
      const terms = await model.reviewTerms(d, body);
      if (current !== generation) return;
      if (d.commission && Object.hasOwn(body, "commissionBasisPoints")) {
        rows(result, [["Commission", d.commission.requestedBasisPoints + " basis points"],
          ["ALPHA allocation", commercial.money(d.commission.alphaMinor, d.currency)],
          ["Creator allocation", commercial.money(d.commission.creatorMinor, d.currency)]]);
      }
      exactTerms = terms;
      const parent = el("desk-exact-terms");
      add(parent, "h3", terms.orderReference);
      for (const line of terms.lines) add(parent, "p", line.description);
      rows(parent, [["Services", commercial.money(terms.servicesMinor, terms.currency)], ["Tax", commercial.money(terms.taxMinor, terms.currency)],
        ["Total", commercial.money(terms.totalMinor, terms.currency)], ["Tax jurisdiction", terms.taxJurisdiction],
        ["Tax basis", terms.taxBasisPoints + " basis points"], ["Validity", terms.validDays + " days"], ["Offer version", terms.offerVersion]]);
      const details = add(parent, "details", ""); add(details, "summary", "Exact server document and verified integrity reference");
      add(details, "pre", d.termsJson); add(details, "p", "Terms SHA-256: " + d.termsSha256);
      notice(el("desk-terms-status"), "Exact server document integrity verified against its SHA-256; amounts, scope, commission evidence, tax and validity match this preview. Agreement only; no payment instructions.");
    } catch (e) { if (current === generation) notice(el("desk-terms-status"), e.message, true); }
  }
  form.addEventListener("input", () => {
    if (busy || issuance?.pending) return;
    generation++; clearPreview(); notice(status, "Inputs changed. Request a fresh server preview."); controls();
  });
  form.addEventListener("submit", async event => {
    event.preventDefault();
    if (!authorized || busy) return;
    const body = input(), problem = model.inputProblem(body);
    if (problem) { notice(status, problem, true); return; }
    const current = ++generation;
    busy = true; clearPreview(); controls(); notice(status, "Requesting the evidence-backed preview…");
    try {
      const d = await adapter.preview(body);
      if (current !== generation) return;
      preview = d; await renderPreview(d, body, current);
      if (current === generation) notice(status, "Preview only. No offer issued or shown to the customer. No payment initiated.");
    } catch (e) { if (current === generation) notice(status, e.message, true); }
    finally { if (current === generation) { busy = false; controls(); } }
  });
  async function issue(retry) {
    if (!authorized || busy || !issuance || (retry ? retryButton.disabled : issueButton.disabled)) return;
    const current = generation;
    busy = true; controls(); notice(el("desk-issue-status"), retry ? "Retrying only the saved issuance request…" : "Saving the exact reviewed request before issuance…");
    try {
      const d = await issuance.submit({input: input(), preview, reviewed: termsConsent.checked, retryConfirmed: retry && retryConsent.checked});
      if (current !== generation) return;
      const parent = el("desk-issued-result"); parent.replaceChildren();
      add(parent, "h3", d.replay ? "Server confirmed the same issued offer" : "Server confirmed issuance");
      rows(parent, [["Issued offer ID", d.offerId], ["Quote ID", d.quoteId], ["Order reference", d.orderReference],
        ["Offer version", d.offerVersion], ["Amount", commercial.money(d.amountMinor, d.currency)],
        ["Issued (UTC)", d.issuedAt], ["Expires (UTC)", d.expiresAt], ["Replay", d.replay ? "Yes" : "No"]]);
      offerId.value = d.offerId;
      notice(el("desk-issue-status"), "Offer issuance confirmed. No customer acceptance or payment is implied. Refresh staff access before preparing another issuance.");
      clearPreview();
      issuance.acknowledgeDisplayed();
    } catch (e) { if (current === generation) notice(el("desk-issue-status"), e.message, true); }
    finally { if (current === generation) { busy = false; retryConsent.checked = false; controls(); } }
  }
  issueButton.addEventListener("click", () => issue(false));
  retryButton.addEventListener("click", () => issue(true));
  termsConsent.addEventListener("change", controls); retryConsent.addEventListener("change", controls);
  offerId.addEventListener("input", () => {
    observations.replaceChildren(); notice(el("desk-reconcile-status"), "Offer ID changed. Request a fresh explicit reconciliation."); controls();
  });
  el("desk-reconcile-form").addEventListener("submit", async event => {
    event.preventDefault();
    if (!authorized || busy || reconcileButton.disabled) return;
    const id = offerId.value.trim(), current = generation;
    busy = true; observations.replaceChildren(); controls();
    notice(el("desk-reconcile-status"), "Requesting explicit server reconciliation for " + id + "…");
    try {
      const d = await adapter.reconcile({offerId: id});
      if (current !== generation) return;
      if (!Array.isArray(d?.recorded)) throw Error("No verified recorded observations returned.");
      add(observations, "h3", "Recorded server observations for " + id);
      for (const record of d.recorded) {
        const card = add(observations, "article", "");
        add(card, "h4", "Server observation"); add(card, "pre", JSON.stringify(record, null, 2));
      }
      notice(el("desk-reconcile-status"), d.recorded.length ? d.recorded.length + " server observation(s) recorded. No fulfillment state is inferred."
        : "The server recorded no new observations. This is not confirmation of payment or non-payment.");
    } catch (e) { if (current === generation) notice(el("desk-reconcile-status"), e.message + " No payment or fulfillment outcome inferred.", true); }
    finally { if (current === generation) { busy = false; controls(); } }
  });
  refresh.addEventListener("click", load);
  window.addEventListener("pagehide", () => {
    generation++; authorized = false; workspace.hidden = true; clearPreview(); observations.replaceChildren(); el("desk-issued-result").replaceChildren();
    orders.clear(); ordersPanel.replaceChildren();
  });
  window.addEventListener("pageshow", event => { if (event.persisted) { busy = false; load(); } });
  load();
})();
