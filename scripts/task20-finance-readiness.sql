-- Task20 private finance preflight. Run against the existing verified Ask Alpha
-- production project only. No model request, writes, credentials or customer data.
\set ON_ERROR_STOP on
BEGIN READ ONLY;
SET LOCAL statement_timeout='10s';
DO $guard$
BEGIN
 IF current_user <> 'postgres' OR session_user <> 'postgres' OR current_database() <> 'postgres'
 THEN RAISE EXCEPTION 'PRIVATE_FINANCE_ADMIN_REQUIRED'; END IF;
END
$guard$;
WITH clock AS (
 SELECT statement_timestamp() AS observed_at,
        date_trunc('month',statement_timestamp() AT TIME ZONE 'UTC')::date AS utc_month
), unresolved AS (
 SELECT count(*) FILTER (WHERE state='RESERVED') AS reserved_count,
        count(*) FILTER (WHERE state='UNKNOWN') AS unknown_count
 FROM public.alpha_ask_alpha_turns WHERE state IN ('UNKNOWN','RESERVED')
)
SELECT clock.observed_at,clock.utc_month,cfg.metered_month,cfg.enabled,
       cfg.externally_billed_usd,cfg.verified_at,
       cfg.verified_at+interval '24 hours' AS freshness_deadline,
       (clock.utc_month+interval '1 month') AT TIME ZONE 'UTC' AS next_month_boundary,
       unresolved.reserved_count,unresolved.unknown_count,
       CASE
        WHEN cfg.id IS NULL THEN 'SETTINGS_MISSING'
        WHEN cfg.enabled IS DISTINCT FROM true THEN 'DISABLED'
        WHEN unresolved.reserved_count+unresolved.unknown_count>0 THEN 'REVIEW_UNRESOLVED_USAGE'
        WHEN cfg.metered_month IS DISTINCT FROM clock.utc_month THEN 'REVIEW_MONTH_ROLLOVER'
        WHEN cfg.verified_at IS NULL OR NOT isfinite(cfg.verified_at)
          OR cfg.verified_at>clock.observed_at
          OR cfg.verified_at+interval '24 hours'<=clock.observed_at THEN 'REVIEW_FRESH_COST_EVIDENCE'
        WHEN cfg.verified_at+interval '24 hours'<=clock.observed_at+interval '6 hours' THEN 'REFRESH_DUE_WITHIN_6_HOURS'
        ELSE 'FINANCE_EVIDENCE_CURRENT'
       END AS finance_review_state
FROM clock CROSS JOIN unresolved
LEFT JOIN public.alpha_ask_alpha_settings cfg ON cfg.id=1;
ROLLBACK;
