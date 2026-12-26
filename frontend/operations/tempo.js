// Shared brand-system badge for a stored tempo. Unknown values stay visible as neutral text; nothing is mapped or invented.
const TEMPO_BADGES = { FULL: "success", REDUCED: "warning", STOPPED: "danger" };
function tempoBadge(tempo) {
  const kind = TEMPO_BADGES[String(tempo || "").toUpperCase()] || "neutral";
  return `<span class="agm-badge agm-badge--${kind}">${escapeHtml(tempo || "Not recorded")}</span>`;
}

// Counts of the stored lanes only (shared KPI cards). An empty board shows zero lanes, not estimates.
function tempoSummaryCards(lanes) {
  const count = tempo => lanes.filter(lane => String(lane.tempo || "").toUpperCase() === tempo).length;
  const cards = [
    ["Lanes on the board", lanes.length, "Stored lane states"],
    ["Full", count("FULL"), "Lanes at full tempo"],
    ["Reduced", count("REDUCED"), "Lanes at reduced tempo"],
    ["Stopped", count("STOPPED"), "A stopped lane does not stop the others"],
    ["Ceilings recorded", lanes.filter(lane => lane.ceilingAmount != null).length, "Not an Economics price"]
  ];
  return cards.map(([label, value, meta]) =>
    `<li class="agm-kpi"><p class="agm-kpi__label">${escapeHtml(label)}</p><p class="agm-kpi__value">${escapeHtml(String(value))}</p><p class="agm-kpi__meta">${escapeHtml(meta)}</p></li>`).join("");
}

async function loadLaneTempo() {
  const board = await api("/api/operations/tempo");
  await loadFleets();
  (typeof setNotice === "function" ? setNotice : (el, t) => { el.textContent = t; })($("#tempo-notice"), board.notice || "");
  $("#tempo-summary").innerHTML = tempoSummaryCards(board.lanes || []);
  const rows = (board.lanes || []).map(lane => {
    const ceiling = lane.ceilingAmount == null
      ? "No spend ceiling is recorded. None was invented."
      : `${lane.ceilingAmount} ${lane.ceilingCurrency}. This is not an Economics price.`;
    return `<tr><td>${escapeHtml(lane.displayName)}</td><td>${tempoBadge(lane.tempo)}</td><td>${escapeHtml(ceiling)}</td><td>${escapeHtml(lane.notice)}</td></tr>`;
  }).join("");
  $("#tempo-lanes").innerHTML = `<table class="agm-table agm-table--compact"><thead><tr><th>Lane</th><th>Tempo</th><th>Ceiling</th><th>Notice</th></tr></thead><tbody>${rows}</tbody></table>`;
  const audits = board.audits || [];
  $("#tempo-audits").innerHTML = audits.length
    ? `<table class="agm-table agm-table--compact"><thead><tr><th>Lane</th><th>Tempo</th><th>Reason</th><th>Notice</th></tr></thead><tbody>${audits.map(item => `<tr><td>${escapeHtml(item.lane)}</td><td>${tempoBadge(item.tempo)}</td><td>${escapeHtml(item.reason)}</td><td>${escapeHtml(item.notice)}</td></tr>`).join("")}</tbody></table>`
    : emptyState("No lane tempo has been recorded. None was invented. Delivery remains NOT_SENT.");
}

async function loadFleets() {
  const board = await api("/api/operations/tempo/fleets");
  (typeof setNotice === "function" ? setNotice : (el, t) => { el.textContent = t; })($("#fleet-notice"), board.notice || "");
  $("#fleet-ocean").textContent = board.ocean || "";
  $("#fleet-bliss").textContent = board.bliss || "";
  const rows = (board.fleets || []).map(fleet => {
    const lanes = (fleet.lanes || []).map(lane =>
      `<tr><td>${escapeHtml(fleet.displayName)}</td><td>${escapeHtml(lane.displayName)}</td><td>${escapeHtml(lane.place)}</td></tr>`).join("");
    return `<tr><td colspan="3"><strong>${escapeHtml(fleet.notice)}</strong></td></tr>${lanes}`;
  }).join("");
  $("#fleet-rows").innerHTML = rows;
}

document.addEventListener("DOMContentLoaded", () => {
  const form = document.getElementById("tempo-form");
  if (!form) return;
  form.addEventListener("submit", async event => {
    event.preventDefault();
    const data = new FormData(form);
    const body = {
      lane: data.get("lane"),
      tempo: data.get("tempo"),
      reason: String(data.get("reason") || "").trim()
    };
    const amount = String(data.get("ceilingAmount") || "").trim();
    const currency = String(data.get("ceilingCurrency") || "").trim();
    if (amount) body.ceilingAmount = Number(amount);
    if (currency) body.ceilingCurrency = currency;
    const submit = form.querySelector('button[type="submit"]');
    submit.disabled = true;
    try {
      const board = await api("/api/operations/tempo", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body)
      });
      const lane = (board.lanes || []).find(item => item.lane === String(body.lane).toUpperCase());
      $("#tempo-result").textContent = lane ? lane.notice : board.notice;
      await loadLaneTempo();
      toast("Lane tempo recorded. Delivery remains NOT_SENT.");
    } catch (error) {
      $("#tempo-result").textContent = error.message;
      toast(error.message, true);
    } finally {
      submit.disabled = false;
    }
  });
});
