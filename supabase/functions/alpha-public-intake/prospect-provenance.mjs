// T01 (AGM-SEQUENTIAL-COMPLETION-015): conversion provenance for Factory prospect presentations.
// A held Factory presentation package (alpha.private-recruitment-presentation/v1) names its id as
// "<discovery uuid>.<locale>". When a merchant later submits the advertiser intake from that package's
// link (?ref=<presentation id>), the intake records that reference beside the request, so a genuine
// registration can be attributed to the discovery and review that produced it.
// It is a link claim, not verification: anyone holding the link can submit it, and it never carries
// contact data, consent, price, order or payment. An absent or malformed reference is simply not stored;
// it never blocks or alters the inquiry.
export const PRESENTATION_REF = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\.[a-z]{2}$/;

export function prospectPresentationRef(kind, value) {
  return kind === "advertiser" && typeof value === "string" && PRESENTATION_REF.test(value) ? value : null;
}

// Best effort, after the authoritative request and receipt exist; failure never loses the intake.
export async function recordProspectProvenance(client, requestId, ref) {
  if (!ref) return "NONE";
  try {
    const { error } = await client.from("alpha_public_intake_prospect_provenance")
      .insert({ request_id: requestId, presentation_ref: ref });
    return !error ? "RECORDED" : error.code === "23505" ? "ALREADY_RECORDED" : "NOT_RECORDED";
  } catch {
    return "NOT_RECORDED";
  }
}
