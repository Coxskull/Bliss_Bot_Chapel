-- AGM-019 Task 7: establish the single canonical match rule in Bliss production.
--
-- Target: the Bliss production business database, i.e. the Railway Postgres service of project bliss-bot
-- (postgres.railway.internal, the database ConnectionStrings__DefaultConnection points at). NOT the Supabase
-- project giujjtscdvtpyjpnceag: that is Bliss's OIDC provider, and its database holds only the legacy
-- docs/sql/bliss-supabase-* snapshot (no AuthorityStatus columns, seeded Phase 1/2 fixture rules).
--
-- Production had no RuleVersions rows, so every automatic reconsideration pass stopped fail-closed
-- ("Exactly one active match rule version is required"). This inserts Phase 2 Explicit Rules v2.0.0 with
-- the exact canonical document (Phase2DataSeeder.RuleDocumentJson; CI asserts it equal up to line endings and parses it). There is no
-- Phase 1 row in production, so nothing is deactivated, and no match, evaluation, review or commercial row is
-- touched: this file contains one guarded INSERT and read-only checks, no UPDATE or DELETE.
--
-- Idempotent: re-running is a no-op. Fail-closed: if any OTHER rule is already active, the INSERT is skipped
-- and the assertion aborts the whole transaction (nothing changes); resolve that by an explicit decision first.
-- Rollback (owner decision only): DELETE FROM "RuleVersions" WHERE "Id" = '66666666-6666-6666-6666-666666666662'
--   AND NOT EXISTS (SELECT 1 FROM "BlissMatches" WHERE "RuleVersionId" = '66666666-6666-6666-6666-666666666662');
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
                      AND "Version" = '2.0.0' AND "DocumentJson" IS NOT NULL) THEN
        RAISE EXCEPTION 'AGM019_T07_CANONICAL_RULE_NOT_ESTABLISHED: expected exactly one active rule, Phase 2 Explicit Rules v2.0.0';
    END IF;
END
$check$;

COMMIT;

-- Read-only readback (run after COMMIT): exactly one row, Id ...6662, Version 2.0.0.
SELECT "Id", "Version", "Name", "IsActive", md5("DocumentJson") AS document_md5 FROM "RuleVersions" WHERE "IsActive";
