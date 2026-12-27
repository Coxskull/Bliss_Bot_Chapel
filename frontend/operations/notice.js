"use strict";
// Concise notices: keep the first two sentences and every material boundary visible.
// Only optional trailing guidance may be disclosed. Preserve the original text, including dotted tokens.
const NOTICE_BOUNDARY = /\b(?:no|not|nothing|none|never|cannot|can't|read.only|restrict\w*|must|only|without|unless|requires?|required|prohibited|blocked|disabled|unavailable|refus\w*|deni\w*|STOP|auth\w*|access|approv\w*|consent|privacy|rights|legal|terms|payment\w*|refund\w*|checkout|billing|charges?|settlement|payout\w*|spend\w*|budget\w*|cost\w*|financ\w*|outreach|dispatch\w*|deliver\w*|send\w*|sent|release\w*|provider\w*|credential\w*|secret\w*|account\w*|verification|verif\w*|safety|security|data|error\w*)\b|\b[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+\b/i;
function setNotice(el, text) {
  if (!el) return;
  const value = String(text ?? "");
  const sentences = (value.match(/[\s\S]*?(?:[.!?]+(?=\s|$)|$)/g) || [value]).filter(Boolean);
  const plain = () => { el.textContent = value; if (el.dataset) delete el.dataset.fullNotice; };
  if (value.split(/\s+/).filter(Boolean).length < 30 || sentences.length <= 2 || typeof document === "undefined") {
    plain();
    return;
  }
  let visible = 2;
  for (let i = 2; i < sentences.length; i++) {
    if (NOTICE_BOUNDARY.test(sentences[i])) visible = i + 1;
  }
  const head = sentences.slice(0, visible).join("");
  const rest = sentences.slice(visible).join("");
  if (!rest.trim()) { plain(); return; }
  el.textContent = head + " ";
  const more = document.createElement("details");
  more.className = "note-more";
  const summary = document.createElement("summary");
  summary.textContent = "More";
  more.append(summary, document.createTextNode(rest));
  el.append(more);
  if (el.dataset) el.dataset.fullNotice = value;
}
if (typeof window !== "undefined") window.setNotice = setNotice;
