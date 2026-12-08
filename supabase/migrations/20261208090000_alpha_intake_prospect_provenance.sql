-- T01 (AGM-SEQUENTIAL-COMPLETION-015): attribute a genuine advertiser inquiry to the held Factory
-- prospect presentation whose link it came from. Additive; no backfill; existing intake unchanged.
-- Stores only the presentation id ("<discovery uuid>.<locale>"), never contact data, consent or price.
CREATE TABLE public.alpha_public_intake_prospect_provenance (
  request_id uuid PRIMARY KEY REFERENCES public.alpha_public_intake_requests(id) ON DELETE CASCADE,
  presentation_ref text NOT NULL CHECK (presentation_ref ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\.[a-z]{2}$'),
  attribution text NOT NULL DEFAULT 'LINK_CLAIM_UNVERIFIED' CHECK (attribution = 'LINK_CLAIM_UNVERIFIED'),
  recorded_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX alpha_public_intake_prospect_provenance_ref
  ON public.alpha_public_intake_prospect_provenance (presentation_ref);
ALTER TABLE public.alpha_public_intake_prospect_provenance ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON public.alpha_public_intake_prospect_provenance FROM anon, authenticated;
