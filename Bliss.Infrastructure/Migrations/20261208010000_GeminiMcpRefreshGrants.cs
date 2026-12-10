using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Infrastructure.Migrations;

// Durable Gemini MCP refresh grants (persistent linking, #828). Additive; no backfill. Only the SHA-256
// digest of a refresh token is stored with its exact binding; never raw tokens, codes or emails.
[DbContext(typeof(BlissDbContext))]
[Migration("20261208010000_GeminiMcpRefreshGrants")]
public sealed class GeminiMcpRefreshGrants : Migration
{
    // Public so the real-PostgreSQL regression applies exactly this SQL.
    public const string UpSql = """
        CREATE TABLE "GeminiMcpRefreshGrants" (
            "Digest" char(64) PRIMARY KEY CHECK ("Digest" ~ '^[0-9a-f]{64}$'),
            "OwnerSubject" varchar(64) NOT NULL CHECK (length(btrim("OwnerSubject")) > 0),
            "ClientDigest" char(64) NOT NULL CHECK ("ClientDigest" ~ '^[0-9a-f]{64}$'),
            "Resource" varchar(512) NOT NULL CHECK ("Resource" ~ '^https://'),
            "Scope" varchar(128) NOT NULL CHECK (length(btrim("Scope")) > 0),
            "TokenVersion" varchar(128) NOT NULL CHECK (length("TokenVersion") > 0),
            "CreatedAt" timestamptz NOT NULL,
            "LastUsedAt" timestamptz NOT NULL,
            "ExpiresAt" timestamptz NOT NULL,
            "AbsoluteExpiresAt" timestamptz NOT NULL,
            "RevokedAt" timestamptz NULL,
            CONSTRAINT "GeminiMcpRefreshGrants_times" CHECK (
                "LastUsedAt" >= "CreatedAt" AND "ExpiresAt" <= "AbsoluteExpiresAt" AND "AbsoluteExpiresAt" > "CreatedAt"
                AND ("RevokedAt" IS NULL OR "RevokedAt" >= "CreatedAt"))
        );
        CREATE INDEX "GeminiMcpRefreshGrants_owner_active"
            ON "GeminiMcpRefreshGrants" ("OwnerSubject", "TokenVersion") WHERE "RevokedAt" IS NULL;
        REVOKE ALL ON TABLE "GeminiMcpRefreshGrants" FROM PUBLIC;
        """;

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(UpSql);

    // Dropping the table revokes every durable grant (they fail closed); owners then reconnect once.
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE "GeminiMcpRefreshGrants";
        """);
}
