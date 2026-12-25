// Executive overview (UI-first, read-only). Each reading comes from an existing staff GET API through the console's
// shared api() helper (same-origin session; no CSRF needed for GET; no writes). Readings load independently, so one
// unavailable API shows its own message and never blanks the others. Nothing is estimated or invented.
const EXECUTIVE_SOURCES = [
  {
    key: "runtime", label: "Runtime and database", path: "/api/runtime/status",
    read: s => [
      ["Environment", s.environment],
      ["Process", s.processStatus],
      ["Database", s.databaseStatus],
      ["Pending migrations", Array.isArray(s.pendingMigrations) && s.pendingMigrations.length ? s.pendingMigrations.join(", ") : "None reported"],
      ["Database detail", s.databaseDescription],
      ["Sign-in required", s.authenticationEnabled ? "Yes" : "No"]
    ],
    // The source answering is not the same as the system being healthy: the card leads with the stored database
    // status and a separate health badge, exactly as the readiness check reported it.
    headline: s => ["Database readiness", s.databaseStatus, s.databaseDescription],
    health: s => s.processStatus === "Healthy" && s.databaseStatus === "Healthy"
      ? ["success", "Healthy"] : ["warning", `Process ${s.processStatus || "Not recorded"} · Database ${s.databaseStatus || "Not recorded"}`]
  },
  {
    key: "marketplace", label: "Marketplace", path: "/api/operations/metrics",
    read: s => [
      ["Measured advertisers", s.advertiserCount ?? 0],
      ["Measured creators", s.creatorCount ?? 0],
      ["Stored slots", s.slotCount ?? 0],
      ["Delivery", s.delivery || "NOT_SENT"]
    ]
  },
  {
    key: "review", label: "Human review queue", path: "/api/match-reviews/queue",
    read: s => [["Matches waiting for review", Array.isArray(s) ? s.length : (s?.items?.length ?? 0)]]
  },
  {
    key: "routes", label: "Contact route", path: "/api/operations/routes",
    read: s => [
      ["Stored prospects", s.stored ?? 0],
      ["Suppressed", s.suppressed ?? 0],
      ["Withheld", s.withheld ?? 0],
      ["Delivery", s.delivery || "NOT_SENT"]
    ]
  },
  {
    key: "wedding", label: "Wedding Planner", path: "/api/wedding-planner/workspaces",
    read: s => [["Planning workspaces", Array.isArray(s) ? s.length : 0]]
  }
];

function executiveRows(results) {
  return results.map(({ source, status, value, error }) => {
    if (status !== "fulfilled") {
      const code = error && error.status ? ` (HTTP ${error.status})` : "";
      return `<tr><th scope="row">${escapeHtml(source.label)}</th><td colspan="2">Unavailable${escapeHtml(code)}. No value is shown instead.</td></tr>`;
    }
    const facts = value == null ? [] : source.read(value);
    if (!facts.length) return `<tr><th scope="row">${escapeHtml(source.label)}</th><td colspan="2">No stored reading.</td></tr>`;
    return facts.map(([name, fact], index) =>
      `<tr>${index === 0 ? `<th scope="row" rowspan="${facts.length}">${escapeHtml(source.label)}</th>` : ""}<td>${escapeHtml(name)}</td><td>${escapeHtml(String(fact ?? "Not recorded"))}</td></tr>`
    ).join("");
  }).join("");
}

// One card per source with its headline reading, using the shared brand-system components. Same data as the table.
function executiveCards(results) {
  return results.map(({ source, status, value, error }) => {
    if (status !== "fulfilled") {
      const code = error && error.status ? `HTTP ${error.status}` : "Unavailable";
      return `<li class="agm-kpi agm-kpi--unavailable"><p class="agm-kpi__label">${escapeHtml(source.label)}</p><p class="agm-kpi__value">—</p><span class="agm-badge agm-badge--danger">${escapeHtml(code)}</span><p class="agm-kpi__meta">Unavailable. No value is shown instead.</p></li>`;
    }
    const facts = value == null ? [] : source.read(value);
    if (!facts.length) return `<li class="agm-kpi"><p class="agm-kpi__label">${escapeHtml(source.label)}</p><p class="agm-kpi__value">—</p><span class="agm-badge agm-badge--neutral">No reading</span><p class="agm-kpi__meta">No stored reading.</p></li>`;
    const [name, fact, detail] = source.headline ? source.headline(value) : facts[0];
    const health = source.health ? source.health(value) : null;
    const badges = health
      ? `<span class="agm-badge agm-badge--info">Source available</span><span class="agm-badge agm-badge--${health[0]}">${escapeHtml(health[1])}</span>`
      : `<span class="agm-badge agm-badge--success">Available</span>`;
    return `<li class="agm-kpi${health && health[0] !== "success" ? " agm-kpi--attention" : ""}"><p class="agm-kpi__label">${escapeHtml(source.label)}</p><p class="agm-kpi__value">${escapeHtml(String(fact ?? "Not recorded"))}</p>${badges}<p class="agm-kpi__meta">${escapeHtml(detail ? `${name}: ${detail}` : name)}</p></li>`;
  }).join("");
}

const EXECUTIVE_LOADING = `<div class="agm-state agm-state--loading" role="status"><p class="agm-state__title">Loading stored readings…</p><div class="agm-skeleton"></div><div class="agm-skeleton"></div></div>`;

async function loadExecutive() {
  const target = $("#executive-readings");
  const cards = $("#executive-cards");
  target.setAttribute("aria-busy", "true");
  target.innerHTML = EXECUTIVE_LOADING;
  cards.innerHTML = "";
  const settled = await Promise.allSettled(EXECUTIVE_SOURCES.map(source => api(source.path)));
  const results = settled.map((outcome, index) => ({
    source: EXECUTIVE_SOURCES[index], status: outcome.status, value: outcome.value, error: outcome.reason
  }));
  const available = results.filter(result => result.status === "fulfilled").length;
  cards.innerHTML = executiveCards(results);
  target.innerHTML = (available ? "" : `<div class="agm-state agm-state--error" role="alert"><p class="agm-state__title">No reading is available right now</p><p>Each source below shows its own HTTP status. Nothing was estimated.</p></div>`)
    + `<div class="agm-table-wrap"><table class="agm-table agm-table--compact"><thead><tr><th>Area</th><th>Reading</th><th>Stored value</th></tr></thead><tbody>${executiveRows(results)}</tbody></table></div>`;
  target.setAttribute("aria-busy", "false");
  $("#executive-updated").textContent = available
    ? `${available} of ${results.length} readings available. Read at ${new Date().toISOString()}.`
    : "No reading is available right now. Nothing was estimated.";
  return results;
}

document.addEventListener("DOMContentLoaded", () => {
  const refresh = document.getElementById("executive-refresh");
  if (refresh) refresh.addEventListener("click", () => loadExecutive().catch(error => toast(error.message, true)));
});
