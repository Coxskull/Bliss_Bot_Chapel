# Ask Alpha — private finance readiness

Run `psql -X -v ON_ERROR_STOP=1 -f scripts/task20-finance-readiness.sql` only against the independently verified existing Ask Alpha production database, using the authorized finance administrator's connection in private custody. Never publish credentials, customer turns or raw finance evidence. The query uses a read-only transaction and outputs only aggregate unresolved counts and the existing meter timestamps and amount.

- FINANCE_EVIDENCE_CURRENT: evidence freshness only; not proof of model availability or permission to spend.
- REFRESH_DUE_WITHIN_6_HOURS / REVIEW_FRESH_COST_EVIDENCE: obtain fresh provider project costs, preserve the existing conservative amount and apply the reviewed same-month reconciliation script only after checking the exact evidence.
- REVIEW_MONTH_ROLLOVER: obtain prior-month final and new-month evidence, then use the existing reviewed rollover script. Never reset the amount without both documents.
- REVIEW_UNRESOLVED_USAGE: reconcile the outstanding reservations/unknown states before any meter update.
- SETTINGS_MISSING / DISABLED: do not create or enable settings via this preflight.

No paid inference, automatic meter update, reset, scheduler, public API or new infrastructure is introduced. Costs API requires separately authorized finance credentials; an ordinary model key is not a replacement. This preflight does not validate every runtime budget or permission control.
