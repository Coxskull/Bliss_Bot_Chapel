using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Infrastructure.Migrations;

// Additive: persists the fixed failure category that a dispatch already computes and logs
// (StaffGeminiAdvisoryController / GeminiSecondOpinionProvider.SafeFailureCode), so GET /receipt can
// report why a permit ended UNKNOWN without a log read. Never free text; only on UNKNOWN receipts.
[DbContext(typeof(BlissDbContext))]
[Migration("20261204120000_GeminiFailureCode")]
public sealed class GeminiFailureCode : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "InternalGeminiAdvisoryReceipts"
            ADD COLUMN "FailureCode" varchar(48),
            ADD CONSTRAINT "gemini_advisory_failure_code" CHECK (
                "FailureCode" IS NULL OR ("Status" = 'UNKNOWN' AND "FailureCode" ~ '^GEMINI_[A-Z0-9_]{3,40}$')
            );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "InternalGeminiAdvisoryReceipts"
            DROP CONSTRAINT "gemini_advisory_failure_code",
            DROP COLUMN "FailureCode";
        """);
}
