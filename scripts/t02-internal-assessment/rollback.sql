-- AGM-015 T02: rollback of the provisioning ONLY while nothing else references it. The primary rollback is configuration:
-- unset ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID, which closes every internal route. Once any Brand DNA, brief, session or other
-- audit record exists, this script refuses (evidence is never deleted); leave the rows and unset the setting instead.
BEGIN;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '30s';
DO $rollback$
DECLARE
    adv constant uuid := 'a1fa0215-0002-4000-8000-00000000a001';
    ws  constant uuid := 'a1fa0215-0002-4000-8000-00000000b001';
BEGIN
    IF EXISTS (SELECT 1 FROM "WeddingPlannerAuditEvents" WHERE ("WorkspaceId" = ws OR "AdvertiserId" = adv)
               AND NOT ("Action" = 'WORKSPACE_OPENED' AND "ActorLabel" = 'OWNER_AUTHORIZED_T02_PROVISIONING'))
       OR EXISTS (SELECT 1 FROM "WeddingPlannerBrandDna" WHERE "WorkspaceId" = ws)
       OR EXISTS (SELECT 1 FROM "AcademyProductionBriefs" WHERE "WorkspaceId" = ws) THEN
        RAISE EXCEPTION 'T02_ROLLBACK_REFUSED_DEPENDENT_RECORDS: unset ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID instead';
    END IF;
    -- Any other referencing row fails the foreign keys and aborts the whole transaction.
    DELETE FROM "WeddingPlannerAuditEvents" WHERE "WorkspaceId" = ws AND "Action" = 'WORKSPACE_OPENED' AND "ActorLabel" = 'OWNER_AUTHORIZED_T02_PROVISIONING';
    DELETE FROM "WeddingPlannerWorkspaces" WHERE "Id" = ws AND "AdvertiserId" = adv;
    DELETE FROM "Advertisers" WHERE "Id" = adv AND "Name" = 'ALPHA INTERNAL - ACADEMY ASSESSMENT (NOT A CUSTOMER)';
    RAISE NOTICE 'T02_ROLLBACK_OK';
END
$rollback$;
COMMIT;
