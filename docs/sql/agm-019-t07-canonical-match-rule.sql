-- AGM-019 Task 7: establish the single canonical match rule in Bliss production.
--
-- Target: the Bliss production business database, i.e. the Railway Postgres service of project bliss-bot
-- (service 6aa78407-1632-48c9-8ea4-0289a7d36a5b, postgres.railway.internal, the database the deployed app
-- connects to). NOT any Supabase project: giujjtscdvtpyjpnceag is Bliss's OIDC provider (hosted pre-deploy
-- OIDC check), and the legacy fixture readback with 2 seeded rules and no AuthorityStatus columns came from
-- Supabase project bkutbglzivfdnoerigyb (docs/sql/bliss-supabase-* snapshot). Neither is a target.
--
-- Execute with psql -v ON_ERROR_STOP=1 (or an equivalent that stops at the first error), with LF line endings:
-- the assertion compares md5("DocumentJson") with the canonical digest, so a CRLF conversion aborts (safely).
--
-- Production had no RuleVersions rows, so every automatic reconsideration pass stopped fail-closed
-- ("Exactly one active match rule version is required"). This inserts Phase 2 Explicit Rules v2.0.0 with
-- the exact canonical document (Phase2DataSeeder.RuleDocumentJson; CI asserts it equal up to line endings and parses it). There is no
-- Phase 1 row in production, so nothing is deactivated, and no match, evaluation, review or commercial row is
-- touched: this file contains one guarded INSERT and read-only checks, no UPDATE or DELETE.
--
-- Idempotent: re-running is a no-op. Fail-closed: the assertion requires exactly one active rule, and that it is
-- ...6662 / 2.0.0 / 'Phase 2 Explicit Rules' with md5(DocumentJson) = 7348b807ae7dcfe388b9a065e1e848f9. If any
-- other rule is active, or ...6662 already exists with a different document or inactive, the INSERT is skipped
-- and the assertion aborts the whole transaction (nothing changes); resolve that by an explicit decision first.
-- Rollback (owner decision only): DELETE FROM "RuleVersions" WHERE "Id" = '66666666-6666-6666-6666-666666666662'
--   AND NOT EXISTS (SELECT 1 FROM "BlissMatches" WHERE "RuleVersionId" = '66666666-6666-6666-6666-666666666662');
-- Read-only preflight (same session, before BEGIN). Expected in production on 2026-12-06: RuleVersions 0,
-- BlissMatches 0, MatchEvaluationRuns 0, MatchReviewDecisions 0, MatchFormationRuns 0; record the migration count
-- and newest MigrationId (not changed by this file).
SELECT (SELECT count(*) FROM "RuleVersions") AS rule_versions,
       (SELECT count(*) FROM "RuleVersions" WHERE "IsActive") AS active_rules,
       (SELECT count(*) FROM "BlissMatches") AS matches,
       (SELECT count(*) FROM "MatchEvaluationRuns") AS evaluations,
       (SELECT count(*) FROM "MatchReviewDecisions") AS reviews,
       (SELECT count(*) FROM "MatchFormationRuns") AS formations,
       (SELECT count(*) FROM "__EFMigrationsHistory") AS migrations,
       (SELECT max("MigrationId") FROM "__EFMigrationsHistory") AS newest_migration;

BEGIN;

INSERT INTO "RuleVersions" ("Id", "Version", "Name", "Description", "IsActive", "CreatedAt", "DocumentJson")
SELECT '66666666-6666-6666-6666-666666666662', '2.0.0', 'Phase 2 Explicit Rules',
       'Canonical deterministic match rule (AGM-019 Task 7).', true, now(),
       $rule${
  "minAudienceSize": 10000,
  "requireOpportunityMarketCountry": true,
  "requireLanguageOverlap": true,
  "prohibitedCategories": [ "Alcohol" ],
  "weights": {
    "geography": 0.4,
    "audienceSize": 0.3,
    "language": 0.3
  }
}$rule$
WHERE NOT EXISTS (SELECT 1 FROM "RuleVersions" WHERE "IsActive")
ON CONFLICT ("Id") DO NOTHING;

DO $check$
BEGIN
    IF (SELECT count(*) FROM "RuleVersions" WHERE "IsActive") <> 1
       OR NOT EXISTS (SELECT 1 FROM "RuleVersions" WHERE "IsActive" AND "Id" = '66666666-6666-6666-6666-666666666662'
                      AND "Version" = '2.0.0' AND "Name" = 'Phase 2 Explicit Rules'
                      AND md5("DocumentJson") = '7348b807ae7dcfe388b9a065e1e848f9') THEN
        RAISE EXCEPTION 'AGM019_T07_CANONICAL_RULE_NOT_ESTABLISHED: expected exactly one active rule, Phase 2 Explicit Rules v2.0.0 with the canonical document';
    END IF;
END
$check$;

COMMIT;

-- Read-only readback (run after COMMIT): exactly one row, Id ...6662, Version 2.0.0,
-- document_md5 7348b807ae7dcfe388b9a065e1e848f9. Zero rows means the transaction rolled back: not applied.
SELECT "Id", "Version", "Name", "IsActive", md5("DocumentJson") AS document_md5 FROM "RuleVersions" WHERE "IsActive";
