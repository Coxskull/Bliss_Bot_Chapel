using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Infrastructure.Migrations;

// Only a SHA-256 digest of a consumed code is stored. No raw codes or tokens.
[DbContext(typeof(BlissDbContext))]
[Migration("20261204170000_GeminiMcpConsumedCodes")]
public sealed class GeminiMcpConsumedCodes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "GeminiMcpConsumedCodes" (
            "Digest" varchar(64) PRIMARY KEY,
            "ConsumedAt" timestamptz NOT NULL
        );
        REVOKE ALL ON TABLE "GeminiMcpConsumedCodes" FROM PUBLIC;
        """);

    // Rollback is only safe after all previously issued codes have expired.
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE "GeminiMcpConsumedCodes" IN ACCESS EXCLUSIVE MODE;
        DO 'BEGIN
            IF EXISTS (SELECT 1 FROM "GeminiMcpConsumedCodes" WHERE "ConsumedAt" > now() - interval ''5 minutes'') THEN
                RAISE EXCEPTION ''Recent authorization code consumption cannot be dropped.'';
            END IF;
        END';
        DROP TABLE "GeminiMcpConsumedCodes";
        """);
}
