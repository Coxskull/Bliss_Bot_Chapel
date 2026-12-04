using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Infrastructure.Migrations;

// Append-only audit of operator-reviewed provider billing for an internal
// advisory receipt. Sequence 1 is the first reconciliation; a later provider
// adjustment is a new row. The receipt's reservation and status are not changed.
[DbContext(typeof(BlissDbContext))]
[Migration("20261204130000_InternalGeminiAdvisoryReconciliations")]
public sealed class InternalGeminiAdvisoryReconciliations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "InternalGeminiAdvisoryReconciliations" (
            "ReceiptId" uuid NOT NULL REFERENCES "InternalGeminiAdvisoryReceipts" ("Id"),
            "Sequence" integer NOT NULL CHECK ("Sequence" >= 1),
            "Outcome" varchar(32) NOT NULL CHECK ("Outcome" IN ('EXTERNAL_RECONCILED','OVER_RESERVATION')),
            "PreviousActualUsd" numeric(18,6) CHECK ("PreviousActualUsd" >= 0),
            "ActualUsd" numeric(18,6) NOT NULL CHECK ("ActualUsd" >= 0),
            "ReservedUsd" numeric(18,6) NOT NULL,
            "EvidenceSha256" varchar(64) NOT NULL CHECK ("EvidenceSha256" ~ '^[0-9a-f]{64}$'),
            "Detail" varchar(2000) NOT NULL,
            "DetailSha256" varchar(64) NOT NULL CHECK ("DetailSha256" ~ '^[0-9a-f]{64}$'),
            "ActorHash" varchar(64) NOT NULL,
            "CreatedAt" timestamptz NOT NULL,
            PRIMARY KEY ("ReceiptId", "Sequence"),
            CHECK (("Sequence" = 1) = ("PreviousActualUsd" IS NULL)),
            CHECK ("PreviousActualUsd" IS NULL OR "PreviousActualUsd" <> "ActualUsd"),
            CHECK (("Outcome" = 'OVER_RESERVATION') = ("ActualUsd" > "ReservedUsd"))
        );
        CREATE FUNCTION prevent_gemini_advisory_reconciliation_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'gemini advisory reconciliations are append-only'; END; $$;
        CREATE TRIGGER gemini_advisory_reconciliations_immutable BEFORE UPDATE OR DELETE
            ON "InternalGeminiAdvisoryReconciliations" FOR EACH ROW
            EXECUTE FUNCTION prevent_gemini_advisory_reconciliation_mutation();
        CREATE TRIGGER gemini_advisory_reconciliations_no_truncate BEFORE TRUNCATE
            ON "InternalGeminiAdvisoryReconciliations" FOR EACH STATEMENT
            EXECUTE FUNCTION prevent_gemini_advisory_reconciliation_mutation();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE "InternalGeminiAdvisoryReconciliations" IN ACCESS EXCLUSIVE MODE;
        DO 'BEGIN
            IF EXISTS (SELECT 1 FROM "InternalGeminiAdvisoryReconciliations") THEN
                RAISE EXCEPTION ''Internal advisory reconciliation evidence cannot be dropped automatically.'';
            END IF;
        END';
        DROP TABLE "InternalGeminiAdvisoryReconciliations";
        DROP FUNCTION prevent_gemini_advisory_reconciliation_mutation();
        """);
}
