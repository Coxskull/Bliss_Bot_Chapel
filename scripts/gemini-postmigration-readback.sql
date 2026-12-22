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

-- Exact migration-history parity with the deployed image. The list below must equal every
-- [Migration("...")] ID in Bliss.Infrastructure/Migrations (Task3B enforces this), so an empty
-- MISSING/EXTRA result means GetPendingMigrations() is empty: the catalog form of readiness.
WITH expected("MigrationId") AS (VALUES
  ('20260919013044_Phase1Foundation'),
  ('20260920063520_Phase2RuleDocument'),
  ('20260920073126_Phase3EvaluationAudit'),
  ('20260920102946_Phase4CreatorIngestion'),
  ('20260920123653_Phase5MatchFormation'),
  ('20260920130043_Phase6HumanReview'),
  ('20260920133028_Phase7CampaignPlacementBinding'),
  ('20260922052555_WeddingPlannerPhase1Foundation'),
  ('20260923045008_EconomicsPhase1Foundation'),
  ('20260923050745_EconomicsPhase2CreatorSnapshots'),
  ('20260923054446_EconomicsPhase3MarketProfiles'),
  ('20260923061423_EconomicsPhase4Recommendations'),
  ('20260923064840_EconomicsPhase5Quotes'),
  ('20260923084506_EconomicsPhase6Compensation'),
  ('20260923100111_EconomicsPhase7ResearchOrchestration'),
  ('20260923104329_EconomicsPhase8WeddingPlannerHandshake'),
  ('20260923115315_EconomicsPhase9HistoricalLearning'),
  ('20261003040239_ProspectMemory'),
  ('20261003094206_LaneTempo'),
  ('20261003112312_SubscriptionLedger'),
  ('20261003122527_ContactRouteAudit'),
  ('20261003124823_BatchMeasurement'),
  ('20261003130134_MarketplaceHandoff'),
  ('20261003131137_CreativeApproval'),
  ('20261003132032_LearningLedger'),
  ('20261003132954_RotationPeriod'),
  ('20261003135333_EconomicsPhaseAcceptance'),
  ('20261003140329_HostedAcceptanceReading'),
  ('20261003142942_CoverageWeek'),
  ('20261003144554_MarketplaceMetrics'),
  ('20261003150002_ClosedModels'),
  ('20261005121837_CreativeAcademy'),
  ('20261005140959_CreativeAcademyGeneration'),
  ('20261006230606_BlueprintCatalog'),
  ('20261007010403_CreativeAcceptanceVoyage'),
  ('20261007013446_CreativeGenerationProvenance'),
  ('20261008001745_MissionControlEvidence'),
  ('20261012032330_WeddingPlannerBrandDna'),
  ('20261012034137_AcademyProductionWorkspace'),
  ('20261012040219_ControlledAiWorkers'),
  ('20261012071804_CreativeCampaignHandoff'),
  ('20261012075444_CampaignMeasurementLineage'),
  ('20261014000100_FinancialFoundation'),
  ('20261014000200_FinancialDispatch'),
  ('20261014000300_FinancialMockCallbacks'),
  ('20261014000400_FinancialMockReconciliation'),
  ('20261014000500_FinancialMockReview'),
  ('20261014090129_CampaignAuthorityLineage'),
  ('20261107090000_SecureAdvertiserRegistration'),
  ('20261107100000_SecureCreatorRegistration'),
  ('20261115110000_AdvertiserPrivacyRequestIntake'),
  ('20261120161000_AdvertiserPrivacyCaseDisposition'),
  ('20261203120000_InternalGeminiAdvisoryReceipts'),
  ('20261203180000_GeminiEngineeringEvidence'),
  ('20261204120000_GeminiFailureCode'),
  ('20261204130000_InternalGeminiAdvisoryReconciliations'),
  ('20261204170000_GeminiMcpConsumedCodes'),
  ('20261205010000_CreatorIndustryEvidence'),
  ('20261211060000_CustomQuotePersistence'),
  ('20261211120000_CustomQuotePayments'),
  ('20261212030000_CustomQuoteProduction'))
SELECT 'MIGRATION_HISTORY_PARITY' AS item,
       'expected=' || (SELECT count(*) FROM expected)
       || ' applied=' || (SELECT count(*) FROM "__EFMigrationsHistory")
       || ' missing=' || coalesce((SELECT string_agg(e."MigrationId", ',' ORDER BY e."MigrationId") FROM expected e
                                   WHERE NOT EXISTS (SELECT 1 FROM "__EFMigrationsHistory" h WHERE h."MigrationId" = e."MigrationId")), 'none')
       || ' extra=' || coalesce((SELECT string_agg(h."MigrationId", ',' ORDER BY h."MigrationId") FROM "__EFMigrationsHistory" h
                                 WHERE NOT EXISTS (SELECT 1 FROM expected e WHERE e."MigrationId" = h."MigrationId")), 'none') AS value;

SELECT 'PUBLIC_TABLES' AS item, count(*)::text AS value
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p');

SELECT 'FAILURE_CODE_COLUMN' AS item, format_type(a.atttypid, a.atttypmod) || CASE WHEN a.attnotnull THEN ' NOT NULL' ELSE ' NULL' END AS value
FROM pg_attribute a
WHERE a.attrelid = 'public."InternalGeminiAdvisoryReceipts"'::regclass AND a.attname = 'FailureCode' AND NOT a.attisdropped;

SELECT 'FAILURE_CODE_CONSTRAINT' AS item, pg_get_constraintdef(oid) AS value
FROM pg_constraint
WHERE conrelid = 'public."InternalGeminiAdvisoryReceipts"'::regclass AND conname = 'gemini_advisory_failure_code';

-- Same normalisation as GeminiIncrementalMigration.FailureCodeConstraintMatches (casts, parentheses and
-- whitespace removed), compared with the exact ordered 29-code list of GeminiSecondOpinionProvider.FailureCodes.
SELECT 'FAILURE_CODE_CONSTRAINT_MATCH' AS item,
       'exact=' || (norm = 'CHECK"FailureCode"ISNULLOR"Status"=''UNKNOWN''AND"FailureCode"=ANYARRAY[''GEMINI_CALL_INTERRUPTED'',''GEMINI_TIMEOUT'',''GEMINI_TRANSPORT_FAILURE'',''GEMINI_RESERVATION_REQUIRED'',''GEMINI_NOT_CONFIGURED'',''GEMINI_PROMPT_INVALID'',''GEMINI_RESPONSE_TOO_LARGE'',''GEMINI_MODEL_MISMATCH'',''GEMINI_INVALID_OUTPUT'',''GEMINI_INCOMPLETE_OUTPUT'',''GEMINI_NON_TEXT_OUTPUT'',''GEMINI_USAGE_INVALID'',''GEMINI_OVER_RESERVATION'',''GEMINI_RESPONSE_ID_INVALID'',''GEMINI_INVALID_RESPONSE'',''GEMINI_HTTP_400'',''GEMINI_HTTP_401'',''GEMINI_HTTP_403'',''GEMINI_HTTP_404'',''GEMINI_HTTP_408'',''GEMINI_HTTP_429'',''GEMINI_HTTP_500'',''GEMINI_HTTP_502'',''GEMINI_HTTP_503'',''GEMINI_HTTP_504'',''GEMINI_OUTPUT_TOKEN_LIMIT'',''GEMINI_OUTPUT_SAFETY_BLOCKED'',''GEMINI_PROVIDER_FAILURE'',''GEMINI_UNCLASSIFIED_FAILURE'']')::text
       || ' validated=' || convalidated::text || ' type=' || contype::text || ' md5=' || md5(norm) AS value
FROM (SELECT convalidated, contype,
             regexp_replace(regexp_replace(pg_get_constraintdef(oid), '::(character varying|text)(\[\])?', '', 'g'), '[\s()]', '', 'g') AS norm
      FROM pg_constraint
      WHERE conrelid = 'public."InternalGeminiAdvisoryReceipts"'::regclass AND conname = 'gemini_advisory_failure_code') c;

SELECT 'RECONCILIATION_TRIGGER' AS item, tgname || ' enabled=' || tgenabled::text || ' function=' || tgfoid::regproc::text || ' ' || pg_get_triggerdef(oid) AS value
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
