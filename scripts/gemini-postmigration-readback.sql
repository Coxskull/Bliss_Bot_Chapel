-- Read-only post-migration catalog readback for the Gemini engineering schema (owner-run, no writes).
-- Runs inside a READ ONLY transaction that is always rolled back. Prints no customer data, no
-- credentials, no advice text and no actor hashes: only catalog facts and receipt status/timestamps.
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '15s';

SELECT 'MIGRATION_HISTORY' AS item, "MigrationId" AS value
FROM "__EFMigrationsHistory"
WHERE "MigrationId" IN ('20261204120000_GeminiFailureCode', '20261204130000_InternalGeminiAdvisoryReconciliations')
ORDER BY "MigrationId";

SELECT 'LATEST_MIGRATION' AS item, max("MigrationId") AS value FROM "__EFMigrationsHistory";

SELECT 'PUBLIC_TABLES' AS item, count(*)::text AS value
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p');

SELECT 'FAILURE_CODE_COLUMN' AS item, format_type(a.atttypid, a.atttypmod) || CASE WHEN a.attnotnull THEN ' NOT NULL' ELSE ' NULL' END AS value
FROM pg_attribute a
WHERE a.attrelid = 'public."InternalGeminiAdvisoryReceipts"'::regclass AND a.attname = 'FailureCode' AND NOT a.attisdropped;

SELECT 'FAILURE_CODE_CONSTRAINT' AS item, pg_get_constraintdef(oid) AS value
FROM pg_constraint
WHERE conrelid = 'public."InternalGeminiAdvisoryReceipts"'::regclass AND conname = 'gemini_advisory_failure_code';

SELECT 'RECONCILIATION_TRIGGER' AS item, tgname || ' enabled=' || tgenabled::text || ' ' || pg_get_triggerdef(oid) AS value
FROM pg_trigger
WHERE tgrelid = 'public."InternalGeminiAdvisoryReconciliations"'::regclass AND NOT tgisinternal
ORDER BY tgname;

SELECT 'RECONCILIATION_ROWS' AS item, count(*)::text AS value FROM public."InternalGeminiAdvisoryReconciliations";

SELECT 'RECEIPT' AS item,
       left("Id"::text, 8) || ' ' || "Status" || ' created=' || to_char("CreatedAt" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"')
       || ' finished=' || coalesce(to_char("FinishedAt" AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'), 'null')
       || ' failureCode=' || coalesce("FailureCode", 'null') AS value
FROM public."InternalGeminiAdvisoryReceipts"
ORDER BY "CreatedAt", "Id";

ROLLBACK;
