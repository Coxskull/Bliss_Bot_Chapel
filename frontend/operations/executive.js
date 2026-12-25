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
      ["Sign-in required", s.authenticationEnabled ? "Yes" : "No"]
    ]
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

async function loadExecutive() {
  const target = $("#executive-readings");
  target.setAttribute("aria-busy", "true");
  target.innerHTML = emptyState("Loading stored readings…");
  const settled = await Promise.allSettled(EXECUTIVE_SOURCES.map(source => api(source.path)));
  const results = settled.map((outcome, index) => ({
    source: EXECUTIVE_SOURCES[index], status: outcome.status, value: outcome.value, error: outcome.reason
  }));
  const available = results.filter(result => result.status === "fulfilled").length;
  target.innerHTML = `<table><thead><tr><th>Area</th><th>Reading</th><th>Stored value</th></tr></thead><tbody>${executiveRows(results)}</tbody></table>`;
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
