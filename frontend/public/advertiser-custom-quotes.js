(() => {
  "use strict";
  const commercial = window.AlphaCommercial, el = id => document.getElementById(id);
  const section = el("custom-quotes"), list = el("custom-quote-list"), status = el("custom-quote-status"), refresh = el("custom-quote-refresh");
  if (!commercial || !section || !list || !status || !refresh) return;
  const returnNotice = el("custom-quote-return-notice");
  let generation = 0, busy = false, sessions = [], controls = [];
  const add = (parent, tag, text) => {
    const node = document.createElement(tag); node.textContent = text; parent.append(node); return node;
  };
  const flight = () => busy || sessions.some(s => s.busy);
  function syncAll() { controls.forEach(sync => sync()); refresh.disabled = flight(); }
  function clear() {
    generation++; busy = false; sessions = []; controls = []; list.replaceChildren(); section.hidden = true;
    if (returnNotice) { returnNotice.hidden = true; returnNotice.textContent = ""; }
    status.textContent = ""; refresh.disabled = false;
  }
  function recoveryStorage() {
    try { return window.sessionStorage; } catch { return null; }
  }
  function showOffer(parent, offer, adapter, current, advertiserId, notice = "") {
    const card = commercial.renderOffer(parent, offer);
    const message = add(card, "p", notice); message.setAttribute("role", "status"); message.setAttribute("aria-live", "polite");
    let acceptance;
    try { acceptance = commercial.createAcceptanceSession(offer, {adapter, storage: recoveryStorage(), advertiserId}); }
    catch (e) { message.textContent = e.message; return card; }
    sessions.push(acceptance);
    if (offer.state === "ACCEPTED" && !acceptance.pending) {
      let checkout;
      try { checkout = commercial.createCheckoutSession(offer, {adapter, storage: recoveryStorage(), advertiserId}); }
      catch (e) { message.textContent = e.message; return card; }
      sessions.push(checkout);
      const button = add(card, "button", checkout.pending ? "Retry payment instruction request" : "Get payment instructions");
      button.type = "button";
      const link = add(card, "a", "Open secure Stripe checkout"); link.hidden = true;
      link.className = "commercial-checkout-link"; link.target = "_blank"; link.rel = "noopener noreferrer";
      const changed = checkout.reference && (checkout.reference.offerDigest !== offer.offerDigest || checkout.reference.termsSha256 !== offer.termsSha256);
      function sync() {
        button.disabled = current !== generation || flight() || checkout.complete || !adapter.transactionsEnabled
          || Boolean(commercial.checkoutProblem(offer)) || Boolean(changed);
      }
      controls.push(sync);
      message.textContent = notice || (changed ? "The quotation changed while checkout was unresolved. Contact ALPHA; do not request a different checkout."
        : commercial.checkoutProblem(offer) || (checkout.pending
          ? "A prior payment instruction request is unresolved. Retry this quotation only; the service controls the original attempt."
          : "Your quotation is accepted. Request individualized payment instructions only when the service permits them. A checkout link is not payment confirmation."));
      button.addEventListener("click", async () => {
        if (button.disabled || current !== generation) return;
        const submitting = checkout.submit(); syncAll();
        message.textContent = "Requesting individualized payment instructions…";
        try {
          const d = await submitting;
          if (current !== generation) return;
          link.href = d.checkoutUrl; link.hidden = false;
          button.textContent = "Payment instructions received";
          message.textContent = (d.reused ? "Existing checkout reused" : "Checkout instructions received") + ", attempt " + d.attempt
            + ". No payment is confirmed. Open the secure link when ready; payment and fulfillment require authoritative service evidence.";
        } catch (e) {
          if (current === generation) { message.textContent = e.message; button.textContent = "Retry payment instruction request"; }
        } finally { if (current === generation) syncAll(); }
      });
      sync(); return card;
    }
    const label = add(card, "label", ""); label.className = "commercial-consent";
    const consent = document.createElement("input"); consent.type = "checkbox";
    label.append(consent, document.createTextNode(" I reviewed and agree to these exact issued terms."));
    const button = add(card, "button", acceptance.pending ? "Retry original acceptance" : "Accept exact quotation"); button.type = "button";
    function sync() {
      const unavailable = current !== generation || flight() || acceptance.complete || !adapter.transactionsEnabled
        || (!acceptance.pending && Boolean(commercial.acceptanceProblem(offer)));
      consent.disabled = unavailable; button.disabled = unavailable || !consent.checked;
    }
    controls.push(sync);
    message.textContent = notice || (acceptance.pending
      ? "A prior acceptance is unresolved. Its original request is retained. Refresh to read the service state or explicitly retry the original acceptance."
      : commercial.acceptanceProblem(offer) || "Review the exact issued document before agreeing. Acceptance alone does not initiate payment.");
    consent.addEventListener("change", syncAll);
    button.addEventListener("click", async () => {
      if (button.disabled || current !== generation) return;
      const submitting = acceptance.submit(consent.checked); syncAll();
      message.textContent = "Recording your exact quotation acceptance…";
      try {
        const d = await submitting;
        if (current !== generation) return;
        const updated = showOffer(document.createElement("div"), d.offer, adapter, current, advertiserId,
          d.replay ? "Original acceptance confirmed. No payment initiated." : "Acceptance confirmed. No payment initiated.");
        card.replaceWith(updated);
      } catch (e) {
        if (current === generation) { message.textContent = e.message; button.textContent = "Retry original acceptance"; }
      } finally { if (current === generation) syncAll(); }
    });
    sync(); return card;
  }
  async function load() {
    if (flight()) { status.textContent = "Wait for the current request before refreshing."; return; }
    const current = ++generation, advertiserId = el("business-id")?.textContent;
    if (!commercial.uuid(advertiserId) || el("profile-panel")?.hidden !== false) return clear();
    busy = true; section.hidden = false; refresh.disabled = true; list.replaceChildren(); sessions = []; controls = [];
    const returned = commercial.checkoutReturnNotice(location.search);
    if (returnNotice) { returnNotice.textContent = returned || ""; returnNotice.hidden = !returned; }
    status.textContent = "Reading your protected quotations…";
    try {
      const adapter = commercial.createAdapter({advertiserId});
      const items = await adapter.list();
      if (current !== generation) return;
      for (const offer of items) showOffer(list, offer, adapter, current, advertiserId);
      status.textContent = items.length ? items.length + " quotation(s) returned by your own-account service."
        : "You have no customized quotations available. No price or terms were inferred.";
      if (location.hash === "#custom-quotes" || returned) section.scrollIntoView({block: "start"});
    } catch (e) {
      if (current === generation) { list.replaceChildren(); status.textContent = e.message; }
    } finally { if (current === generation) { busy = false; syncAll(); } }
  }
  document.addEventListener("alpha-profile-cleared", clear);
  document.addEventListener("alpha-profile-approved", load);
  window.addEventListener("pagehide", clear);
  window.addEventListener("pageshow", event => { if (event.persisted && el("profile-panel")?.hidden === false) load(); });
  refresh.addEventListener("click", load);
  if (el("profile-panel")?.hidden === false) load();
})();
