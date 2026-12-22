"use strict";
// AGM-015 T02 internal Academy assessment console. Uses only the existing routes that restricted production opens for the
// configured internal workspace; the server enforces staff, reviewer, workspace and Factory custody on every request.
const $ = s => document.querySelector(s);
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const GATES = ["decision", "customization", "qualityParity", "originality", "geographicAuthenticity"];
let composed = null;
let session = null, history = null, reviewer = false, busy = false, imageReady = false, imageUrl = null, loadSeq = 0;
const keys = new Map();
function tell(text, error = false) { $("#status").textContent = text; $("#status").dataset.error = String(error); $("#status").style.color = error ? "#b00020" : ""; }
function syncCommercialNavigation(access) {
  const allowed = access?.isAuthenticated === true && access?.canWrite === true;
  $("#academy-commercial-navigation").hidden = !allowed;
  $("#commercial-access-note").textContent = allowed
    ? "Operator navigation only. Commercial Desk and Mission Control independently enforce staff permissions and release controls. Nothing is accepted, paid, released or dispatched by following these links."
    : "Commercial navigation requires an authenticated operator session. Assigned reviewer access does not grant commercial authority. Each destination separately enforces its role and release controls.";
}
function ws() { return $("#workspace").value.trim(); }
function base() { return `/api/wedding-planner/workspaces/${ws()}`; }
function key(operation, payload) {
  const signature = JSON.stringify([ws(), operation, payload]);
  if (!keys.has(signature)) keys.set(signature, crypto.randomUUID());
  return keys.get(signature);
}
async function sha256(bytes) {
  return [...new Uint8Array(await crypto.subtle.digest("SHA-256", bytes))].map(b => b.toString(16).padStart(2, "0")).join("");
}
async function api(url, body) {
  const response = await fetch(url, { credentials: "same-origin", method: body ? "POST" : "GET",
    headers: { Accept: "application/json", ...(body ? { "Content-Type": "application/json", "X-CSRF-TOKEN": session?.csrfToken || "" } : {}) },
    ...(body ? { body: JSON.stringify(body) } : {}) });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ? `${data.error}${data.custody ? ` (${data.custody})` : ""}` : `Request failed (${response.status}).`);
  return data;
}
// Assessment is possible only for the current candidate whose image actually loaded, with every choice made explicitly.
function syncReview() {
  const choices = GATES.every(name => $("#review-form").elements[name].value);
  const ready = !busy && imageReady && !!history?.candidates.length;
  $("#review-ready").textContent = !history ? "Open a brief first." : !history.candidates.length ? "This brief has no candidate yet."
    : !imageReady ? "The current candidate image has not loaded; assessment is disabled." : choices ? "Ready to record." : "Choose the decision and all four gates.";
  $("#record").disabled = !(ready && choices);
}
async function act(run) {
  if (busy) return;
  busy = true; syncReview();
  try { await run(); } catch (e) { tell(e.message, true); } finally { busy = false; syncReview(); }
}
function line(parent, text) { const p = document.createElement("p"); p.textContent = text; parent.append(p); return p; }
function clearBrief() {
  history = null; imageReady = false;
  if (imageUrl) URL.revokeObjectURL(imageUrl);
  imageUrl = null; $("#image").removeAttribute("src"); $("#image").style.display = "none";
  $("#history").replaceChildren(); $("#current-brief").textContent = "none"; $("#review-form").reset();
  // A composed preview belongs to one brief: switching or reloading a brief discards it.
  composed = null; $("#compose-upload").disabled = true;
  const preview = $("#compose-preview"); if (preview.src) URL.revokeObjectURL(preview.src);
  preview.removeAttribute("src"); preview.style.display = "none";
  syncReview();
}

async function loadBrand() {
  const revisions = await api(`${base()}/brand-dna`), latest = revisions.at(-1);
  $("#brand-state").textContent = latest ? `Latest Brand DNA v${latest.version}: ${latest.status} (${latest.brandName})` : "No Brand DNA yet.";
  return latest;
}
async function loadBriefs() {
  const select = $("#brief"); select.replaceChildren();
  for (const b of await api(`${base()}/production/briefs`)) {
    const o = document.createElement("option"); o.value = b.id; o.textContent = `${b.headline} · ${b.referenceId} · ${b.id}`; select.append(o);
  }
}
async function openBrief(id) {
  const seq = ++loadSeq;
  clearBrief();
  if (!UUID.test(id)) throw new Error("Enter a valid brief ID.");
  const loaded = await api(reviewer ? `${base()}/production/review/briefs/${id}` : `${base()}/production/briefs/${id}`);
  if (seq !== loadSeq) return;
  history = loaded;
  $("#current-brief").textContent = history.brief.id;
  const box = $("#history");
  line(box, `Brief ${history.brief.id} · reference ${history.brief.referenceId} · quality: ${history.quality}`);
  // T03: the market and language the brief was prepared for and its staff-recorded evidence, shown before any gate is chosen so
  // geographic authenticity is judged against the brief. Evidence is staff-recorded, NOT independently validated; it never upgrades
  // an earlier verdict, so a fresh assessment is needed after evidence is added.
  const g = history.geography;
  if (g) {
    line(box, `Geography: market ${g.market} · language ${g.language} · casting ${g.castingStatus} · ${g.evidenceStatus}`).id = "geography";
    if (g.latestReviewGeography) line(box, `Latest assessment geography: ${g.latestReviewGeography}${g.latestReviewGeography === "FRESH_REVIEW_REQUIRED" ? " (evidence was added after it; record a fresh assessment)" : ""}`);
    for (const e of g.evidence || []) line(box, `Market evidence (${e.recordedBy}, ${e.recordedAt}, ${e.validation}${e.applies ? "" : ", NOT FOR THIS BRIEF SCOPE"}): ${e.sources.map(s => s.url ? `${s.description} <${s.url}>` : s.description).join(" | ")}`);
  }
  for (const c of history.candidates) line(box, `Candidate v${c.version} ${c.id} · ${c.label} · sha256 ${c.imageSha256}`);
  for (const j of history.independence || []) line(box, `Review ${j.reviewId} ${j.decision}: ${j.judgment} (producer ${j.producerRole}: ${j.producerEvidence}; reviewer: ${j.reviewerEvidence})`);
  for (const f of history.factoryImports || []) line(box, `Factory import job ${f.jobId}: rights ${f.rightsAtImport} v${f.rightsVersionAtImport}, producer ${f.producer}, Brand DNA ${f.brandDnaBinding}`);
  if (history.correctionPlan) line(box, `Correction plan: ${history.correctionPlan.status} · ${history.correctionPlan.correctionLines.join(" | ")}`
    + (history.correctionPlan.targetMarket ? ` · target ${history.correctionPlan.targetMarket} / ${history.correctionPlan.targetLanguage}` : ""));
  const latest = history.candidates.at(-1);
  if (latest) {
    const response = await fetch(reviewer ? `${base()}/production/review/briefs/${id}/candidates/${latest.id}/image` : `${base()}/production/briefs/${id}/candidates/${latest.id}/image`, { credentials: "same-origin" });
    if (seq !== loadSeq) return;
    if (!response.ok) { const d = await response.json().catch(() => null); line(box, `Image unavailable: ${d?.custody || d?.error || response.status}`); tell("Brief loaded; the current image is unavailable, so it cannot be assessed.", true); return; }
    imageUrl = URL.createObjectURL(await response.blob());
    const img = $("#image"); img.src = imageUrl;
    await img.decode();
    if (seq !== loadSeq) return;
    img.style.display = "block"; imageReady = true;
  }
  tell("Brief loaded.");
}

$("#review-form").addEventListener("change", syncReview);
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
  await loadBriefs(); $("#brief").value = result.brief.id; await openBrief(result.brief.id); tell("Production brief saved.");
}); });
$("#open").addEventListener("click", () => act(async () => openBrief((reviewer ? $("#brief-id").value : $("#brief").value).trim())));
$("#upload-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  if (!history) throw new Error("Open a brief first.");
  const file = $("#png").files[0]; if (!file || file.size > 1048576) throw new Error("Choose a PNG of at most 1 MiB.");
  const bytes = await file.arrayBuffer(), digest = await sha256(bytes);
  const imageBase64 = await new Promise((ok, fail) => { const r = new FileReader(); r.onload = () => ok(String(r.result).split(",")[1]); r.onerror = fail; r.readAsDataURL(file); });
  const payload = { expectedVersion: history.candidates.length ? history.candidates.at(-1).version : 0, label: $("#upload-label").value.trim(), notes: $("#upload-notes").value.trim() };
  // Retry key bound to the exact brief and the SHA-256 of the exact bytes.
  const idempotencyKey = key("upload", { briefId: history.brief.id, imageSha256: digest, ...payload });
  await api(`${base()}/production/briefs/${history.brief.id}/candidates`, { ...payload, imageBase64, idempotencyKey });
  await openBrief(history.brief.id); tell("Candidate uploaded. It awaits an independent assessment.");
}); });
// No-cost offline draft: AlphaTemplateComposer.render (existing, deterministic, no network) from the confirmed Brand DNA and open brief.
$("#compose").addEventListener("click", () => act(async () => {
  if (!history) throw new Error("Open a brief first.");
  // Capture the brief and format once, before any await, so the rendered bytes, label and binding always agree.
  const format = $("#compose-format").value === "square" ? "square" : "landscape", brief = history.brief;
  const brand = (await api(`${base()}/brand-dna`)).filter(x => x.status === "CONFIRMED").at(-1);
  if (!brand || brand.id !== brief.brandDnaId) throw new Error("The brief's Brand DNA must be the confirmed revision.");
  if (!window.AlphaTemplateComposer) throw new Error("The offline composer is unavailable.");
  const blob = await window.AlphaTemplateComposer.render({ format, brandName: brand.brandName,
    headline: brief.headline, cta: brief.cta, colors: brand.colors, market: brand.market });
  if (blob.size > 1048576) throw new Error("The composed PNG exceeds 1 MiB.");
  if (history?.brief.id !== brief.id) throw new Error("The brief changed while composing; compose again.");
  composed = { blob, briefId: brief.id, brandDnaId: brand.id, format };
  const preview = $("#compose-preview"); if (preview.src) URL.revokeObjectURL(preview.src);
  preview.src = URL.createObjectURL(blob); preview.style.display = "block"; $("#compose-upload").disabled = false;
  tell("Composed a draft preview. Inspect it before uploading.");
}));
$("#compose-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  if (!composed || !history || composed.briefId !== history.brief.id) throw new Error("Compose a preview for the open brief first.");
  const bytes = await composed.blob.arrayBuffer(), digest = await sha256(bytes);
  const imageBase64 = btoa(Array.from(new Uint8Array(bytes), b => String.fromCharCode(b)).join(""));
  const payload = { expectedVersion: history.candidates.length ? history.candidates.at(-1).version : 0, label: `Offline template draft (${composed.format})`,
    notes: `Composed by the signed-in operator with the Alpha offline template composer (AlphaTemplateComposer.render; deterministic; no AI, provider, reference image or external asset) from confirmed Brand DNA ${composed.brandDnaId} and this brief.` };
  await api(`${base()}/production/briefs/${history.brief.id}/candidates`, { ...payload, imageBase64,
    idempotencyKey: key("upload", { briefId: history.brief.id, imageSha256: digest, ...payload }) });
  composed = null; $("#compose-upload").disabled = true; $("#compose-preview").style.display = "none";
  await openBrief(history.brief.id); tell("Composed draft uploaded. It awaits an independent assessment.");
}); });
$("#import-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  if (!history) throw new Error("Open a brief first.");
  const asset = $("#asset").value.trim(); if (!UUID.test(asset)) throw new Error("Enter a valid Factory asset ID.");
  const result = await api(`/api/internal/factory-artwork/${asset}/academy-candidate`, { workspaceId: ws(), briefId: history.brief.id,
    expectedVersion: history.candidates.length ? history.candidates.at(-1).version : 0, label: $("#import-label").value.trim() });
  await openBrief(history.brief.id); tell(`Imported held artwork ${result.imageSha256} (producer ${result.producer}).`);
}); });
// T03: genuine market evidence only (sources the operator or reviewer actually consulted). Recorded against the open brief's
// own market and language under the signed-in verified principal; it never generates, publishes or contacts anyone.
$("#geo-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  if (!history) throw new Error("Open a brief first.");
  const description = $("#geo-description").value.trim(), url = $("#geo-url").value.trim();
  if (description.length < 20) throw new Error("Describe the market source in at least 20 characters.");
  if (url && !/^https:\/\//i.test(url)) throw new Error("A source URL must start with https://.");
  const sources = [{ description, url: url || null }];
  const result = await api(`${base()}/production/briefs/${history.brief.id}/geography-evidence`,
    { sources, idempotencyKey: key(`geo-${history.brief.id}`, sources) });
  await openBrief(history.brief.id); tell(`Market evidence recorded (staff-recorded, not independently validated). Record a fresh assessment for it to count.`);
}); });
$("#review-form").addEventListener("submit", e => { e.preventDefault(); act(async () => {
  if (!imageReady || !history?.candidates.length) throw new Error("The current candidate image must be loaded before assessment.");
  const candidate = history.candidates.at(-1), f = new FormData($("#review-form"));
  if (GATES.some(name => !f.get(name))) throw new Error("Choose the decision and all four gates.");
  const prior = history.reviews.filter(r => r.candidateId === candidate.id).sort((a, b) => a.version - b.version).at(-1);
  const payload = { expectedVersion: prior?.version || 0, decision: f.get("decision"), customization: f.get("customization"), qualityParity: f.get("qualityParity"),
    originality: f.get("originality"), geographicAuthenticity: f.get("geographicAuthenticity"), criticalDefect: f.get("criticalDefect") === "on",
    rationale: String(f.get("rationale") || "").trim(), preserve: String(f.get("preserve") || "").trim(), repair: String(f.get("repair") || "").trim() };
  await api(`${base()}/production/briefs/${history.brief.id}/candidates/${candidate.id}/reviews`, { ...payload, idempotencyKey: key(`review-${candidate.id}`, payload) });
  await openBrief(history.brief.id); tell("Assessment recorded.");
}); });

act(async () => {
  // The workspace is fixed (read-only); a valid ?workspace= override exists only for local fixtures. The server decides access.
  const requested = new URLSearchParams(location.search).get("workspace");
  if (requested && UUID.test(requested)) $("#workspace").value = requested;
  session = await api("/api/auth/session");
  syncCommercialNavigation(session);
  if (session.authenticationEnabled && !session.isAuthenticated) { tell("Sign in with your authorized operator or assigned reviewer account."); return; }
  reviewer = session.canReview && !session.canWrite;
  $("#who").textContent = `${session.displayName || "Signed in"} · ${reviewer ? "reviewer" : "operator"}`;
  for (const id of ["#brand-section", "#brief-section", "#candidate-section"]) $(id).hidden = reviewer;
  $("#review-section").hidden = !session.canReview;
  $("#geo-section").hidden = !session.canReview;
  $("#brief").hidden = reviewer; $("#brief-id-label").hidden = !reviewer;
  if (!reviewer) {
    await loadBrand();
    const references = await api(`${base()}/production/references`);
    for (const r of references) { const o = document.createElement("option"); o.value = r.nicheKey; o.textContent = `${r.nicheName} (${r.referenceId})`; $("#family").append(o); }
    await loadBriefs();
  }
  tell(reviewer ? "Reviewer: enter the brief ID the operator shared, then open it." : "Operator: confirm Brand DNA, create a brief, then upload or import a candidate.");
});
