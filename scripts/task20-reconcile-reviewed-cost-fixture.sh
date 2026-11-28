#!/usr/bin/env bash
# Disposable local PostgreSQL fixture only; never accept a caller-supplied host.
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
 (1,true,date_trunc('month',clock_timestamp() AT TIME ZONE 'UTC')::date,0.03,clock_timestamp()-interval '2 hours',clock_timestamp());
SQL
month=$(psql -XAtc "SELECT metered_month FROM public.alpha_ask_alpha_settings WHERE id=1")
previous=$(psql -XAtc "SELECT verified_at FROM public.alpha_ask_alpha_settings WHERE id=1")
fresh=$(psql -XAtc "SELECT clock_timestamp()")
apply_meter(){
 psql -X -v ON_ERROR_STOP=1 -v "approved_month=$1" -v "expected_verified_at=$2" -v "evidence_at=$3" -v "conservative_usd=$4" -v "confirm=$5" -f scripts/task20-reconcile-reviewed-cost.sql
}
refuse(){
 local marker=$1; shift
 if apply_meter "$@" >/tmp/task20-fixture-error.log 2>&1; then
  echo "Unexpected successful reconciliation"; exit 1
 fi
 grep -F "$marker" /tmp/task20-fixture-error.log
 test "$(psql -XAtc 'SELECT externally_billed_usd FROM public.alpha_ask_alpha_settings WHERE id=1')" = '0.030000'
}
confirmed=VERIFIED_MANUAL_FINANCE_EVIDENCE
refuse MANUAL_FINANCE_ADMIN_REQUIRED "$month" "$previous" "$fresh" 0.04 NO
refuse METER_STATE_CHANGED_OR_MONTH_ROLLOVER_REQUIRED "$month" "$fresh" "$fresh" 0.04 "$confirmed"
refuse INVALID_FINANCE_AMOUNT "$month" "$previous" "$fresh" -0.01 "$confirmed"
refuse FRESH_REVIEWED_EVIDENCE_REQUIRED "$month" "$previous" "$previous" 0.04 "$confirmed"
refuse NO_SAME_MONTH_METER_REDUCTION "$month" "$previous" "$fresh" 0.01 "$confirmed"
for state in RESERVED UNKNOWN; do
 psql -X -v ON_ERROR_STOP=1 -c "INSERT INTO public.alpha_ask_alpha_turns VALUES ('$state')"
 refuse UNRESOLVED_USAGE_REQUIRES_REVIEW "$month" "$previous" "$fresh" 0.04 "$confirmed"
 psql -X -v ON_ERROR_STOP=1 -c 'TRUNCATE public.alpha_ask_alpha_turns'
done
apply_meter "$month" "$previous" "$fresh" 0.04 "$confirmed"
test "$(psql -XAtc 'SELECT externally_billed_usd FROM public.alpha_ask_alpha_settings WHERE id=1')" = '0.040000'
test "$(psql -XAtc 'SELECT verified_at FROM public.alpha_ask_alpha_settings WHERE id=1')" = "$fresh"
test "$(psql -XAtc 'SELECT enabled FROM public.alpha_ask_alpha_settings WHERE id=1')" = 't'
echo TASK20_ISOLATED_FINANCE_RECONCILIATION_PASS
