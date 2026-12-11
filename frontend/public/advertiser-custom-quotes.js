(() => {
  "use strict";
  const commercial = window.AlphaCommercial, el = id => document.getElementById(id);
  const section = el("custom-quotes"), list = el("custom-quote-list"), status = el("custom-quote-status"), refresh = el("custom-quote-refresh");
  if (!commercial || !section || !list || !status || !refresh) return;
  const returnNotice = el("custom-quote-return-notice");
  let generation = 0, busy = false, sessions = [];
  function clear() {
    generation++; busy = false; sessions = []; list.replaceChildren(); section.hidden = true;
    if (returnNotice) { returnNotice.hidden = true; returnNotice.textContent = ""; }
    status.textContent = ""; refresh.disabled = false;
  }
  async function load() {
    if (busy || sessions.some(s => s.pending || s.busy)) {
      status.textContent = "Resolve the existing acceptance with its original request before refreshing."; return;
    }
    const current = ++generation, advertiserId = el("business-id")?.textContent;
    if (!commercial.uuid(advertiserId) || el("profile-panel")?.hidden !== false) return clear();
    busy = true; section.hidden = false; refresh.disabled = true; list.replaceChildren(); sessions = [];
    const returned = commercial.checkoutReturnNotice(location.search);
    if (returnNotice) { returnNotice.textContent = returned || ""; returnNotice.hidden = !returned; }
    status.textContent = "Reading your protected quotations…";
    try {
      const adapter = commercial.createAdapter({advertiserId});
      const items = await adapter.list();
      if (current !== generation) return;
      for (const offer of items) {
        const card = commercial.renderOffer(list, offer);
        const message = document.createElement("p"); message.setAttribute("role", "status"); card.append(message);
        let storage;
        try { storage = window.sessionStorage; } catch { storage = null; }
        let session;
        try { session = commercial.createAcceptanceSession(offer, {adapter, storage, advertiserId}); }
        catch (e) { message.textContent = e.message; continue; }
        sessions.push(session);
        const label = document.createElement("label"), consent = document.createElement("input"), button = document.createElement("button");
        label.className = "commercial-consent"; consent.type = "checkbox";
        label.append(consent, document.createTextNode(" I reviewed and agree to these exact issued terms."));
        button.type = "button"; button.textContent = session.pending ? "Retry original acceptance" : "Accept exact quotation";
        function sync() {
          button.disabled = !commercial.TRANSACTIONS_ENABLED || !consent.checked || session.busy || session.complete
            || (!session.pending && Boolean(commercial.acceptanceProblem(offer)));
          consent.disabled = session.busy || session.complete || !commercial.TRANSACTIONS_ENABLED;
          refresh.disabled = busy || sessions.some(s => s.pending || s.busy);
        }
        message.textContent = session.pending ? "A prior acceptance is unresolved. Its original request is retained; do not accept again with a new key."
          : commercial.acceptanceProblem(offer) || "Live acceptance is not enabled. Review your quotation; no payment is initiated.";
        consent.addEventListener("change", sync);
        button.addEventListener("click", async () => {
          if (button.disabled || current !== generation) return;
          const submitting = session.submit(consent.checked); sync();
          try {
            const result = await submitting;
            if (current !== generation) return;
            offer.state = result.offer.state; offer.acceptedAt = result.offer.acceptedAt;
            const updated = commercial.renderOffer(document.createElement("div"), result.offer);
            card.replaceWith(updated); updated.append(message);
            message.textContent = result.replay ? "Original acceptance confirmed. No payment initiated." : "Acceptance confirmed. No payment initiated.";
          } catch (e) { if (current === generation) message.textContent = e.message; }
          finally { if (current === generation) sync(); }
        });
        card.append(label, button); sync();
      }
      status.textContent = items.length ? items.length + " quotation(s) returned by your own-account service."
        : "You have no customized quotations available. No price or terms were inferred.";
      if (location.hash === "#custom-quotes" || returned) section.scrollIntoView({block: "start"});
    } catch (e) {
      if (current === generation) { list.replaceChildren(); status.textContent = e.message; }
    } finally { if (current === generation) { busy = false; refresh.disabled = sessions.some(s => s.pending || s.busy); } }
  }
  document.addEventListener("alpha-profile-cleared", clear);
  document.addEventListener("alpha-profile-approved", load);
  window.addEventListener("pagehide", clear);
  refresh.addEventListener("click", load);
  if (el("profile-panel")?.hidden === false) load();
})();
