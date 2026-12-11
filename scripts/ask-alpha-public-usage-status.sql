-- Read-only signals for the existing operations monitor, not spending authority.
-- Supply the independently observed provider project budget; never change it here.
\set ON_ERROR_STOP on
select row_to_json(report) from (
 select s.*,s.unknown_receipts>0 as reconciliation_alert,
 not s.external_evidence_current as evidence_alert,
 s.stale_in_flight_receipts>0 as stale_in_flight_alert,
 (s.month_conservative_usd>=:'provider_budget_usd'::numeric
 or (s.external_evidence_current and s.externally_billed_usd>=:'provider_budget_usd'::numeric)) as spend_alert,
 false as application_spend_cutoff
 from public.alpha_ask_alpha_usage_status s
) report;
