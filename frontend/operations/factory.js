// Mission Control Factory console (#983). Read-only: each reading is one GET to /api/internal/factory-console/{reading},
// which the server answers from a fixed allowlist of Factory owner routes over the existing Bliss read channel. Readings
// load independently; an unavailable reading shows its own message. Values are shown as the Factory stated them; nothing
// is estimated, invented or written.
const FACTORY_READINGS = [
  { key: "productivity", label: "Mission productivity", target: "#factory-productivity" },
  { key: "missions-preview", label: "Missions preview", target: "#factory-missions-preview" },
  { key: "commercial-desk", label: "Factory commercial desk", target: "#factory-commercial-desk" }
];
const FACTORY_SOURCE_TEXT = {
  CONFIGURED: "Reading the Factory at its configured origin. Each reading states its own environment.",
  DEFAULT_ORIGIN: "Reading the Factory at its built-in origin (Factory__BaseAddress is not set). Each reading states its own environment."
};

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
function factoryRender(payload) {
  const facts = [], lists = [];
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
        facts.push([`${factoryLabel(key)} · ${factoryLabel(sub)}`, factoryScalar(inner)]);
    } else {
      facts.push([factoryLabel(key), factoryScalar(value)]);
    }
  }
  if (!facts.length && !lists.length) return emptyState("The Factory returned no readings for this view. None were invented.");
  return factoryTable(facts, ["Reading", "Factory value"]) + lists.join("");
}

async function loadFactoryConsole() {
  const summary = [], sources = new Set();
  await Promise.all(FACTORY_READINGS.map(async source => {
    const box = $(source.target);
    box.innerHTML = emptyState("Loading the Factory reading…");
    try {
      const answer = await api(`/api/internal/factory-console/${source.key}`);
      if (answer && answer.factorySource) sources.add(answer.factorySource);
      box.innerHTML = factoryRender(answer ? answer.payload : null);
      summary.push([source.label, "Available"]);
    } catch (error) {
      const status = error && error.status;
      const message = status === 403 ? "Staff access is required for Factory readings."
        : status === 404 ? "This Factory reading is not available."
        : "The Factory reading is unavailable right now. Nothing was estimated.";
      box.innerHTML = emptyState(message);
      summary.push([source.label, "Unavailable"]);
    }
  }));
  summary.sort((a, b) => FACTORY_READINGS.findIndex(s => s.label === a[0]) - FACTORY_READINGS.findIndex(s => s.label === b[0]));
  $("#factory-summary").innerHTML = summary.map(([label, state]) =>
    `<li class="agm-kpi${state === "Available" ? "" : " agm-kpi--unavailable"}"><span class="agm-kpi__label">${escapeHtml(label)}</span><strong class="agm-kpi__value">${escapeHtml(state)}</strong></li>`).join("");
  $("#factory-source").textContent = sources.size === 1 ? (FACTORY_SOURCE_TEXT[[...sources][0]] || "") : sources.size > 1
    ? "Readings came from more than one Factory origin. Check the configuration." : "";
}

document.addEventListener("DOMContentLoaded", () => {
  const refresh = document.getElementById("factory-refresh");
  if (refresh) refresh.addEventListener("click", () => loadFactoryConsole().catch(error => toast(error.message, true)));
});
