// Mission Control Factory console (#983). Read-only: each reading is one GET to /api/internal/factory-console/{reading},
// which the server answers from a fixed allowlist of Factory owner routes over the existing Bliss read channel. Readings
// load independently; an unavailable reading shows its own message. Values are shown as the Factory stated them; nothing
// is estimated, invented or written.
const FACTORY_READINGS = [
  { key: "productivity", label: "Mission productivity", target: "#factory-productivity" },
  { key: "missions-preview", label: "Missions preview", target: "#factory-missions-preview" },
  { key: "commercial-desk", label: "Factory commercial desk", target: "#factory-commercial-desk" }
];
// Origin only: the environment is what the readings themselves report (#575 8114144213), never inferred from the host.
const FACTORY_SOURCE_TEXT = {
  CONFIGURED: "Factory origin: configured.",
  DEFAULT_ORIGIN: "Factory origin: default engine host (Factory__BaseAddress not set)."
};
// Fixed reason codes the server may pass through; anything else is shown as the generic message.
const FACTORY_REASON_TEXT = {
  OWNER_MISSIONS_DISABLED: "Missions are not enabled on this Factory.",
  OWNER_MISSIONS_PREVIEW_UNAVAILABLE: "The Factory could not build the missions preview.",
  OWNER_MISSION_PRODUCTIVITY_DISABLED: "Mission productivity is not enabled on this Factory.",
  OWNER_COMMERCIAL_DESK_DISABLED: "The commercial desk is not enabled on this Factory.",
  OWNER_AUTH_REQUIRED: "The Factory refused the Bliss read channel.",
  OWNER_SCOPE_REQUIRED: "The Bliss read channel lacks read scope.",
  FACTORY_READING_TOO_LARGE: "The Factory reading is larger than Bliss accepts.",
  FACTORY_READING_REFUSED: "The Factory reading contained a credential-shaped value and was refused.",
  FACTORY_READING_INVALID: "The Factory returned an unreadable reading."
};
function factoryReason(error) {
  const code = String((error && error.message) || "").split(" ")[0];
  return FACTORY_REASON_TEXT[code] ? `${FACTORY_REASON_TEXT[code]} (${code})` : "";
}
function factoryEnvironment(payload) {
  const mode = payload && payload.classification && payload.classification.mode;
  return typeof mode === "string" ? mode : null;
}

function factoryLabel(key) {
  return String(key).replace(/([a-z0-9])([A-Z])/g, "$1 $2").replace(/[_-]+/g, " ").replace(/^./, c => c.toUpperCase());
}
function factoryScalar(value) {
  if (value === null || value === undefined) return "Not recorded";
  if (typeof value === "boolean") return value ? "Yes" : "No";
  if (Array.isArray(value)) return `${value.length} item${value.length === 1 ? "" : "s"}`;
  // A nested object is summarised by its own scalar fields; never rendered as "[object Object]".
  if (typeof value === "object") {
    const parts = Object.entries(value).filter(([, v]) => v === null || typeof v !== "object")
      .map(([k, v]) => `${factoryLabel(k)}: ${v === null ? "Not recorded" : typeof v === "boolean" ? (v ? "Yes" : "No") : String(v)}`);
    return parts.length ? parts.join(" · ") : "Details recorded";
  }
  return String(value);
}
function factoryTable(rows, headers) {
  return `<table class="agm-table agm-table--compact"><thead><tr>${headers.map(h => `<th>${escapeHtml(h)}</th>`).join("")}</tr></thead><tbody>${
    rows.map(r => `<tr>${r.map(c => `<td>${escapeHtml(c)}</td>`).join("")}</tr>`).join("")}</tbody></table>`;
}
// Facts: top-level scalars, one level of nested values (deeper objects summarised by their scalar fields), and array
// sizes. Arrays of objects also get a row table (first 10 rows, columns that are scalar in every row).
// Concise by default (#575 8116266743): top-level values and list sizes stay visible; nested values and row tables are
// behind a "Details" disclosure, word for word.
function factoryRender(payload) {
  const facts = [], nested = [], lists = [];
  for (const [key, value] of Object.entries(payload || {})) {
    if (Array.isArray(value)) {
      facts.push([factoryLabel(key), `${value.length} item${value.length === 1 ? "" : "s"}`]);
      const objects = value.filter(x => x && typeof x === "object" && !Array.isArray(x));
      if (objects.length) {
        // A column is scalar only if no row holds an object there (a field that is null in one row and an object in another
        // is summarised, not stringified).
        const columns = [...new Set(objects.flatMap(o => Object.keys(o)))]
          .filter(k => objects.every(o => o[k] === null || o[k] === undefined || typeof o[k] !== "object")).slice(0, 8);
        if (columns.length) lists.push(`<h4>${escapeHtml(factoryLabel(key))}</h4>` +
          factoryTable(objects.slice(0, 10).map(o => columns.map(c => factoryScalar(o[c]))), columns.map(factoryLabel)));
      }
    } else if (value && typeof value === "object") {
      for (const [sub, inner] of Object.entries(value))
        nested.push([`${factoryLabel(key)} · ${factoryLabel(sub)}`, factoryScalar(inner)]);
    } else {
      facts.push([factoryLabel(key), factoryScalar(value)]);
    }
  }
  if (!facts.length && !nested.length && !lists.length) return emptyState("The Factory returned no readings for this view. None were invented.");
  const details = nested.length || lists.length
    ? `<details class="note-more"><summary>Details (${nested.length + lists.length})</summary>${
        nested.length ? factoryTable(nested, ["Reading", "Factory value"]) : ""}${lists.join("")}</details>` : "";
  return (facts.length ? factoryTable(facts, ["Reading", "Factory value"]) : "") + details;
}

// Current Bliss Starter orders (#575 8116266743): the existing staff aggregate at /api/internal/commercial-opportunities/orders,
// computed by Bliss now. Shown separately from the Factory desk's last-known order snapshot; never relabelled as all orders.
const BLISS_ORDERS_PATH = "/api/internal/commercial-opportunities/orders";
function blissCount(value) { return value === null || value === undefined ? "Not recorded" : String(value); }
function blissUsd(cents) { return cents === null || cents === undefined ? "Not recorded" : `US$${(cents / 100).toFixed(2)}`; }
function blissOrdersRender(reading) {
  const r = reading || {}, o = r.orders || {}, a = r.amounts_usd_cents || {};
  if (r.ledger_status !== "CONNECTED")
    return emptyState("Bliss could not compute the current Starter order count. Nothing was estimated.");
  const card = factoryTable([
    ["Created", blissCount(o.created)], ["Accepted", blissCount(o.accepted)], ["Paid", blissCount(o.paid)],
    ["Fulfilled", blissCount(o.fulfilled)], ["Paid (historical, reconciled)", blissUsd(a.paid)],
    ["Computed (UTC)", blissCount(r.generated_utc)]], ["Starter orders", "Bliss now"]);
  const details = factoryTable([
    ["Schema", blissCount(r.schema)], ["Environment", blissCount(r.environment)],
    ["Test or fixture orders excluded", o.created === null ? "Not proven" : blissCount(r.excluded_test_or_fixture_orders)],
    ["Refunded", blissCount(o.refunded)], ["Contracted", blissUsd(a.contracted)],
    ["Payment authority", factoryScalar(r.authority && r.authority.payment)],
    ["Outreach authority", factoryScalar(r.authority && r.authority.outreach)],
    ["Fulfillment authority", factoryScalar(r.authority && r.authority.fulfillment)]], ["Reading", "Bliss value"]);
  return `<p class="tempo-result">Starter orders only, in USD. Custom quotes are on the custom quote desk. The Factory desk's order ledger is a separate last-known snapshot.</p>`
    + card + `<details class="note-more"><summary>Details</summary>${details}</details>`;
}
async function loadBlissOrders(summary) {
  const box = $("#factory-bliss-orders");
  if (!box) return;
  try {
    const reading = await api(BLISS_ORDERS_PATH);
    box.innerHTML = blissOrdersRender(reading);
    summary.push(["Bliss Starter orders", reading && reading.ledger_status === "CONNECTED" ? "Available" : "Unavailable"]);
  } catch (error) {
    const status = error && error.status;
    box.innerHTML = emptyState(status === 403 || status === 404
      ? "The current Bliss order reading needs staff creative-preparation access (Runtime:StaffCreativePreparation). No access was added."
      : "The current Bliss order reading is unavailable right now. Nothing was estimated.");
    summary.push(["Bliss Starter orders", "Unavailable"]);
  }
}

// Current custom-quote orders (#575 8116583087): the existing staff readback GET /api/internal/custom-quote-desk/orders,
// summarised in the browser by fulfillment stage. No identifiers or terms are shown; currencies are never added together
// (paid orders are counted per currency, no amounts are summed). Read-only whatever the caller's access.
const CUSTOM_QUOTE_ORDERS_PATH = "/api/internal/custom-quote-desk/orders";
const CUSTOM_QUOTE_PAID_STAGES = new Set(["PAID_READY_FOR_PRODUCTION", "IN_PRODUCTION", "PRODUCTION_ON_HOLD", "DELIVERED", "COMPLETED"]);
function customQuoteSummary(reading) {
  const items = Array.isArray(reading && reading.items) ? reading.items : null;
  if (!items) return null;
  const stages = new Map(), paidByCurrency = new Map();
  for (const item of items) {
    const stage = (item && item.fulfillment && typeof item.fulfillment.stage === "string") ? item.fulfillment.stage : "UNKNOWN";
    stages.set(stage, (stages.get(stage) || 0) + 1);
    if (CUSTOM_QUOTE_PAID_STAGES.has(stage)) {
      const currency = item && typeof item.currency === "string" ? item.currency.toUpperCase() : "UNKNOWN";
      paidByCurrency.set(currency, (paidByCurrency.get(currency) || 0) + 1);
    }
  }
  return { total: items.length, stages: [...stages].sort((a, b) => a[0].localeCompare(b[0])),
    paidByCurrency: [...paidByCurrency].sort((a, b) => a[0].localeCompare(b[0])), access: reading.access };
}
function customQuoteRender(reading) {
  if (reading && reading.schema === "ABSENT")
    return emptyState("Custom quotes are not installed on this Bliss. Nothing was estimated.");
  const summary = reading && reading.schema === "PRESENT" ? customQuoteSummary(reading) : null;
  if (!summary) return emptyState("Bliss could not read custom quote orders. Nothing was estimated.");
  const paid = summary.paidByCurrency.length ? summary.paidByCurrency.map(([c, n]) => `${c} ${n}`).join(" · ") : "None";
  const card = factoryTable([["Offer versions listed", String(summary.total)], ["Paid-stage offers, by currency", paid],
    ["Access", summary.access === "OPERATE" ? "Operate" : "Read only"]], ["Custom quote orders", "Bliss now"]);
  const stages = summary.stages.length ? factoryTable(summary.stages.map(([stage, n]) => [factoryLabel(stage.toLowerCase()), String(n)]), ["Stage", "Offer versions"])
    : emptyState("No custom quote orders.");
  return `<p class="tempo-result">Latest 50 offer versions at most, not all orders. Paid-stage counts reflect recorded settlement evidence, not net revenue or confirmed live-only totals. Currencies stay separate. Manage orders on the custom quote desk.</p>`
    + card + `<details class="note-more"><summary>By stage (${summary.stages.length})</summary>${stages}</details>`;
}
async function loadCustomQuoteOrders(summary) {
  const box = $("#factory-custom-quote-orders");
  if (!box) return;
  try {
    const reading = await api(CUSTOM_QUOTE_ORDERS_PATH);
    box.innerHTML = customQuoteRender(reading);
    summary.push(["Custom quote orders", customQuoteSummary(reading) && reading.schema === "PRESENT" ? "Available" : "Unavailable"]);
  } catch (error) {
    const status = error && error.status;
    box.innerHTML = emptyState(status === 403 || status === 404
      ? "Custom quote orders need commercial-review staff access (Runtime:CommercialReview:StaffAccessEnabled) or custom quote desk access. No access was added."
      : "Custom quote orders are unavailable right now. Nothing was estimated.");
    summary.push(["Custom quote orders", "Unavailable"]);
  }
}

// #575 8115882825: every Factory reading opens its own monitor database connection, and the preview opens several. Loading
// the readings in parallel, and starting a second load (navigation plus Refresh) while one was running, made them contend
// and fail with intermittent 503s; an older load could also overwrite a newer panel. One load runs at a time (a call made
// during a load joins it) and its readings are fetched one after another.
let factoryConsoleLoad = null;
function loadFactoryConsole() {
  if (!factoryConsoleLoad) factoryConsoleLoad = runFactoryConsole().finally(() => { factoryConsoleLoad = null; });
  return factoryConsoleLoad;
}

async function runFactoryConsole() {
  const summary = [], sources = new Set(), modes = new Set();
  for (const source of FACTORY_READINGS) $(source.target).innerHTML = emptyState("Loading the Factory reading…");
  if ($("#factory-bliss-orders")) $("#factory-bliss-orders").innerHTML = emptyState("Loading the current Bliss reading…");
  if ($("#factory-custom-quote-orders")) $("#factory-custom-quote-orders").innerHTML = emptyState("Loading the current Bliss reading…");
  for (const source of FACTORY_READINGS) {
    const box = $(source.target);
    try {
      const answer = await api(`/api/internal/factory-console/${source.key}`);
      if (answer && answer.factorySource) sources.add(answer.factorySource);
      const mode = factoryEnvironment(answer && answer.payload);
      if (mode) modes.add(mode);
      box.innerHTML = factoryRender(answer ? answer.payload : null);
      summary.push([source.label, "Available"]);
    } catch (error) {
      const status = error && error.status;
      const message = status === 403 ? "Staff access is required for Factory readings."
        : status === 404 ? "This Factory reading is not available."
        : (factoryReason(error) || "The Factory reading is unavailable right now.") + " Nothing was estimated.";
      box.innerHTML = emptyState(message);
      summary.push([source.label, "Unavailable"]);
    }
  }
  await loadBlissOrders(summary);
  await loadCustomQuoteOrders(summary);
  const order = [...FACTORY_READINGS.map(s => s.label), "Bliss Starter orders", "Custom quote orders"];
  summary.sort((a, b) => order.indexOf(a[0]) - order.indexOf(b[0]));
  $("#factory-summary").innerHTML = summary.map(([label, state]) =>
    `<li class="agm-kpi${state === "Available" ? "" : " agm-kpi--unavailable"}"><span class="agm-kpi__label">${escapeHtml(label)}</span><strong class="agm-kpi__value">${escapeHtml(state)}</strong></li>`).join("");
  const origin = sources.size === 1 ? (FACTORY_SOURCE_TEXT[[...sources][0]] || "") : sources.size > 1
    ? "Readings came from more than one Factory origin. Check the configuration." : "";
  const environment = modes.size === 1 ? ` Readings report ${[...modes][0]}.` : modes.size > 1 ? " Readings report mixed environments." : "";
  $("#factory-source").textContent = (origin + environment).trim();
}

document.addEventListener("DOMContentLoaded", () => {
  const refresh = document.getElementById("factory-refresh");
  if (refresh) refresh.addEventListener("click", () => loadFactoryConsole().catch(error => toast(error.message, true)));
});
