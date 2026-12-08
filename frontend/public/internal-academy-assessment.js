"use strict";
// AGM-015 T02 internal Academy assessment console. Uses only the existing routes that restricted production opens for the
// configured internal workspace; the server enforces staff, reviewer, workspace and Factory custody on every request.
const $ = s => document.querySelector(s);
let session = null, history = null, reviewer = false;
const keys = new Map();
function tell(text, error = false) { $("#status").textContent = text; $("#status").style.color = error ? "#b00020" : ""; }
function ws() { return $("#workspace").value.trim(); }
function base() { return `/api/wedding-planner/workspaces/${ws()}`; }
function key(operation, payload) {
  const signature = JSON.stringify([ws(), operation, payload]);
  if (!keys.has(signature)) keys.set(signature, crypto.randomUUID());
  return keys.get(signature);
}
async function api(url, body) {
  const response = await fetch(url, { credentials: "same-origin", method: body ? "POST" : "GET",
    headers: { Accept: "application/json", ...(body ? { "Content-Type": "application/json", "X-CSRF-TOKEN": session?.csrfToken || "" } : {}) },
    ...(body ? { body: JSON.stringify(body) } : {}) });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ? `${data.error}${data.custody ? ` (${data.custody})` : ""}` : `Request failed (${response.status}).`);
  return data;
}
async function act(run) { try { await run(); } catch (e) { tell(e.message, true); } }
function line(parent, text) { const p = document.createElement("p"); p.textContent = text; parent.append(p); return p; }

async function loadBrand() {
  const revisions = await api(`${base()}/brand-dna`), latest = revisions.at(-1);
  $("#brand-state").textContent = latest ? `Latest Brand DNA v${latest.version}: ${latest.status} (${latest.brandName})` : "No Brand DNA yet.";
  return latest;
}
async function loadBriefs() {
  const select = $("#brief"); select.replaceChildren();
  if (reviewer) { line($("#history"), "Reviewers open a brief by its ID (shared by the operator)."); const o = document.createElement("option"); o.textContent = "Enter brief ID below"; select.append(o); return; }
  for (const b of await api(`${base()}/production/briefs`)) {
    const o = document.createElement("option"); o.value = b.id; o.textContent = `${b.headline} · ${b.referenceId} · ${b.id}`; select.append(o);
  }
}
async function openBrief(id) {
  history = await api(reviewer ? `${base()}/production/review/briefs/${id}` : `${base()}/production/briefs/${id}`);
  const box = $("#history"); box.replaceChildren();
  line(box, `Brief ${history.brief.id} · reference ${history.brief.referenceId} · quality: ${history.quality}`);
  for (const c of history.candidates) line(box, `Candidate v${c.version} ${c.id} · ${c.label} · sha256 ${c.imageSha256}`);
  for (const j of history.independence || []) line(box, `Review ${j.reviewId} ${j.decision}: ${j.judgment} (producer ${j.producerRole}: ${j.producerEvidence}; reviewer: ${j.reviewerEvidence})`);
  for (const f of history.factoryImports || []) line(box, `Factory import job ${f.jobId}: rights ${f.rightsAtImport} v${f.rightsVersionAtImport}, producer ${f.producer}, Brand DNA ${f.brandDnaBinding}`);
  if (history.correctionPlan) line(box, `Correction plan: ${history.correctionPlan.status} · ${history.correctionPlan.correctionLines.join(" | ")}`);
  const latest = history.candidates.at(-1), img = $("#image");
  img.style.display = "none";
  if (latest) {
    const response = await fetch(reviewer ? `${base()}/production/review/briefs/${id}/candidates/${latest.id}/image` : `${base()}/production/briefs/${id}/candidates/${latest.id}/image`, { credentials: "same-origin" });
    if (response.ok) { img.src = URL.createObjectURL(await response.blob()); img.style.display = "block"; }
    else { const d = await response.json().catch(() => null); line(box, `Image unavailable: ${d?.custody || d?.error || response.status}`); }
  }
  tell("Brief loaded.");
}

$("#brand-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  const f = Object.fromEntries(new FormData($("#brand-form")).entries()), latest = await loadBrand();
  const payload = { fields: f, expectedVersion: latest?.version || 0 };
  await api(`${base()}/brand-dna`, { ...payload, idempotencyKey: key("brand", payload) }); await loadBrand(); tell("Brand DNA draft saved.");
}); });
$("#confirm-brand").addEventListener("click", () => act(async () => {
  const latest = await loadBrand(); if (!latest) throw new Error("Save a draft first.");
  const payload = { expectedVersion: latest.version };
  await api(`${base()}/brand-dna/confirm`, { ...payload, idempotencyKey: key("confirm", payload) }); await loadBrand(); tell("Brand DNA confirmed.");
}));
$("#brief-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  const latest = await loadBrand(); if (latest?.status !== "CONFIRMED") throw new Error("Confirm Brand DNA first.");
  const payload = { brandDnaId: latest.id, family: $("#family").value, headline: $("#headline").value.trim(), cta: $("#cta").value.trim() };
  const result = await api(`${base()}/production/briefs`, { ...payload, idempotencyKey: key("brief", payload) });
  await loadBriefs(); await openBrief(result.brief.id);
}); });
$("#open").addEventListener("click", () => act(async () => {
  const id = reviewer ? prompt("Brief ID") : $("#brief").value; if (id) await openBrief(id.trim());
}));
$("#upload-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  if (!history) throw new Error("Open a brief first.");
  const file = $("#png").files[0]; if (!file || file.size > 1048576) throw new Error("Choose a PNG of at most 1 MiB.");
  const imageBase64 = await new Promise((ok, fail) => { const r = new FileReader(); r.onload = () => ok(String(r.result).split(",")[1]); r.onerror = fail; r.readAsDataURL(file); });
  const payload = { expectedVersion: history.candidates.length ? history.candidates.at(-1).version : 0, label: $("#upload-label").value.trim(), notes: $("#upload-notes").value.trim(), imageBase64 };
  await api(`${base()}/production/briefs/${history.brief.id}/candidates`, { ...payload, idempotencyKey: key("upload", { ...payload, imageBase64: imageBase64.length }) });
  await openBrief(history.brief.id); tell("Candidate uploaded. It awaits an independent assessment.");
}); });
$("#import-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  if (!history) throw new Error("Open a brief first.");
  const asset = $("#asset").value.trim();
  const result = await api(`/api/internal/factory-artwork/${asset}/academy-candidate`, { workspaceId: ws(), briefId: history.brief.id,
    expectedVersion: history.candidates.length ? history.candidates.at(-1).version : 0, label: $("#import-label").value.trim() });
  await openBrief(history.brief.id); tell(`Imported held artwork ${result.imageSha256} (producer ${result.producer}).`);
}); });
$("#review-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  if (!history?.candidates.length) throw new Error("Open a brief with a candidate first.");
  const candidate = history.candidates.at(-1), f = new FormData($("#review-form"));
  const prior = history.reviews.filter(r => r.candidateId === candidate.id).sort((a, b) => a.version - b.version).at(-1);
  const payload = { expectedVersion: prior?.version || 0, decision: f.get("decision"), customization: f.get("customization"), qualityParity: f.get("qualityParity"),
    originality: f.get("originality"), geographicAuthenticity: f.get("geographicAuthenticity"), criticalDefect: f.get("criticalDefect") === "on",
    rationale: String(f.get("rationale") || "").trim(), preserve: String(f.get("preserve") || "").trim(), repair: String(f.get("repair") || "").trim() };
  await api(`${base()}/production/briefs/${history.brief.id}/candidates/${candidate.id}/reviews`, { ...payload, idempotencyKey: key(`review-${candidate.id}`, payload) });
  await openBrief(history.brief.id); tell("Assessment recorded.");
}); });

act(async () => {
  session = await api("/api/auth/session");
  if (!session.isAuthenticated) { tell("Sign in with your authorized operator or assigned reviewer account."); return; }
  reviewer = session.canReview && !session.canWrite;
  $("#who").textContent = `${session.displayName || "Signed in"} · ${reviewer ? "reviewer" : "operator"}`;
  for (const id of ["#brand-section", "#brief-section", "#candidate-section"]) $(id).hidden = reviewer;
  $("#review-section").hidden = !session.canReview;
  if (!reviewer) {
    await loadBrand();
    const references = await api(`${base()}/production/references`);
    for (const r of references) { const o = document.createElement("option"); o.value = r.nicheKey; o.textContent = `${r.nicheName} (${r.referenceId})`; $("#family").append(o); }
  }
  await loadBriefs();
  tell(reviewer ? "Reviewer: open the brief ID the operator shares." : "Operator: confirm Brand DNA, create a brief, then upload or import a candidate.");
});
