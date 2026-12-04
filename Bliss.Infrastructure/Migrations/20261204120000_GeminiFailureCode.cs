using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Infrastructure.Migrations;

// Additive: persists the fixed failure category that a dispatch already computes and logs
// (StaffGeminiAdvisoryController / GeminiSecondOpinionProvider.SafeFailureCode), so GET /receipt can
// report why a permit ended UNKNOWN without a log read. Only on UNKNOWN receipts and only the exact
// finite GeminiSecondOpinionProvider.FailureCodes list (kept equal by tests); never free text.
[DbContext(typeof(BlissDbContext))]
[Migration("20261204120000_GeminiFailureCode")]
public sealed class GeminiFailureCode : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "InternalGeminiAdvisoryReceipts"
            ADD COLUMN "FailureCode" varchar(48),
            ADD CONSTRAINT "gemini_advisory_failure_code" CHECK (
                "FailureCode" IS NULL OR ("Status" = 'UNKNOWN' AND "FailureCode" IN (
                    'GEMINI_CALL_INTERRUPTED', 'GEMINI_TIMEOUT', 'GEMINI_TRANSPORT_FAILURE',
                    'GEMINI_RESERVATION_REQUIRED', 'GEMINI_NOT_CONFIGURED', 'GEMINI_PROMPT_INVALID',
                    'GEMINI_RESPONSE_TOO_LARGE', 'GEMINI_MODEL_MISMATCH', 'GEMINI_INVALID_OUTPUT',
                    'GEMINI_INCOMPLETE_OUTPUT', 'GEMINI_NON_TEXT_OUTPUT', 'GEMINI_USAGE_INVALID',
                    'GEMINI_OVER_RESERVATION', 'GEMINI_RESPONSE_ID_INVALID', 'GEMINI_INVALID_RESPONSE',
                    'GEMINI_HTTP_400', 'GEMINI_HTTP_401', 'GEMINI_HTTP_403',
                    'GEMINI_HTTP_404', 'GEMINI_HTTP_408', 'GEMINI_HTTP_429',
                    'GEMINI_HTTP_500', 'GEMINI_HTTP_502', 'GEMINI_HTTP_503',
                    'GEMINI_HTTP_504', 'GEMINI_OUTPUT_TOKEN_LIMIT', 'GEMINI_OUTPUT_SAFETY_BLOCKED',
                    'GEMINI_PROVIDER_FAILURE', 'GEMINI_UNCLASSIFIED_FAILURE'))
            );
        """);

    // Stored categories are diagnostic evidence for UNKNOWN reservations: never dropped automatically.
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE "InternalGeminiAdvisoryReceipts" IN ACCESS EXCLUSIVE MODE;
        DO 'BEGIN
            IF EXISTS (SELECT 1 FROM "InternalGeminiAdvisoryReceipts" WHERE "FailureCode" IS NOT NULL) THEN
                RAISE EXCEPTION ''Gemini failure diagnostics cannot be dropped automatically.'';
            END IF;
        END';
        ALTER TABLE "InternalGeminiAdvisoryReceipts"
            DROP CONSTRAINT "gemini_advisory_failure_code",
            DROP COLUMN "FailureCode";
        """);
}
