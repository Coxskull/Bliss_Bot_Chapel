-- AGM-015 T02: one-off, idempotent provisioning of exactly ONE clearly internal Academy assessment workspace.
-- Owner-authorized operator execution only (see README.md). Source-reviewed; never run by CI against a hosted database.
-- Writes only the canonical rows the existing WeddingPlannerService.OpenPrimaryWorkspaceAsync would write for a staff open:
-- one Advertisers row (internal, no contact data), one primary ACTIVE WeddingPlannerWorkspaces row, and its WORKSPACE_OPENED
-- audit event. No Brand DNA, brief, candidate, review, account, credential, configuration, provider or payment change.
-- Re-running is a no-op that re-verifies; any conflicting pre-existing row aborts the whole transaction.
BEGIN;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '30s';
DO $provision$
DECLARE
    adv  constant uuid := 'a1fa0215-0002-4000-8000-00000000a001';
    ws   constant uuid := 'a1fa0215-0002-4000-8000-00000000b001';
    adv_name constant text := 'ALPHA INTERNAL - ACADEMY ASSESSMENT (NOT A CUSTOMER)';
    descr constant text := 'Alpha Global Media internal tenant for AGM-015 T02 Academy assessment of held artwork. Not a customer: never billed, contacted, registered or delivered to.';
    src  constant text := 'ALPHA_INTERNAL_ASSESSMENT';
    ikey constant text := 'agm-015-t02-internal-academy-assessment-v1';
    created int;
BEGIN
    IF to_regclass('public."Advertisers"') IS NULL OR to_regclass('public."WeddingPlannerWorkspaces"') IS NULL
       OR to_regclass('public."WeddingPlannerAuditEvents"') IS NULL THEN
        RAISE EXCEPTION 'T02_PROVISION_SCHEMA_MISSING';
    END IF;
    -- Conflicts: never adopt, rename or repurpose an existing (possibly customer) row.
    IF EXISTS (SELECT 1 FROM "Advertisers" WHERE "Id" = adv
               AND ("Name" <> adv_name OR "Website" IS NOT NULL OR "CountryCode" IS NOT NULL OR "Description" IS DISTINCT FROM descr)) THEN
        RAISE EXCEPTION 'T02_PROVISION_ADVERTISER_ID_CONFLICT';
    END IF;
    IF EXISTS (SELECT 1 FROM "Advertisers" WHERE "Name" = adv_name AND "Id" <> adv) THEN
        RAISE EXCEPTION 'T02_PROVISION_ADVERTISER_NAME_CONFLICT';
    END IF;
    IF EXISTS (SELECT 1 FROM "WeddingPlannerWorkspaces"
               WHERE ("Id" = ws AND ("AdvertiserId" <> adv OR "SourceSystem" <> src OR "IdempotencyKey" <> ikey))
                  OR ("SourceSystem" = src AND "IdempotencyKey" = ikey AND "Id" <> ws)
                  OR ("AdvertiserId" = adv AND "Id" <> ws)) THEN
        RAISE EXCEPTION 'T02_PROVISION_WORKSPACE_CONFLICT';
    END IF;

    INSERT INTO "Advertisers" ("Id", "Name", "Website", "CountryCode", "Description", "CreatedAt")
    VALUES (adv, adv_name, NULL, NULL, descr, now())
    ON CONFLICT ("Id") DO NOTHING;
    INSERT INTO "WeddingPlannerWorkspaces" ("Id", "AdvertiserId", "IsPrimary", "Status", "SourceSystem", "IdempotencyKey", "CreatedAt", "UpdatedAt")
    VALUES (ws, adv, true, 'ACTIVE', src, ikey, now(), now())
    ON CONFLICT ("Id") DO NOTHING;
    GET DIAGNOSTICS created = ROW_COUNT;
    IF created = 1 THEN
        INSERT INTO "WeddingPlannerAuditEvents" ("Id", "AdvertiserId", "WorkspaceId", "SessionId", "MessageId", "Action", "ActorType",
            "ActorLabel", "Outcome", "RequestId", "Detail", "OccurredAt")
        VALUES (gen_random_uuid(), adv, ws, NULL, NULL, 'WORKSPACE_OPENED', 'OPERATOR', 'OWNER_AUTHORIZED_T02_PROVISIONING', 'CREATED',
            NULL, 'Internal Academy assessment workspace provisioned (AGM-015 T02). Not a customer.', now());
    END IF;

    -- Postconditions.
    IF (SELECT count(*) FROM "WeddingPlannerWorkspaces" WHERE "Id" = ws AND "AdvertiserId" = adv AND "IsPrimary" AND "Status" = 'ACTIVE'
            AND "SourceSystem" = src AND "IdempotencyKey" = ikey) <> 1 THEN
        RAISE EXCEPTION 'T02_PROVISION_POSTCONDITION_WORKSPACE';
    END IF;
    IF (SELECT count(*) FROM "WeddingPlannerAuditEvents" WHERE "WorkspaceId" = ws AND "Action" = 'WORKSPACE_OPENED') <> 1 THEN
        RAISE EXCEPTION 'T02_PROVISION_POSTCONDITION_AUDIT';
    END IF;
    RAISE NOTICE 'T02_PROVISION_OK workspace=% created=%', ws, created = 1;
END
$provision$;
COMMIT;
