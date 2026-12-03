using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Infrastructure.Migrations;

// This small internal expense receipt is deliberately not a customer
// ControlledAiRun and has no WeddingPlanner workspace foreign key.
// Access is parameterized SQL from the existing Bliss database context;
// no second database, service or credential is introduced.
[DbContext(typeof(BlissDbContext))]
[Migration("20261203120000_InternalGeminiAdvisoryReceipts")]
public sealed class InternalGeminiAdvisoryReceipts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "InternalGeminiAdvisoryReceipts" (
            "Id" uuid PRIMARY KEY,
            "Topic" varchar(64) NOT NULL CHECK ("Topic" IN ('STARTER_FULFILLMENT','MERCHANT_QUALIFICATION','CREATIVE_REVIEW')),
            "Model" varchar(128) NOT NULL,
            "ActorHash" varchar(64) NOT NULL,
            "ReservedUsd" numeric(18,6) NOT NULL CHECK ("ReservedUsd" = 0.01),
            "Status" varchar(32) NOT NULL CHECK ("Status" IN ('RESERVED','ANSWERED','UNKNOWN')),
            "ProviderResponseId" varchar(180),
            "InputTokens" integer CHECK ("InputTokens" >= 0),
            "OutputTokens" integer CHECK ("OutputTokens" >= 0),
            "MeteredEstimateUsd" numeric(18,6) CHECK ("MeteredEstimateUsd" >= 0),
            "ActualUsd" numeric(18,6) CHECK ("ActualUsd" >= 0),
            "Advice" varchar(8000),
            "CreatedAt" timestamptz NOT NULL,
            "FinishedAt" timestamptz,
            CHECK (("Status" = 'RESERVED' AND "FinishedAt" IS NULL)
                OR ("Status" <> 'RESERVED' AND "FinishedAt" IS NOT NULL)),
            CHECK ("Status" <> 'ANSWERED' OR ("ProviderResponseId" IS NOT NULL AND "InputTokens" IS NOT NULL
                AND "OutputTokens" IS NOT NULL AND "MeteredEstimateUsd" IS NOT NULL AND "Advice" IS NOT NULL))
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE "InternalGeminiAdvisoryReceipts" IN ACCESS EXCLUSIVE MODE;
        DO $
        BEGIN
            IF EXISTS (SELECT 1 FROM "InternalGeminiAdvisoryReceipts") THEN
                RAISE EXCEPTION 'Internal advisory accounting evidence cannot be dropped automatically.';
            END IF;
        END $;
        DROP TABLE "InternalGeminiAdvisoryReceipts";
        """);
}
