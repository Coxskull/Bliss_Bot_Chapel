# Customer budget statements: owner-run guarded install (AGM-015 T02)

Merged #924 added the authenticated advertiser budget statements (`commercial.customer_budget_statements`) and the
one-shot installer mode `--migrate --customer-budget-statements`. Until the table exists, the advertiser budget
endpoint answers `503 BUDGET_STATEMENTS_UNAVAILABLE` and the Commercial Desk evaluates no budget (`NOT_EVALUATED`).

**This document authorizes nothing.** Running the install needs the owner's explicit authorization for this exact
operation and current recovery evidence. Agents and CI never run it.

## What the install does
- It creates one append-only table in the existing `commercial` schema: columns, a unique key on (subject,
  idempotency key), an index, and UPDATE/DELETE/TRUNCATE-blocking triggers. It runs in one transaction, under an
  advisory lock with a 5-second lock timeout, and verifies the table's shape before committing.
- It touches no other object and no existing row. It doesn't use the EF migrator, so `__EFMigrationsHistory` is
  unchanged.
- It is idempotent: a second run verifies the shape and prints `ALREADY_PRESENT_VERIFIED`.
- It refuses unless the target is the populated production database over TLS (VerifyFull), the expected
  `DB_HOST`/`DB_NAME` variables are set, and `BLISS_CUSTOMER_BUDGET_RECOVERY_MANIFEST_SHA256` is a 64-hex digest.

## Owner procedure (Windows PowerShell, Railway CLI logged in as the owner)
1. Produce current recovery evidence with the existing custody path, the same one the custom-quote install uses. That
   means an encrypted off-host archive plus an isolated restore (Docker `--network none`, or WSL2 PG18 over a Unix
   socket into a new disposable database that is then removed), captured within the last 6 hours. Name the receipt
   `bliss-pg18-<label>.recovery-evidence.json` and keep the archive next to it.
2. Run `powershell -File scripts\customer-budget-guarded-install.ps1 -ReceiptPath <receipt>`. The script validates the
   receipt and the archive digest, then asks you to type `BLISS-CUSTOMER-BUDGET-CURRENT-RECOVERY-VERIFIED`. It then
   runs only `--migrate --customer-budget-statements` on the running `bliss-bot` service, with the receipt's SHA-256
   as the recovery digest.
3. Expected success output: `CUSTOMER_BUDGET_STATEMENTS_INSTALL=PASS`, then lines confirming that EF migrations, quote
   issuance, payments, existing records, signup flags and Global STOP are unchanged. Raw SSH output is never printed.
   Failures print only fixed markers.

## Readback after the install
- Railway database index listing shows `customer_budget_statements_latest` and
  `customer_budget_statements_idempotency`.
- An authenticated advertiser `GET /api/advertisers/my-campaign-drafts/budget?opportunityId=<own opportunity>`
  returns `200 {"budget":null}` instead of `503`.
- No budget rows are created by the install. Customers create budgets themselves, scoped to their own opportunity.

Quote issuance stays disabled. Commission values come only from configuration.
