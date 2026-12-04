# Gemini schema: post-migration readiness acceptance

Production is preview-locked. Both preview gates (`RestrictedPreviewGate` and
`PublicAdvertiserRegistrationGate`) let only `/health/live` through. They answer `/health/ready`
with 503 before the health endpoint runs, so a 503 on `/health/ready` from outside the container
is the gate's answer and says nothing about the database. That is why the platform healthcheck in
`railway.json` is `/health/live` (the same value already live on the service). Database readiness
is accepted separately, by the step below, after every guarded schema change. This is catalog
acceptance: it proves from the catalog what `DatabaseReadinessHealthCheck` would report (no pending
migration). It is not a direct HTTP `/health/ready` result, which the preview gates make
unobservable from outside.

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
| `LATEST_MIGRATION` | the last migration ID in the deployed image (today `20261204130000_InternalGeminiAdvisoryReconciliations`) |
| `MIGRATION_HISTORY_PARITY` | `missing=none extra=none`, with `applied` equal to `expected` (56 today). The expected list is every `[Migration]` ID in source, kept equal by Task3B, so this is exact parity with the image: no pending migration |
| `PUBLIC_TABLES` | the pre-migration backup baseline plus one (103 → 104 for this rollout) |
| `FAILURE_CODE_COLUMN` | `character varying(48) NULL` |
| `FAILURE_CODE_CONSTRAINT` | the raw `pg_get_constraintdef` text, for the record |
| `FAILURE_CODE_CONSTRAINT_MATCH` | `exact=true validated=true type=c md5=91a46d0753af84b4ee8de9a2b7c0043d`. It uses the same normalisation as `GeminiIncrementalMigration.FailureCodeConstraintMatches`: `FailureCode` null, or `Status = 'UNKNOWN'` and one of the 29 codes of `GeminiSecondOpinionProvider.FailureCodes`, in that order. A reordered, shortened or extended list gives `exact=false` |
| `RECONCILIATION_TRIGGER` | `gemini_advisory_reconciliations_immutable` (BEFORE DELETE OR UPDATE, FOR EACH ROW) and `gemini_advisory_reconciliations_no_truncate` (BEFORE TRUNCATE), both `enabled=O`, each naming its guard function |
| `RECONCILIATION_ROWS` | `0` unless a reconciliation was deliberately recorded after the migration |
| `RECEIPT` | the same IDs, statuses, created and finished times as the pre-migration readback, and `failureCode=null` on every receipt that existed before the migration |

Any difference is a STOP: report it on the bridge and change nothing.
