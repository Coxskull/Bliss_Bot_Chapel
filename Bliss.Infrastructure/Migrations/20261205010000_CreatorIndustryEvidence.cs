using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Infrastructure.Migrations;

// Evidence-backed creator/content industry classification (#383 7428667308). Additive and optional:
// legacy creators stay unknown; nothing is backfilled. Rows are append-only; the only permitted change
// is a one-time revocation. OTHER is never a positive fit, so it is not a storable industry.
[DbContext(typeof(BlissDbContext))]
[Migration("20261205010000_CreatorIndustryEvidence")]
public sealed class CreatorIndustryEvidence : Migration
{
    // Public so the real-PostgreSQL regression applies exactly this SQL.
    public const string UpSql = """
        CREATE UNIQUE INDEX "ContentItems_Id_CreatorId" ON "ContentItems" ("Id", "CreatorId");
        CREATE TABLE "CreatorIndustryEvidence" (
            "Id" uuid PRIMARY KEY,
            "CreatorId" uuid NOT NULL REFERENCES "Creators" ("Id") ON DELETE RESTRICT,
            "ContentItemId" uuid NULL,
            "Industry" varchar(32) NOT NULL CHECK ("Industry" IN
                ('HOTEL','RESTAURANT_CAFE','BEAUTY_SPA','FITNESS','EDUCATION','AUTO','SOFTWARE','MALL','RETAIL')),
            "EvidenceReference" varchar(300) NOT NULL CHECK (length(btrim("EvidenceReference")) BETWEEN 1 AND 300),
            "EvidenceSha256" char(64) NOT NULL CHECK ("EvidenceSha256" ~ '^[0-9a-f]{64}$'),
            "ReviewerSubject" varchar(200) NOT NULL CHECK (length(btrim("ReviewerSubject")) > 0),
            "ReviewedAt" timestamptz NOT NULL,
            "RevokedAt" timestamptz NULL,
            "RevokedBy" varchar(200) NULL,
            "RevocationReason" varchar(300) NULL,
            -- A scoped content item must belong to the same creator (MATCH SIMPLE: creator-wide rows have NULL content).
            CONSTRAINT "CreatorIndustryEvidence_content_owner" FOREIGN KEY ("ContentItemId", "CreatorId")
                REFERENCES "ContentItems" ("Id", "CreatorId") ON DELETE RESTRICT,
            -- Explicit IS NOT NULL: a CHECK that evaluates to NULL would otherwise pass.
            CONSTRAINT "CreatorIndustryEvidence_revocation_complete" CHECK (
                ("RevokedAt" IS NULL AND "RevokedBy" IS NULL AND "RevocationReason" IS NULL)
                OR ("RevokedAt" IS NOT NULL AND "RevokedBy" IS NOT NULL AND "RevocationReason" IS NOT NULL
                    AND length(btrim("RevokedBy")) > 0 AND length(btrim("RevocationReason")) > 0 AND "RevokedAt" >= "ReviewedAt"))
        );
        CREATE UNIQUE INDEX "CreatorIndustryEvidence_one_active"
            ON "CreatorIndustryEvidence" ("CreatorId", "Industry") WHERE "RevokedAt" IS NULL;
        CREATE INDEX "CreatorIndustryEvidence_industry_active"
            ON "CreatorIndustryEvidence" ("Industry", "CreatorId") WHERE "RevokedAt" IS NULL;
        CREATE FUNCTION "CreatorIndustryEvidence_append_only"() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN
            IF TG_OP = ''DELETE'' THEN RAISE EXCEPTION ''Creator industry evidence is append-only.''; END IF;
            IF OLD."RevokedAt" IS NOT NULL OR NEW."Id" <> OLD."Id" OR NEW."CreatorId" <> OLD."CreatorId"
                OR NEW."ContentItemId" IS DISTINCT FROM OLD."ContentItemId" OR NEW."Industry" <> OLD."Industry"
                OR NEW."EvidenceReference" <> OLD."EvidenceReference" OR NEW."EvidenceSha256" <> OLD."EvidenceSha256"
                OR NEW."ReviewerSubject" <> OLD."ReviewerSubject" OR NEW."ReviewedAt" <> OLD."ReviewedAt"
                OR NEW."RevokedAt" IS NULL THEN
                RAISE EXCEPTION ''Only a one-time revocation may change creator industry evidence.'';
            END IF;
            RETURN NEW;
        END';
        CREATE TRIGGER "CreatorIndustryEvidence_append_only"
            BEFORE UPDATE OR DELETE ON "CreatorIndustryEvidence"
            FOR EACH ROW EXECUTE FUNCTION "CreatorIndustryEvidence_append_only"();
        REVOKE ALL ON TABLE "CreatorIndustryEvidence" FROM PUBLIC;
        """;

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(UpSql);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO 'BEGIN
            IF EXISTS (SELECT 1 FROM "CreatorIndustryEvidence") THEN
                RAISE EXCEPTION ''Recorded creator industry evidence cannot be dropped.'';
            END IF;
        END';
        DROP TABLE "CreatorIndustryEvidence";
        DROP FUNCTION "CreatorIndustryEvidence_append_only"();
        DROP INDEX "ContentItems_Id_CreatorId";
        """);
}
