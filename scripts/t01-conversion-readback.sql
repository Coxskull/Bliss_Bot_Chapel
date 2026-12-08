-- T01 conversion readback (read-only, aggregate, no identity or contact data).
-- Advertiser inquiries in total and those attributed to a Factory prospect presentation by link.
-- A row here is a genuine inquiry, not an order, payment or verified business; attribution is a link claim.
SELECT
  count(*) FILTER (WHERE r.kind = 'advertiser') AS advertiser_inquiries,
  count(p.request_id) AS attributed_to_factory_presentation,
  count(DISTINCT split_part(p.presentation_ref, '.', 1)) AS distinct_discoveries,
  count(p.request_id) FILTER (WHERE r.intake_status <> 'NOT_YET_VERIFIED') AS attributed_and_reviewed,
  max(p.recorded_at) AS last_attributed_at
FROM public.alpha_public_intake_requests r
LEFT JOIN public.alpha_public_intake_prospect_provenance p ON p.request_id = r.id;
