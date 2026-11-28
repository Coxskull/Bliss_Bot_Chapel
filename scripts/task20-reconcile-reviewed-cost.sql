-- Manual finance reconciliation only. Not a migration, RPC or scheduler.
-- Operator must verify the connected project is bkutbglzivfdnoerigyb, actual
-- provider evidence freshness and exact Ask Alpha Production project externally.
-- Inputs are independently reviewed; do not use queriedThroughUtc as evidence_at.
-- psql -X -v ON_ERROR_STOP=1 -v approved_month=YYYY-MM-01 \
--   -v expected_verified_at=UTC_TIMESTAMP -v evidence_at=UTC_TIMESTAMP \
--   -v conservative_usd=DECIMAL -v confirm=VERIFIED_MANUAL_FINANCE_EVIDENCE \
--   -f scripts/task20-reconcile-reviewed-cost.sql
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SELECT set_config('alpha.finance.confirm', :'confirm', true),
       set_config('alpha.finance.month', :'approved_month', true),
       set_config('alpha.finance.expected', :'expected_verified_at', true),
       set_config('alpha.finance.evidence', :'evidence_at', true),
       set_config('alpha.finance.usd', :'conservative_usd', true);
DO $guard$
DECLARE
  cfg public.alpha_ask_alpha_settings%ROWTYPE;
  target_month date := current_setting('alpha.finance.month')::date;
  expected timestamptz := current_setting('alpha.finance.expected')::timestamptz;
  evidence timestamptz := current_setting('alpha.finance.evidence')::timestamptz;
  amount_text text := current_setting('alpha.finance.usd');
  amount numeric;
BEGIN
  IF current_user <> 'postgres' OR session_user <> 'postgres'
    OR current_database() <> 'postgres'
    OR current_setting('alpha.finance.confirm') <> 'VERIFIED_MANUAL_FINANCE_EVIDENCE'
  THEN RAISE EXCEPTION 'MANUAL_FINANCE_ADMIN_REQUIRED'; END IF;
  IF amount_text !~ '^[0-9]{1,7}(\.[0-9]{1,6})?$'
  THEN RAISE EXCEPTION 'INVALID_FINANCE_AMOUNT'; END IF;
  amount := amount_text::numeric;
  -- Same transaction lock as the existing reserve and settle functions.
  PERFORM pg_catalog.pg_advisory_xact_lock(2941,20);
  SELECT * INTO cfg FROM public.alpha_ask_alpha_settings WHERE id=1 FOR UPDATE;
  IF NOT FOUND OR cfg.enabled IS DISTINCT FROM true
    OR target_month IS DISTINCT FROM date_trunc('month',clock_timestamp() AT TIME ZONE 'UTC')::date
    OR cfg.metered_month IS DISTINCT FROM target_month
    OR cfg.verified_at IS DISTINCT FROM expected
  THEN RAISE EXCEPTION 'METER_STATE_CHANGED_OR_MONTH_ROLLOVER_REQUIRED'; END IF;
  IF NOT isfinite(expected) OR NOT isfinite(evidence)
    OR evidence <= expected OR evidence > clock_timestamp()
    OR evidence < clock_timestamp()-interval '1 hour'
    OR (evidence AT TIME ZONE 'UTC')::date < target_month
  THEN RAISE EXCEPTION 'FRESH_REVIEWED_EVIDENCE_REQUIRED'; END IF;
  IF EXISTS(SELECT 1 FROM public.alpha_ask_alpha_turns WHERE state IN ('UNKNOWN','RESERVED'))
  THEN RAISE EXCEPTION 'UNRESOLVED_USAGE_REQUIRES_REVIEW'; END IF;
  IF amount < cfg.externally_billed_usd
  THEN RAISE EXCEPTION 'NO_SAME_MONTH_METER_REDUCTION'; END IF;
  UPDATE public.alpha_ask_alpha_settings
     SET externally_billed_usd=amount, verified_at=evidence, updated_at=clock_timestamp()
   WHERE id=1;
  IF NOT FOUND THEN RAISE EXCEPTION 'METER_UPDATE_FAILED'; END IF;
END
$guard$;
COMMIT;
SELECT metered_month,externally_billed_usd,verified_at,enabled,
       verified_at+interval '24 hours' AS freshness_deadline
FROM public.alpha_ask_alpha_settings WHERE id=1;
