(() => {
  "use strict";
  // Matched-placement offers for the signed-in advertiser: read exact terms and accept them. Accepting records the
  // order only. No payment is collected here, no inventory is reserved and nothing is delivered.
  const el = id => document.getElementById(id);
  const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i, hex = /^[0-9a-f]{64}$/;
  const endpoint = "/api/advertisers/my-placement-offers";
  const states = { OFFERED: "Offer awaiting your decision", ACCEPTED_HELD: "Accepted — placement held while ALPHA arranges payment",
    ACCEPTED_UNRESERVED: "Accepted — placement not currently held; ALPHA will confirm availability", NO_LONGER_AVAILABLE: "No longer available" };
  const section = document.createElement("section");
  section.className = "panel"; section.id = "placement-offers"; section.hidden = true;
  section.setAttribute("aria-labelledby", "placement-offers-title");
  const title = document.createElement("h2"); title.id = "placement-offers-title"; title.textContent = "Creator placement offers";
  const note = document.createElement("p");
  note.textContent = "Offers for a reviewed placement with a verified ALPHA creator. Accepting records your order for the exact terms shown; no payment is taken on this page and the placement is not reserved until ALPHA confirms it.";
  const status = document.createElement("p"); status.setAttribute("role", "status"); status.setAttribute("aria-live", "polite");
  const list = document.createElement("div");
  section.append(title, note, status, list);
  let generation = 0, busy = false, deepLinked = false;
  // Ask Alpha links here as /advertiser-dashboard.html#placement-offers. The panel is created and shown only after the
  // authorized own-offer read, so the browser cannot scroll to it on load: scroll once, after that read, never before.
  const revealDeepLink = () => {
    if (deepLinked || location.hash !== "#placement-offers" || section.hidden) return;
    deepLinked = true; section.scrollIntoView({ block: "start" });
  };
  const money = (amount, currency) => { try { return new Intl.NumberFormat(undefined, { style: "currency", currency }).format(amount); } catch { return amount + " " + currency; } };
  const valid = item => item && uuid.test(item.offerId || "") && hex.test(item.offerSha256 || "") && item.terms && item.terms.placements === 1
    && item.terms.payment === "NOT_COLLECTED_BY_THIS_OFFER" && item.terms.inventory === "NOT_RESERVED" && typeof item.terms.scope === "string"
    && /^[A-Z]{3}$/.test(item.terms.currency || "") && Number.isFinite(item.terms.fixedAdvertisingFee) && item.terms.fixedAdvertisingFee > 0
    && Object.hasOwn(states, item.state);
  async function session() {
    const r = await fetch("/api/auth/session", { credentials: "same-origin", cache: "no-store" });
    const d = r.ok ? await r.json() : null;
    if (!d?.isAuthenticated || typeof d.csrfToken !== "string" || !d.csrfToken) throw Error("Sign in again to continue.");
    return d.csrfToken;
  }
  function render(items, current) {
    list.replaceChildren();
    for (const item of items) {
      const card = document.createElement("article"), h = document.createElement("h3"), dl = document.createElement("dl");
      h.textContent = (item.terms.model === "HYBRID_PARTNERSHIP" ? "Sponsored placement with affiliate commission" : "Sponsored placement") + " — " + states[item.state];
      const rows = [["Scope", item.terms.scope], ["Market", item.terms.market + " · " + item.terms.language],
        ["Placement fee", money(item.terms.fixedAdvertisingFee, item.terms.currency)], ["Placements", "1"]];
      if (item.terms.affiliatePercentage != null) rows.push(["Affiliate commission", item.terms.affiliatePercentage + "%"]);
      if (item.state === "ACCEPTED_HELD" && item.holdExpiresAtUtc) rows.push(["Held until", new Date(item.holdExpiresAtUtc).toLocaleString()]);
      rows.push(["Offer reference", item.offerId]);
      for (const [k, v] of rows) { const w = document.createElement("div"), dt = document.createElement("dt"), dd = document.createElement("dd"); dt.textContent = k; dd.textContent = v; w.append(dt, dd); dl.appendChild(w); }
      card.append(h, dl);
      if (item.state === "OFFERED") {
        const label = document.createElement("label"), box = document.createElement("input"), button = document.createElement("button");
        box.type = "checkbox"; label.append(box, document.createTextNode(" I accept these exact placement terms. Payment will be arranged separately."));
        button.type = "button"; button.textContent = "Accept placement offer"; button.disabled = true;
        box.addEventListener("change", () => { button.disabled = !box.checked || busy; });
        button.addEventListener("click", async () => {
          if (busy || !box.checked || current !== generation) return;
          busy = true; button.disabled = true; status.textContent = "Recording your acceptance…";
          try {
            const csrf = await session();
            const r = await fetch(endpoint, { method: "POST", credentials: "same-origin", cache: "no-store",
              headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": csrf },
              body: JSON.stringify({ offerId: item.offerId, offerSha256: item.offerSha256, acceptedExactTerms: true }) });
            if (current !== generation) return;
            if (r.status === 409) throw Error("This offer changed or is no longer available. Nothing was accepted.");
            if (!r.ok) throw Error("Acceptance unavailable (HTTP " + r.status + "). Nothing was accepted.");
            const d = await r.json();
            if (d.offerId !== item.offerId || !["ACCEPTED_HELD", "ACCEPTED_UNRESERVED"].includes(d.state) || d.paymentCollected !== false) throw Error("Unexpected response; refresh to check.");
            status.textContent = (d.state === "ACCEPTED_HELD" ? "Accepted and held." : "Accepted; the placement is not currently held.") + " ALPHA will contact you to arrange payment; no payment was taken.";
          } catch (e) { if (current === generation) status.textContent = e.message; }
          finally { busy = false; if (current === generation) await load(); }
        });
        card.append(label, button);
      }
      list.appendChild(card);
    }
  }
  async function load() {
    const current = ++generation;
    try {
      const r = await fetch(endpoint, { credentials: "same-origin", cache: "no-store" });
      if (current !== generation) return;
      if (r.status === 403 || r.status === 404) { section.hidden = true; return; }
      if (!r.ok) throw Error("Offers unavailable (HTTP " + r.status + ").");
      const d = await r.json();
      if (current !== generation) return;
      if (!Array.isArray(d.items) || d.items.length > 20 || d.paymentCollected !== false || !d.items.every(valid)) throw Error("Unable to verify offers.");
      // A deep link with no offers shows the authorized truthful empty state; otherwise an empty panel stays hidden.
      section.hidden = d.items.length === 0 && location.hash !== "#placement-offers";
      render(d.items, current);
      if (d.items.length === 0 && !section.hidden) status.textContent = "You have no creator placement offers right now.";
      revealDeepLink();
    } catch (e) { if (current === generation) { list.replaceChildren(); section.hidden = false; status.textContent = e.message; } }
  }
  function clear() { generation++; busy = false; section.hidden = true; list.replaceChildren(); status.textContent = ""; }
  const anchor = el("draft-panel");
  if (anchor) anchor.after(section); else el("dashboard")?.appendChild(section);
  document.addEventListener("alpha-profile-cleared", clear);
  document.addEventListener("alpha-profile-approved", load);
  if (el("profile-panel") && !el("profile-panel").hidden) load();
})();
