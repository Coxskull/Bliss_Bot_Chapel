// Report-only projection of consented public creator interest for Creator Scout.
// It never returns name, email, website, organization, category, description, budget or raw row IDs,
// and a public form submission is not proof of identity, audience, rights or availability.
export const SCHEMA = "alpha.bliss.creator-scout-readback/v1";
export const MAX_ROWS = 200;
// Mirrors alpha-intake-operator-review/review-core.mjs: versions accepted by the live intake constraint.
const SUPPORTED_NOTICES = new Set(["AGM-INTEREST-2026-11-05", "AGM-INTEREST-2026-11-05-GHL",
  "AGM-INTEREST-2026-11-08-GHL-01", "AGM-FULL-SPECTRUM-BUDGET-2026-11-08-V1"]);
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
// The approved operating markets (alpha_public_intake_requests budget constraint). Creator `market`
// is free text, so it is reduced to one of these codes or OTHER and never echoed.
const MARKETS = [["SANTO_DOMINGO", "SANTO DOMINGO"], ["PANAMA_CITY", "PANAMA"], ["MEDELLIN", "MEDELLIN"],
  ["MANILA", "MANILA"], ["KUALA_LUMPUR", "KUALA LUMPUR"], ["JAKARTA", "JAKARTA"], ["BUCHAREST", "BUCHAREST"],
  ["MADRID", "MADRID"], ["LISBON", "LISBON"], ["VILNIUS", "VILNIUS"]];

const hex = bytes => Array.from(new Uint8Array(bytes), b => b.toString(16).padStart(2, "0")).join("");
export const sha256 = async text => hex(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text)));

export function marketCode(text) {
  if (typeof text !== "string") return "OTHER";
  const t = " " + text.normalize("NFD").replace(/[̀-ͯ]/g, "").toUpperCase().replace(/[^A-Z]+/g, " ").trim() + " ";
  const hits = MARKETS.filter(([, name]) => t.includes(" " + name + " ")).map(([code]) => code);
  return hits.length === 1 ? hits[0] : "OTHER";
}

export async function buildCreatorScoutReport(rows, generatedAt) {
  if (!Array.isArray(rows) || rows.length > MAX_ROWS) throw Error("SCOUT_PAGE_INVALID");
  const seen = new Set(), items = [];
  for (const r of rows) {
    if (!r || r.kind !== "creator" || !UUID.test(r.id || "") || seen.has(r.id)) throw Error("SCOUT_ROW_INVALID");
    seen.add(r.id);
    const received = Date.parse(r.created_at);
    if (!Number.isFinite(received)) throw Error("SCOUT_ROW_INVALID");
    const consented = r.processing_acknowledged === true && r.adult_confirmed === true && SUPPORTED_NOTICES.has(r.notice_version);
    // Only consented interest is reported at all; the count of held rows is returned separately.
    if (!consented) continue;
    const reviewState = r.intake_status === "NOT_YET_VERIFIED" ? "UNREVIEWED"
      : r.intake_status === "UNDER_REVIEW" ? "UNDER_REVIEW" : r.intake_status === "ARCHIVED" ? "ARCHIVED" : null;
    if (!reviewState) throw Error("SCOUT_ROW_INVALID");
    const item = { scoutId: (await sha256("alpha-creator-scout/v1\n" + r.id.toLowerCase())).slice(0, 32),
      market: marketCode(r.market), receivedDate: new Date(received).toISOString().slice(0, 10),
      reviewState, noticeVersion: r.notice_version };
    item.evidenceSha256 = await sha256(JSON.stringify(item));
    items.push(Object.freeze(item));
  }
  items.sort((a, b) => b.receivedDate.localeCompare(a.receivedDate) || a.scoutId.localeCompare(b.scoutId));
  const body = { schema: SCHEMA, source: "BLISS_PUBLIC_CREATOR_INTEREST_CONSENTED", generatedAt, readonly: true,
    count: items.length, heldWithoutConsent: rows.length - items.length, items,
    contactAuthorized: false, verificationAuthorized: false, invitationAuthorized: false, paymentAuthorized: false };
  return Object.freeze({ ...body, reportSha256: await sha256(JSON.stringify(body)) });
}
