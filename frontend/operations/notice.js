"use strict";
// Concise notices (owner relay 8089060051): a long boundary notice shows its first two sentences and keeps the rest,
// word for word, behind a "More" disclosure. Short notices are unchanged. Text only (no HTML is interpreted).
function setNotice(el, text) {
  if (!el) return;
  const value = String(text ?? "");
  const sentences = value.match(/[^.!?]+[.!?]+(?=\s|$)|[^.!?]+$/g) || [value];
  if (value.split(/\s+/).filter(Boolean).length < 30 || sentences.length <= 2 || typeof document === "undefined") {
    el.textContent = value;
    return;
  }
  const head = sentences.slice(0, 2).join("").trim();
  const rest = sentences.slice(2).join("").trim();
  el.textContent = head + " ";
  const more = document.createElement("details");
  more.className = "note-more";
  const summary = document.createElement("summary");
  summary.textContent = "More";
  more.append(summary, document.createTextNode(" " + rest));
  el.append(more);
  el.dataset.fullNotice = value;
}
if (typeof window !== "undefined") window.setNotice = setNotice;
