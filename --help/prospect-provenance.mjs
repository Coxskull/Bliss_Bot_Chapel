// T01 (AGM-SEQUENTIAL-COMPLETION-015): the CLAIMED origin of an advertiser inquiry from a held Factory
// prospect presentation link (alpha.private-recruitment-presentation/v1, held outreach draft intakeUrl).
//
// Public reference (shared syntax with the Factory, Devin #518):
//   ref = "p1-" + first 32 hex chars of SHA-256(utf8("alpha.presentation-ref/v1\n" + presentationId))
// where presentationId is the existing "<discovery uuid>.<locale>". It is opaque (no internal UUID in the
// public link), deterministic from existing package identity (no new store), and never an authorization
// token. Only the Factory can map it back, through its authenticated read.
//
// Semantics:
// - A link claim, not verification or conversion: anyone holding the link can submit it.
// - Recorded only for a NEWLY created advertiser inquiry, after its authoritative request and receipt.
//   A replay of an existing request key (identical-submission retry) never adds, changes or replaces an
//   attribution; the first submission wins, and the table grants no UPDATE.
// - Best effort: an absent or malformed reference, or a failed write (including the table not yet applied),
//   never blocks, alters or fails the inquiry. A failed first write is not retried by a later replay.
export const PRESENTATION_REF = /^p1-[0-9a-f]{32}$/;
export const REF_DOMAIN = "alpha.presentation-ref/v1\n";
export const PRESENTATION_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\.[a-z]{2}$/;

export async function presentationRefFor(presentationId) {
  if (typeof presentationId !== "string" || !PRESENTATION_ID.test(presentationId)) return null;
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(REF_DOMAIN + presentationId));
  return "p1-" + [...new Uint8Array(digest)].map(b => b.toString(16).padStart(2, "0")).join("").slice(0, 32);
}

export function prospectPresentationRef(kind, value) {
  return kind === "advertiser" && typeof value === "string" && PRESENTATION_REF.test(value) ? value : null;
}

// `created` is true only when this request inserted the inquiry row (not a replay of an existing key).
export async function recordProspectProvenance(client, requestId, ref, created) {
  if (!ref) return "NONE";
  if (!created) return "REPLAY_NOT_RECORDED";
  try {
    const { error } = await client.from("alpha_public_intake_prospect_provenance")
      .insert({ request_id: requestId, presentation_ref: ref });
    return !error ? "RECORDED" : error.code === "23505" ? "ALREADY_RECORDED" : "NOT_RECORDED";
  } catch {
    return "NOT_RECORDED";
  }
}
