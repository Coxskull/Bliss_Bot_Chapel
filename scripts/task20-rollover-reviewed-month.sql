-- Explicit, operator-reviewed UTC month transition. Not a scheduler or migration.
-- Verify the actual target Supabase project and both provider evidence documents
-- independently before running. Retain evidence references in private finance custody.
-- Requires psql variables: previous_month, expected_verified_at, previous_final_usd,
-- previous_evidence_ref, new_month, new_evidence_at, new_conservative_usd,
-- new_evidence_ref, confirm=VERIFIED_MONTH_CLOSE_AND_NEW_MONTH.
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SELECT set_config('alpha.rollover.previous_month', :'previous_month', true),
       set_config('alpha.rollover.expected', :'expected_verified_at', true),
       set_config('alpha.rollover.previous_amount', :'previous_final_usd', true),
       set_config('alpha.rollover.previous_ref', :'previous_evidence_ref', true),
       set_config('alpha.rollover.new_month', :'new_month', true),
       set_config('alpha.rollover.evidence_at', :'new_evidence_at', true),
       set_config('alpha.rollover.new_amount', :'new_conservative_usd', true),
       set_config('alpha.rollover.new_ref', :'new_evidence_ref', true),
       set_config('alpha.rollover.confirm', :'confirm', true);
DO $guard$
DECLARE
 cfg public.alpha_ask_alpha_settings%ROWTYPE;
 prior_month date := current_setting('alpha.rollover.previous_month')::date;
 target_month date := current_setting('alpha.rollover.new_month')::date;
 expected timestamptz := current_setting('alpha.rollover.expected')::timestamptz;
 evidence timestamptz := current_setting('alpha.rollover.evidence_at')::timestamptz;
 prior_amount text := current_setting('alpha.rollover.previous_amount');
 new_amount text := current_setting('alpha.rollover.new_amount');
 prior_ref text := current_setting('alpha.rollover.previous_ref');
 new_ref text := current_setting('alpha.rollover.new_ref');
BEGIN
 IF current_user <> 'postgres' OR session_user <> 'postgres' OR current_database() <> 'postgres'
   OR current_setting('alpha.rollover.confirm') <> 'VERIFIED_MONTH_CLOSE_AND_NEW_MONTH'
 THEN RAISE EXCEPTION 'MONTH_CLOSE_ADMIN_CONFIRMATION_REQUIRED'; END IF;
 IF prior_amount !~ '^[0-9]{1,6}(\.[0-9]{1,6})?$'
   OR new_amount !~ '^[0-9]{1,6}(\.[0-9]{1,6})?$'
   OR prior_ref !~ '^[0-9a-f]{64}$' OR new_ref !~ '^[0-9a-f]{64}$' OR prior_ref=new_ref
 THEN RAISE EXCEPTION 'INVALID_MONTH_EVIDENCE'; END IF;
 IF target_month IS DISTINCT FROM date_trunc('month',clock_timestamp() AT TIME ZONE 'UTC')::date
   OR prior_month IS DISTINCT FROM (target_month-interval '1 month')::date
 THEN RAISE EXCEPTION 'EXACT_ADJACENT_UTC_MONTHS_REQUIRED'; END IF;
 IF NOT isfinite(expected) OR NOT isfinite(evidence)
   OR expected >= (target_month::timestamp AT TIME ZONE 'UTC')
   OR evidence < (target_month::timestamp AT TIME ZONE 'UTC')
   OR evidence > clock_timestamp() OR evidence < clock_timestamp()-interval '1 hour'
 THEN RAISE EXCEPTION 'FRESH_NEW_MONTH_EVIDENCE_REQUIRED'; END IF;
 PERFORM pg_catalog.pg_advisory_xact_lock(2941,20);
 SELECT * INTO cfg FROM public.alpha_ask_alpha_settings WHERE id=1 FOR UPDATE;
 IF NOT FOUND OR cfg.enabled IS DISTINCT FROM true
   OR cfg.metered_month IS DISTINCT FROM prior_month OR cfg.verified_at IS DISTINCT FROM expected
 THEN RAISE EXCEPTION 'PRIOR_METER_STATE_CHANGED'; END IF;
 IF EXISTS(SELECT 1 FROM public.alpha_ask_alpha_turns WHERE state IN ('UNKNOWN','RESERVED'))
 THEN RAISE EXCEPTION 'UNRESOLVED_USAGE_REQUIRES_REVIEW'; END IF;
 IF prior_amount::numeric < cfg.externally_billed_usd OR new_amount::numeric < 0.010000
 THEN RAISE EXCEPTION 'CONSERVATIVE_COST_EVIDENCE_REQUIRED'; END IF;
 -- Output a private reconciliation reference for operator custody. The settings
 -- table retains only the current month; never delete or rewrite prior turns.
 RAISE NOTICE 'MONTH_CLOSE_REVIEWED prior_month=% prior_external_usd=% previous_final_usd=% previous_evidence_sha256=% new_evidence_sha256=%',
   prior_month,cfg.externally_billed_usd,prior_amount,prior_ref,new_ref;
 UPDATE public.alpha_ask_alpha_settings SET metered_month=target_month,
   externally_billed_usd=new_amount::numeric,verified_at=evidence,updated_at=clock_timestamp()
 WHERE id=1;
 IF NOT FOUND THEN RAISE EXCEPTION 'METER_UPDATE_FAILED'; END IF;
END
$guard$;
COMMIT;
SELECT metered_month,externally_billed_usd,verified_at,enabled,
       verified_at+interval '24 hours' AS freshness_deadline
FROM public.alpha_ask_alpha_settings WHERE id=1;
