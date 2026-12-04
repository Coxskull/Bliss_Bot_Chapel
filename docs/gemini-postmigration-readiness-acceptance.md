# Gemini schema: post-migration readiness acceptance

Production is preview-locked. Both preview gates (`RestrictedPreviewGate` and
`PublicAdvertiserRegistrationGate`) let only `/health/live` through. They answer `/health/ready`
with 503 before the health endpoint runs, so a 503 on `/health/ready` from outside the container
is the gate's answer and says nothing about the database. That is why the platform healthcheck in
`railway.json` is `/health/live` (the same value already live on the service). Database readiness
is accepted separately, by the step below, after every guarded schema change.

Nothing here changes deploy, registration, signup flags or the advertiser/global STOP controls.

## When

Run this once, right after the owner-run guarded migration
(`scripts/gemini-engineering-guarded-incremental.ps1`) prints
`GEMINI_ENGINEERING_SCHEMA_MIGRATION=PASS`. That line is also printed when the runner found
the schema `ALREADY_PRESENT_VERIFIED`, so it does not by itself prove what the catalog holds.
Do not rerun the migration to get this evidence.

## How

From the owner's machine, with the Railway CLI linked to the Bliss project:

```
railway connect Postgres
\i scripts/gemini-postmigration-readback.sql
```

The script opens a `READ ONLY` transaction, sets a 15 s statement timeout, and ends with `ROLLBACK`.
It prints catalog facts and receipt status/timestamps only: no advice text, no actor hashes,
no credentials, no customer data. Paste its output to the bridge.

## Accept only if all hold

| Line | Required |
|---|---|
| `MIGRATION_HISTORY` | exactly two rows: `20261204120000_GeminiFailureCode` and `20261204130000_InternalGeminiAdvisoryReconciliations` |
| `LATEST_MIGRATION` | the last migration ID in the deployed image (today `20261204130000_InternalGeminiAdvisoryReconciliations`), so no migration is pending and `DatabaseReadinessHealthCheck` is Healthy |
| `PUBLIC_TABLES` | the pre-migration backup baseline plus one (103 → 104 for this rollout) |
| `FAILURE_CODE_COLUMN` | `character varying(48) NULL` |
| `FAILURE_CODE_CONSTRAINT` | passes `GeminiIncrementalMigration.FailureCodeConstraintMatches`: `FailureCode` null, or `Status = 'UNKNOWN'` and the code is one of the 29 codes in `GeminiSecondOpinionProvider.FailureCodes`, in that order |
| `RECONCILIATION_TRIGGER` | `gemini_advisory_reconciliations_immutable` and `gemini_advisory_reconciliations_no_truncate`, both `enabled=O` |
| `RECONCILIATION_ROWS` | `0` unless a reconciliation was deliberately recorded after the migration |
| `RECEIPT` | the same IDs, statuses, created and finished times as the pre-migration readback, and `failureCode=null` on every receipt that existed before the migration |

Any difference is a STOP: report it on the bridge and change nothing.
