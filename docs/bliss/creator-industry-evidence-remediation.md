# CreatorIndustryEvidence: pending-migration inventory and reviewed remediation plan

Status: **runner implemented (`CreatorIndustryReviewedMigration`), not run. Nothing here is applied.** The owner approves and runs every database step; Claude does not.

## Why readiness reports Unhealthy

`DatabaseReadinessHealthCheck` reports `Unhealthy` / "Application database migrations are pending." whenever
`GetPendingMigrationsAsync` is non-empty, even when connectivity and queries are fine. That is the intended behaviour, and
this change keeps it.

`docs/bliss/custom-quote-production-migration.md` records that production deliberately keeps
`20261205010000_CreatorIndustryEvidence` pending. That migration is the expected cause.

## Step 1: exact live inventory (read-only)

This branch adds the exact pending IDs to the staff runtime status:

- **`GET /api/runtime/status` → `pendingMigrations`.** It is shown in the Executive table as "Pending migrations".
  - The IDs are read by the existing readiness check from `__EFMigrationsHistory`, with no write.
  - They travel in the health result's `Data`. The public `/health/ready` writer serializes only status and description,
    so nothing new is exposed there. In production `/health/ready` is closed by the registration-only gate anyway.
- **Acceptance:** a staff session shows exactly `["20261205010000_CreatorIndustryEvidence"]`.
  - If it shows anything else, stop. The plan below assumes exactly that one ID.

## Step 2: data compatibility of `CreatorIndustryEvidence.UpSql`

| Object | Effect on existing data |
|---|---|
| `CREATE UNIQUE INDEX "ContentItems_Id_CreatorId" ON "ContentItems" ("Id","CreatorId")` | `"Id"` is already the primary key, so `(Id, CreatorId)` cannot contain duplicates and the index cannot fail on data. It takes a `SHARE` lock on `ContentItems` (blocks writes, not reads) for the build time of a small table. |
| `CREATE TABLE "CreatorIndustryEvidence"` with CHECKs, FK to `Creators` and composite FK to `ContentItems` | New, empty table. No backfill. Legacy creators stay "unknown". |
| Two partial indexes, append-only function and trigger | Only on the new table. |
| `REVOKE ALL … FROM PUBLIC` | Only on the new table. The application role owns it. |

No existing row is modified. The migration is additive and optional: nothing in the current production code requires the
table, and readiness is the only visible effect.

## Step 3: why the existing runner cannot be used

- `--migrate --creator-industry-incremental` (`CreatorIndustryIncrementalMigration`) requires its migration to be the
  **last known** one. Since #896 (CustomQuote stages) it is not, so the runner refuses on main.
- Plain `--migrate`, or EF `MigrateAsync(target)`, is not acceptable. It works on whatever happens to be pending and
  bypasses the reviewed catalog checks.

## Step 4: reviewed runner

Implemented as `Bliss.Api/Runtime/CreatorIndustryReviewedMigration.cs`. Commands:
- apply: `dotnet Bliss.Api.dll --migrate --creator-industry-reviewed`;
- rollback while empty: `dotnet Bliss.Api.dll --migrate --creator-industry-reviewed-rollback`.

Output is a single fixed line, `CREATOR_INDUSTRY_REVIEWED_SCHEMA[_ROLLBACK]=` followed by one of:
- `PASS`;
- `ALREADY_PRESENT_VERIFIED` (or `ALREADY_ABSENT_VERIFIED` for rollback);
- `COMMITTED_READBACK_UNAVAILABLE` (exit code 3);
- `REFUSED_OR_NOT_VERIFIED` (exit code 2).

The structure follows `CustomQuoteIncrementalMigration`:

Same structure as `CustomQuoteIncrementalMigration`:

1. **Preconditions** (all checked by the runner):
   - production environment;
   - VerifyFull TLS, and a populated catalog (public tables ≥ 90);
   - the expected DB host and name;
   - a fresh logical-backup digest in `BLISS_CREATOR_INDUSTRY_RECOVERY_MANIFEST_SHA256`;
   - the pending set is **exactly** `{20261205010000_CreatorIndustryEvidence}`, and every applied ID is known to the build;
   - the catalog check `VerifyAsync(installed: false)` passes, meaning none of the objects exist.
2. **One READ COMMITTED transaction:** lock `__EFMigrationsHistory`, execute `CreatorIndustryEvidence.UpSql`, insert the
   single history row (`EfProductVersion()`), commit.
3. **Postconditions:**
   - `VerifyAsync(installed: true)` passes: objects by name, constraints validated, trigger enabled;
   - the public table count is +1;
   - the pending set is empty, so readiness becomes Healthy.
4. **Rollback runner**, only while the table is empty:
   - one transaction runs `Down` (it raises if any evidence row exists), then deletes the single history row;
   - postcondition: `VerifyAsync(installed: false)`.
   - With recorded evidence, rollback is restore-from-backup only.
5. **Tests:** real PostgreSQL 16/18 in CI (existing "Initial migrations" jobs):
   - apply, verify, idempotent refusal on a second run;
   - rollback when empty, refusal when not empty;
   - refusal for any other pending set.

## Step 5: owner execution checklist (later)

1. Confirm the Step 1 inventory shows exactly the one ID.
2. Take a logical backup and record its SHA-256.
3. Merge the reviewed runner PR and deploy.
4. Run it once with explicit authorization.
5. Confirm `/api/runtime/status`: `databaseStatus` is `Healthy` and `pendingMigrations` is empty.
6. Keep the rollback receipt path documented. Do not delete evidence rows to roll back.
