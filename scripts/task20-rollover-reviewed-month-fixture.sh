#!/usr/bin/env bash
# Only the disposable localhost PostgreSQL service in the dedicated CI job.
set -euo pipefail
unset PGHOSTADDR PGSERVICE PGSERVICEFILE PGOPTIONS PGSSLROOTCERT
export PGHOST=127.0.0.1 PGPORT=5432 PGUSER=postgres PGDATABASE=postgres PGPASSWORD=fixture-only
psql -X -v ON_ERROR_STOP=1 <<'SQL'
CREATE TABLE public.alpha_ask_alpha_settings (
 id integer PRIMARY KEY, enabled boolean NOT NULL, metered_month date,
 externally_billed_usd numeric(12,6) NOT NULL, verified_at timestamptz, updated_at timestamptz NOT NULL
);
CREATE TABLE public.alpha_ask_alpha_turns (state text NOT NULL);
INSERT INTO public.alpha_ask_alpha_settings VALUES
 (1,true,(date_trunc('month',clock_timestamp() AT TIME ZONE 'UTC')-interval '1 month')::date,
  0.03,(date_trunc('month',clock_timestamp() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC')-interval '1 second',clock_timestamp());
SQL
prior=$(psql -XAtc "SELECT metered_month FROM public.alpha_ask_alpha_settings WHERE id=1")
expected=$(psql -XAtc "SELECT verified_at FROM public.alpha_ask_alpha_settings WHERE id=1")
target=$(psql -XAtc "SELECT date_trunc('month',clock_timestamp() AT TIME ZONE 'UTC')::date")
fresh=$(psql -XAtc "SELECT clock_timestamp()")
oldref=$(printf 'a%.0s' {1..64})
newref=$(printf 'b%.0s' {1..64})
confirmed=VERIFIED_MONTH_CLOSE_AND_NEW_MONTH
apply_rollover(){
 psql -X -v ON_ERROR_STOP=1 -v "previous_month=$1" -v "expected_verified_at=$2" -v "previous_final_usd=$3" -v "previous_evidence_ref=$4" -v "new_month=$5" -v "new_evidence_at=$6" -v "new_conservative_usd=$7" -v "new_evidence_ref=$8" -v "confirm=$9" -f scripts/task20-rollover-reviewed-month.sql
}
refuse(){
 local marker=$1; shift
 if apply_rollover "$@" >/tmp/task20-rollover-error.log 2>&1; then echo "Unexpected rollover success"; exit 1; fi
 grep -F "$marker" /tmp/task20-rollover-error.log
 test "$(psql -XAtc 'SELECT metered_month FROM public.alpha_ask_alpha_settings WHERE id=1')" = "$prior"
 test "$(psql -XAtc 'SELECT externally_billed_usd FROM public.alpha_ask_alpha_settings WHERE id=1')" = 0.030000
}
refuse MONTH_CLOSE_ADMIN_CONFIRMATION_REQUIRED "$prior" "$expected" 0.04 "$oldref" "$target" "$fresh" 0.01 "$newref" NO
refuse INVALID_MONTH_EVIDENCE "$prior" "$expected" 0.04 "$oldref" "$target" "$fresh" 0.01 "$oldref" "$confirmed"
refuse EXACT_ADJACENT_UTC_MONTHS_REQUIRED "$prior" "$expected" 0.04 "$oldref" "$prior" "$fresh" 0.01 "$newref" "$confirmed"
refuse FRESH_NEW_MONTH_EVIDENCE_REQUIRED "$prior" "$expected" 0.04 "$oldref" "$target" "$expected" 0.01 "$newref" "$confirmed"
refuse CONSERVATIVE_COST_EVIDENCE_REQUIRED "$prior" "$expected" 0.01 "$oldref" "$target" "$fresh" 0.01 "$newref" "$confirmed"
refuse CONSERVATIVE_COST_EVIDENCE_REQUIRED "$prior" "$expected" 0.04 "$oldref" "$target" "$fresh" 0 "$newref" "$confirmed"
for state in RESERVED UNKNOWN; do
 psql -X -v ON_ERROR_STOP=1 -c "INSERT INTO public.alpha_ask_alpha_turns VALUES ('$state')"
 refuse UNRESOLVED_USAGE_REQUIRES_REVIEW "$prior" "$expected" 0.04 "$oldref" "$target" "$fresh" 0.01 "$newref" "$confirmed"
 psql -X -v ON_ERROR_STOP=1 -c 'TRUNCATE public.alpha_ask_alpha_turns'
done
psql -X -v ON_ERROR_STOP=1 -c "INSERT INTO public.alpha_ask_alpha_turns VALUES ('SETTLED')"
apply_rollover "$prior" "$expected" 0.04 "$oldref" "$target" "$fresh" 0.01 "$newref" "$confirmed"
test "$(psql -XAtc 'SELECT metered_month FROM public.alpha_ask_alpha_settings WHERE id=1')" = "$target"
test "$(psql -XAtc 'SELECT externally_billed_usd FROM public.alpha_ask_alpha_settings WHERE id=1')" = 0.010000
test "$(psql -XAtc 'SELECT verified_at FROM public.alpha_ask_alpha_settings WHERE id=1')" = "$fresh"
test "$(psql -XAtc 'SELECT count(*) FROM public.alpha_ask_alpha_turns WHERE state=$$SETTLED$$')" = 1
echo TASK20_ISOLATED_MONTH_ROLLOVER_PASS
