(() => {
  "use strict";
  const el = id => document.getElementById(id), commercial = window.AlphaCommercial;
  const access = el("desk-access-status"), workspace = el("desk-workspace"), refresh = el("desk-access-refresh");
  if (!commercial || !access || !workspace) return;
  const form = el("commercial-preview-form"), result = el("desk-preview-result"), status = el("desk-preview-status"), button = el("desk-preview");
  let generation = 0, previewFlight = 0, authorized = false, busy = false;
  const adapter = commercial.createAdapter();
  const fields = ["desk-quote-id", "desk-margin", "desk-valid-days", "desk-tax-jurisdiction", "desk-tax-basis", "desk-tax-source", "desk-tax-verified"].map(el);
  const add = (parent, tag, text) => { const n = document.createElement(tag); n.textContent = text; parent.append(n); return n; };
  function clear() {
    generation++; previewFlight++; authorized = false; busy = false; workspace.hidden = true; result.replaceChildren();
    fields.forEach(f => f.type === "checkbox" ? f.checked = false : f.value = "");
    status.textContent = "No preview requested."; button.disabled = true;
  }
  async function load() {
    clear(); const current = generation; refresh.disabled = true; access.textContent = "Checking your secure staff session…";
    try {
      const options = {credentials: "same-origin", cache: "no-store", redirect: "error", signal: AbortSignal.timeout(15000)};
      const sessionResponse = await fetch("/api/auth/session", options);
      const s = sessionResponse.ok ? await sessionResponse.json() : null;
      if (current !== generation) return;
      if (s?.authenticationEnabled !== true || s.isAuthenticated !== true) throw Error("Sign in with your authorized staff account.");
      if (!Array.isArray(s.roles) || s.roles.length !== 1 || !["bliss.operator", "bliss.admin"].includes(s.roles[0]) || s.advertiserId)
        throw Error("This account is not authorized for the staff Commercial Desk.");
      const r = await fetch("/api/internal/creative-readiness", options);
      if (current !== generation) return;
      if (!r.ok) throw Error("Staff access is disabled or unavailable. No commercial data was loaded.");
      const readiness = await r.json();
      if (current !== generation) return;
      if (readiness?.commercialConfiguration?.staffPreparation !== true) throw Error("Staff commercial preparation is not enabled.");
      authorized = true; workspace.hidden = false; button.disabled = false;
      el("desk-margin").value = "500"; el("desk-valid-days").value = "2";
      access.textContent = "Protected staff access confirmed. Preview availability remains subject to the server's commercial gates; issuance stays disabled.";
    } catch (e) { if (current === generation) access.textContent = e.message; }
    finally { if (current === generation) refresh.disabled = false; }
  }
  form.addEventListener("input", () => { generation++; result.replaceChildren(); status.textContent = "Inputs changed. Request a fresh server preview."; });
  form.addEventListener("submit", async event => {
    event.preventDefault();
    if (!authorized || busy) return;
    const body = {quoteId: el("desk-quote-id").value.trim(), marginBasisPoints: Number(el("desk-margin").value),
      taxJurisdiction: el("desk-tax-jurisdiction").value.trim(), taxBasisPoints: Number(el("desk-tax-basis").value),
      taxSourceReference: el("desk-tax-source").value.trim(), taxVerified: el("desk-tax-verified").checked,
      validDays: Number(el("desk-valid-days").value)};
    if (!commercial.uuid(body.quoteId) || !body.taxJurisdiction || !body.taxSourceReference
        || ![body.marginBasisPoints, body.taxBasisPoints, body.validDays].every(Number.isInteger) || !body.taxVerified) {
      status.textContent = "Enter an approved quote reference and reviewed margin, tax evidence and validity."; return;
    }
    const current = ++generation, flight = ++previewFlight; busy = true; button.disabled = true; result.replaceChildren(); status.textContent = "Requesting the evidence-backed preview…";
    try {
      const d = await adapter.preview(body);
      if (current !== generation) return;
      add(result, "h3", d.status === "READY" ? "Server preview ready" : "More evidence required");
      add(result, "p", "Scope: one approved creator placement. Customer budget has not been evaluated.");
      const dl = add(result, "dl", "");
      for (const [label, value] of [["Currency", d.currency], ["Placement cost", commercial.money(d.subtotalMinor, d.currency)],
        ["Margin", commercial.money(d.marginMinor, d.currency)], ["Tax", commercial.money(d.taxMinor, d.currency)],
        ["Total", commercial.money(d.totalMinor, d.currency)], ["Offer version", d.offerVersion], ["Preview integrity reference", d.previewSha256]]) {
        const row = add(dl, "div", ""); add(row, "dt", label); add(row, "dd", value == null ? "Not available" : String(value));
      }
      for (const blocker of [...d.informationRequired, ...d.issuanceBlockers]) add(result, "p", blocker);
      status.textContent = "Preview only. No offer issued or shown to the customer. No payment initiated.";
    } catch (e) { if (current === generation) status.textContent = e.message; }
    finally { if (flight === previewFlight) { busy = false; button.disabled = !authorized; } }
  });
  refresh.addEventListener("click", load);
  window.addEventListener("pagehide", clear);
  load();
})();
