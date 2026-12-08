-- T01 (AGM-SEQUENTIAL-COMPLETION-015): an advertiser inquiry's CLAIMED origin from a held Factory prospect
-- presentation link. Additive; no backfill; the existing intake is unchanged.
-- The stored value is an opaque public reference (p1-<32 hex>, a domain-separated SHA-256 prefix of the
-- Factory presentation id), never the internal discovery UUID, contact data, consent, price or payment.
-- It is a link claim: anyone holding the link can submit it. Confirmation that it names a real qualified
-- package is a separate authenticated Factory lookup plus the existing staff intake review.
-- First submission wins: service_role may only SELECT and INSERT, so an attribution can never be changed;
-- the row disappears only with its inquiry (privacy erasure cascades from the parent).
CREATE TABLE public.alpha_public_intake_prospect_provenance (
  request_id uuid PRIMARY KEY REFERENCES public.alpha_public_intake_requests(id) ON DELETE CASCADE,
  presentation_ref text NOT NULL CHECK (presentation_ref ~ '^p1-[0-9a-f]{32}$'),
  attribution text NOT NULL DEFAULT 'LINK_CLAIM_UNVERIFIED' CHECK (attribution = 'LINK_CLAIM_UNVERIFIED'),
  recorded_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX alpha_public_intake_prospect_provenance_ref
  ON public.alpha_public_intake_prospect_provenance (presentation_ref);
ALTER TABLE public.alpha_public_intake_prospect_provenance ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON public.alpha_public_intake_prospect_provenance FROM PUBLIC, anon, authenticated, service_role;
GRANT SELECT, INSERT ON public.alpha_public_intake_prospect_provenance TO service_role;
