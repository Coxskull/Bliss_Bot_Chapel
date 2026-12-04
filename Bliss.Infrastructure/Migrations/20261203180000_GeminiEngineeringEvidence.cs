using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Infrastructure.Migrations;

[DbContext(typeof(BlissDbContext))]
[Migration("20261203180000_GeminiEngineeringEvidence")]
public sealed class GeminiEngineeringEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "InternalGeminiAdvisoryReceipts"
            ADD COLUMN "EvidenceSha256" varchar(64),
            DROP CONSTRAINT "InternalGeminiAdvisoryReceipts_Topic_check",
            ADD CONSTRAINT "gemini_advisory_topic_evidence" CHECK (
                ("Topic" IN ('STARTER_FULFILLMENT', 'MERCHANT_QUALIFICATION', 'CREATIVE_REVIEW') AND "EvidenceSha256" IS NULL)
                OR ("Topic" IN ('ENGINEERING_RECOMMENDATION', 'ENGINEERING_RESULT_REVIEW')
                    AND "EvidenceSha256" IS NOT NULL AND "EvidenceSha256" ~ '^[0-9a-f]{64}$')
            );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "InternalGeminiAdvisoryReceipts"
            ADD CONSTRAINT "InternalGeminiAdvisoryReceipts_Topic_check"
                CHECK ("Topic" IN ('STARTER_FULFILLMENT', 'MERCHANT_QUALIFICATION', 'CREATIVE_REVIEW')),
            DROP CONSTRAINT "gemini_advisory_topic_evidence",
            DROP COLUMN "EvidenceSha256";
        """);
}
