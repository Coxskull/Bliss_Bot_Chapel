-- T01 claimed-origin readback (read-only, aggregate, advertiser inquiries only, no identity or contact data).
-- Definitions:
--   link claim           an inquiry submitted with a syntactically valid Factory presentation reference.
--                        Anyone holding a link can submit one; it is NOT confirmed Factory origin.
--   operator reviewed    intake_status moved off NOT_YET_VERIFIED by the existing staff review.
--   operator verified    the existing review recorded business_identity_verified AND decision_authority_verified.
-- None of these is qualification, registration, an order, payment or conversion; confirmed Factory origin
-- additionally needs the authenticated Factory lookup of the reference.
SELECT
  count(*) AS advertiser_inquiries,
  count(p.request_id) AS unverified_link_claims,
  count(DISTINCT p.presentation_ref) AS distinct_claimed_references,
  count(p.request_id) FILTER (WHERE r.intake_status <> 'NOT_YET_VERIFIED') AS link_claims_operator_reviewed,
  count(p.request_id) FILTER (WHERE r.business_identity_verified AND r.decision_authority_verified) AS link_claims_operator_verified,
  max(p.recorded_at) AS last_link_claim_at
FROM public.alpha_public_intake_requests r
LEFT JOIN public.alpha_public_intake_prospect_provenance p ON p.request_id = r.id
WHERE r.kind = 'advertiser';
