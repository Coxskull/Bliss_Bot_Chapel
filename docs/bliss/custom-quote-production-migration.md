# Custom-quote schema: targeted production migration (issue #891)

This applies **only** `20261211060000_CustomQuotePersistence` (schema `commercial`) to the production Bliss database.
It is **not** run automatically. Executing it is an owner/ChatGPT decision taken after review.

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
- The catalog matches the history: without the history row there must be no `commercial` schema; with it, exactly
  the reviewed objects (3 tables, 1 view, 5 functions, 9 enabled triggers, 3 unique settlement indexes).

## Run (one-shot, prints one non-secret line, never starts HTTP)

```
dotnet Bliss.Api.dll --migrate --custom-quote-incremental
```

| Receipt | Meaning |
| --- | --- |
| `CUSTOM_QUOTE_SCHEMA=PASS` | Applied. The postconditions are verified: history row present, pending set is the precondition set minus this ID, objects present and empty, public table count unchanged. |
| `CUSTOM_QUOTE_SCHEMA=ALREADY_PRESENT_VERIFIED` | Already applied and verified. Nothing changed. |
| `CUSTOM_QUOTE_SCHEMA=REFUSED_OR_NOT_VERIFIED` | Exit code 2. Any precondition failed, or the transaction rolled back. |

## Rollback (only while no evidence exists)

```
dotnet Bliss.Api.dll --migrate --custom-quote-incremental-rollback
```

This runs the reviewed scoped `DownSql` and deletes the single history row, in one transaction. `DownSql` refuses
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
