-- AGM-015 T02: read-only verification of the internal assessment workspace. Returns identifiers and statuses only.
SELECT w."Id" AS workspace_id, w."Status" AS workspace_status, w."IsPrimary" AS is_primary, w."SourceSystem" AS source_system,
       a."Id" AS advertiser_id, a."Name" = 'ALPHA INTERNAL - ACADEMY ASSESSMENT (NOT A CUSTOMER)' AS internal_name,
       (a."Website" IS NULL AND a."CountryCode" IS NULL) AS no_contact_data,
       (SELECT count(*) FROM "WeddingPlannerAuditEvents" e WHERE e."WorkspaceId" = w."Id" AND e."Action" = 'WORKSPACE_OPENED') AS opened_events,
       (SELECT d."Status" FROM "WeddingPlannerBrandDna" d WHERE d."WorkspaceId" = w."Id" ORDER BY d."Version" DESC LIMIT 1) AS latest_brand_dna_status,
       (SELECT count(*) FROM "AcademyProductionBriefs" b WHERE b."WorkspaceId" = w."Id") AS briefs
FROM "WeddingPlannerWorkspaces" w JOIN "Advertisers" a ON a."Id" = w."AdvertiserId"
WHERE w."Id" = 'a1fa0215-0002-4000-8000-00000000b001';
