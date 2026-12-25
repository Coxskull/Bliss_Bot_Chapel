# Custom-quote schema: targeted production migration steps (issue #891)

This applies **only** `20261211060000_CustomQuotePersistence` (schema `commercial`) to the production Bliss database.
It is **not** run automatically. Executing it is an owner/ChatGPT decision taken after review.

## Steps

The runner applies the reviewed commercial steps **one per invocation, in order**, and rolls back only the **last** applied step:

1. `20261211060000_CustomQuotePersistence` (stage 2). **Applied in production on 2026-12-11** (owner receipt `CUSTOM_QUOTE_SCHEMA_MIGRATION=PASS`, ~06:46Z).
2. `20261211120000_CustomQuotePayments` (stage 5): append-only payment instructions, provider bindings and attempt lifecycle, plus the scoped `check_settlement`. **Applied in production on 2026-12-22** (guarded run 1, `CUSTOM_QUOTE_SCHEMA_MIGRATION=PASS`, ~08:36Z; AGM #575 comments `7943716472` preflight and `7943634406`).
3. `20261212030000_CustomQuoteProduction` (stage 7): production lifecycle tables and triggers. **Applied in production on 2026-12-22** (guarded run 2, `PASS`, ~08:37Z; AGM #575 `7943664994`). A third guarded run (~08:47Z, `7943985231`) reported `ALREADY_PRESENT_VERIFIED`, matching the pinned `CustomQuotePaymentsV1.catalog.txt` and `CustomQuoteProductionV1.catalog.txt` catalogs.

**No custom-quote step remains pending.** Running the command again reports `CUSTOM_QUOTE_SCHEMA=ALREADY_PRESENT_VERIFIED` and changes nothing. `20261205010000_CreatorIndustryEvidence` stays pending and is not part of this path. Rollback applies only to the last step (stage 7) and refuses once any evidence exists.

Each step is verified by its own objects, by name and by definition. A step can only be applied after the previous one is verified installed. Applying a step never changes another, and the unrelated `CreatorIndustryEvidence` always stays pending.

## Why a dedicated runner

On 2026-12-08 production still had `20261205010000_CreatorIndustryEvidence` pending. The read-only catalog inventory
confirms this: neither `CreatorIndustryEvidence_one_active` nor `ContentItems_Id_CreatorId` exists. Plain `--migrate`,
and EF `MigrateAsync(target)`, would apply that unrelated migration too.

`CustomQuoteIncrementalMigration` instead runs the reviewed SQL and inserts its single history row in **one
transaction**, without the EF migrator. CreatorIndustryEvidence stays pending and untouched.

Note: `--creator-industry-incremental` requires its migration to be the last known one. Since #896 it is not, so that
runner now refuses on main. Applying CreatorIndustryEvidence needs its own reviewed change.

## Preconditions (all checked by the runner)

- Production environment, with the populated catalog (public tables ≥ 90) verified over VerifyFull TLS.
- `BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST` and `BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME` (`bliss`) match the
  connection.
- `BLISS_CUSTOM_QUOTE_RECOVERY_MANIFEST_SHA256` is the 64-hex digest of a logical backup taken just before the run.
  The production database has no point-in-time recovery or backup schedule, so this receipt is mandatory.
- The pending set is exactly `{CustomQuotePersistence}` or `{CreatorIndustryEvidence, CustomQuotePersistence}`, and
  every applied ID is known to the build.
- The catalog matches the history. Without the history row, there must be no `commercial` schema. With it, the
  reviewed objects must be present **by definition, not only by name**:
  - 3 tables, 1 view and 5 functions;
  - exactly the 9 named triggers, all enabled;
  - the 3 settlement indexes, each unique and valid, on `custom_quote_receipt_outcomes`, with the reviewed key
    columns (`offer_id`; `provider, provider_payment_reference`; `provider, receipt_id`) and the predicate
    `outcome = 'MATCHED'`.
- After a rollback, the history row and **every owned object** must be gone. A schema kept because it holds an
  unrelated object is allowed; a later apply then refuses, because `CREATE SCHEMA` requires exclusive ownership.

## Recovery receipt (existing authorized backup path; no new infrastructure or spending)

1. The owner runs the existing `scripts/task3b-owner-start-backup.ps1` flow. It produces a GPG-encrypted backup kept
   off the host, verifies its checksum off the host, runs an isolated PostgreSQL 18 restore (Docker `--network none`,
   or WSL2 on a Unix socket with a temporary database) and writes `bliss-pg18-*.recovery-evidence.json` next to the
   archive.
2. The owner runs `scripts/custom-quote-guarded-incremental.ps1 -ReceiptPath <that file>`. It checks the receipt in
   the same way as the reviewed Gemini path; `custom-quote-guarded-migration-contract.test.mjs` pins that the
   validation is the same. The checks are: schema, project, environment and service identity, PostgreSQL 18, at least
   90 tables, off-host custody, isolated restore with an equal table count, the archive SHA-256, captured within the
   last six hours and after the first real advertiser, and the owner's typed attestation. Only then does it run the
   single remote command below over Railway SSH, with the receipt's SHA-256 as
   `BLISS_CUSTOM_QUOTE_RECOVERY_MANIFEST_SHA256`. Only allowlisted receipt lines are printed.

## Run (one-shot, prints one non-secret line, never starts HTTP)

```
bliss-railway-entrypoint --migrate --custom-quote-incremental
```

**Transaction.** One READ COMMITTED transaction takes `SHARE ROW EXCLUSIVE` on `__EFMigrationsHistory`, which is
self-conflicting, so no second runner or EF migrator can interleave. Inside it, the runner reads and classifies the
history, checks the catalog, applies the change, and verifies every postcondition **before COMMIT**. Any failure rolls
everything back. After COMMIT, a read-back on a new connection confirms the result.

| Receipt | Meaning |
| --- | --- |
| `CUSTOM_QUOTE_SCHEMA=PASS` | Applied. The postconditions are verified: history row present, pending set is the precondition set minus this ID, objects present and empty, public table count unchanged. |
| `CUSTOM_QUOTE_SCHEMA=ALREADY_PRESENT_VERIFIED` | Already applied and verified. Nothing changed. |
| `CUSTOM_QUOTE_SCHEMA=COMMITTED_READBACK_UNAVAILABLE` | Exit code 3. Verified before COMMIT and committed; only the post-commit read-back failed, for example because the connection was lost. This is **not** a refusal. Re-run the same command: it reports `ALREADY_PRESENT_VERIFIED`. |
| `CUSTOM_QUOTE_SCHEMA=REFUSED_OR_NOT_VERIFIED` | Exit code 2. A precondition failed or the transaction rolled back. Nothing was committed. |

## Rollback (only while no evidence exists)

```
dotnet Bliss.Api.dll --migrate --custom-quote-incremental-rollback
```

This runs the reviewed scoped `DownSql` and deletes the single history row, in the same kind of locked, verified
transaction. `DownSql` first takes **ACCESS EXCLUSIVE** locks on all three evidence tables and holds them to the end of
the transaction, so no evidence can be committed between its emptiness check and the drops. A concurrent uncommitted
insert makes rollback wait; it then sees the row and refuses. `lock_timeout` is 5 seconds. `DownSql` refuses
while any offer, acceptance or receipt observation exists, so nothing is dropped then. It drops only the migration's
own objects, without CASCADE. The receipts are `CUSTOM_QUOTE_SCHEMA_ROLLBACK=PASS`, `=ALREADY_ABSENT_VERIFIED` and
`=REFUSED_OR_NOT_VERIFIED`.

## Grants

The objects are created by the service's own `DefaultConnection` role, so the service needs no extra grant. If the
service ever runs under a separate role, a reviewed grant is needed: `USAGE` on schema `commercial`, `SELECT, INSERT` on
the three tables and `SELECT` on the view. Never grant `UPDATE`, `DELETE` or `TRUNCATE`; the triggers refuse those
anyway.

## Tested

`Bliss.Tests/Persistence/CustomQuoteIncrementalMigrationPostgresTests.cs` uses a throwaway production-shaped
database. It checks that only this ID is applied while CreatorIndustryEvidence stays pending with no table, the
idempotent re-run, rollback, refusal of a pre-existing schema without a history row, and that rollback is refused
while evidence exists. `Bliss.Tests/Api/CustomQuoteIncrementalMigrationTests.cs` covers the exact invocation and every
history class.
