#!/usr/bin/env bash
# Real PostgreSQL rehearsal of supabase/migrations/20261208090000_alpha_intake_prospect_provenance.sql.
# Fixture mirrors the hosted catalog read on 2026-12-08 (project bkutbglzivfdnoerigyb): owner postgres,
# service_role BYPASSRLS with full privileges on the intake tables, parent PK id uuid default gen_random_uuid(),
# and Supabase's default grants to anon/authenticated/service_role on new public tables.
# Usage: PGHOST=... PGPORT=... PGUSER=postgres bash scripts/t01-provenance-migration-rehearsal.sh
set -euo pipefail
db="t01_rehearsal_$$"
psql -v ON_ERROR_STOP=1 -qAtc "CREATE DATABASE $db"
trap 'psql -qAtc "DROP DATABASE IF EXISTS $db" >/dev/null' EXIT
run() { psql -d "$db" -v ON_ERROR_STOP=1 -qAt "$@"; }
run <<'SQL'
DO $$ BEGIN
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname='anon') THEN CREATE ROLE anon NOLOGIN; END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname='authenticated') THEN CREATE ROLE authenticated NOLOGIN; END IF;
  IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname='service_role') THEN CREATE ROLE service_role NOLOGIN BYPASSRLS; END IF;
END $$;
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT ALL ON TABLES TO anon, authenticated, service_role;
GRANT USAGE ON SCHEMA public TO anon, authenticated, service_role;
CREATE TABLE public.alpha_public_intake_requests (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), kind text NOT NULL, intake_status text NOT NULL DEFAULT 'NOT_YET_VERIFIED',
  business_identity_verified boolean NOT NULL DEFAULT false, decision_authority_verified boolean NOT NULL DEFAULT false);
SQL
run -f supabase/migrations/20261208090000_alpha_intake_prospect_provenance.sql
run <<'SQL'
CREATE FUNCTION pg_temp.expect_fail(stmt text, state text) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  BEGIN EXECUTE stmt; EXCEPTION WHEN OTHERS THEN
    IF SQLSTATE <> state THEN RAISE EXCEPTION 'expected % got % for %', state, SQLSTATE, stmt; END IF; RETURN; END;
  RAISE EXCEPTION 'expected failure % for %', state, stmt;
END $$;
-- Catalog: exact privileges (PUBLIC/anon/authenticated none; service_role SELECT+INSERT only), RLS on.
DO $$ BEGIN
  IF (SELECT string_agg(grantee||':'||privilege_type, ',' ORDER BY grantee, privilege_type)
      FROM information_schema.role_table_grants WHERE table_name='alpha_public_intake_prospect_provenance' AND grantee<>'postgres')
     IS DISTINCT FROM 'service_role:INSERT,service_role:SELECT' THEN RAISE EXCEPTION 'unexpected grants'; END IF;
  IF NOT (SELECT relrowsecurity FROM pg_class WHERE oid='public.alpha_public_intake_prospect_provenance'::regclass) THEN RAISE EXCEPTION 'rls off'; END IF;
END $$;
INSERT INTO public.alpha_public_intake_requests (id, kind) VALUES
  ('00000000-0000-4000-8000-000000000001','advertiser'), ('00000000-0000-4000-8000-000000000002','advertiser'),
  ('00000000-0000-4000-8000-000000000003','creator');
GRANT ALL ON public.alpha_public_intake_requests TO service_role;
SET ROLE service_role;
INSERT INTO public.alpha_public_intake_prospect_provenance (request_id, presentation_ref)
  VALUES ('00000000-0000-4000-8000-000000000001', 'p1-0123456789abcdef0123456789abcdef');
-- First submission wins: no second row, no update, no direct delete.
SELECT pg_temp.expect_fail($q$INSERT INTO public.alpha_public_intake_prospect_provenance (request_id, presentation_ref)
  VALUES ('00000000-0000-4000-8000-000000000001', 'p1-ffffffffffffffffffffffffffffffff')$q$, '23505');
SELECT pg_temp.expect_fail($q$UPDATE public.alpha_public_intake_prospect_provenance SET presentation_ref='p1-ffffffffffffffffffffffffffffffff'$q$, '42501');
SELECT pg_temp.expect_fail($q$DELETE FROM public.alpha_public_intake_prospect_provenance$q$, '42501');
-- Shape and integrity.
SELECT pg_temp.expect_fail($q$INSERT INTO public.alpha_public_intake_prospect_provenance (request_id, presentation_ref)
  VALUES ('00000000-0000-4000-8000-000000000002', '0b8f2c2e-6a1d-4c3e-9f00-1a2b3c4d5e6f.ro')$q$, '23514');
SELECT pg_temp.expect_fail($q$INSERT INTO public.alpha_public_intake_prospect_provenance (request_id, presentation_ref, attribution)
  VALUES ('00000000-0000-4000-8000-000000000002', 'p1-0123456789abcdef0123456789abcdef', 'VERIFIED')$q$, '23514');
SELECT pg_temp.expect_fail($q$INSERT INTO public.alpha_public_intake_prospect_provenance (request_id, presentation_ref)
  VALUES ('00000000-0000-4000-8000-0000000000ff', 'p1-0123456789abcdef0123456789abcdef')$q$, '23503');
RESET ROLE;
SET ROLE anon;
SELECT pg_temp.expect_fail($q$SELECT 1 FROM public.alpha_public_intake_prospect_provenance$q$, '42501');
SELECT pg_temp.expect_fail($q$INSERT INTO public.alpha_public_intake_prospect_provenance (request_id, presentation_ref)
  VALUES ('00000000-0000-4000-8000-000000000002', 'p1-0123456789abcdef0123456789abcdef')$q$, '42501');
RESET ROLE;
SET ROLE authenticated;
SELECT pg_temp.expect_fail($q$SELECT 1 FROM public.alpha_public_intake_prospect_provenance$q$, '42501');
RESET ROLE;
SQL
# Readback runs and counts only advertiser inquiries; a claim is not verification.
out=$(run -F, -f scripts/t01-conversion-readback.sql)
case "$out" in "2,1,1,0,0,"*) ;; *) echo "unexpected readback: $out" >&2; exit 1;; esac
# Privacy erasure of the inquiry (service_role, as the hosted erasure path) cascades the claim.
run -c "SET ROLE service_role; DELETE FROM public.alpha_public_intake_requests WHERE id='00000000-0000-4000-8000-000000000001';"
[ "$(run -c 'SELECT count(*) FROM public.alpha_public_intake_prospect_provenance')" = "0" ]
echo "T01_PROVENANCE_MIGRATION_REHEARSAL=PASS"
