using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Durable refresh-grant state for Gemini persistent linking, in the existing Bliss PostgreSQL database.
// Stores only the SHA-256 digest of the refresh token and the exact binding; never the token itself.
// Absence of the table is a supported state (migration not yet applied): issuance then falls back to the
// stateless fixed-lifetime grant and durable grants fail closed.
public static class GeminiMcpRefreshStore
{
    public static async Task<bool> SchemaPresentAsync(BlissDbContext db, CancellationToken ct) =>
        await db.Database.SqlQuery<bool>($"""SELECT to_regclass('"GeminiMcpRefreshGrants"') IS NOT NULL AS "Value" """).SingleAsync(ct);

    public static async Task<bool> RecordAsync(BlissDbContext db, GeminiMcpAuthority.RefreshGrant grant, CancellationToken ct)
    {
        var inactivity = (int)GeminiMcpAuthority.DurableRefreshInactivity.TotalSeconds;
        var absolute = (int)GeminiMcpAuthority.DurableRefreshAbsoluteLifetime.TotalSeconds;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "GeminiMcpRefreshGrants" ("Digest", "OwnerSubject", "ClientDigest", "Resource", "Scope", "TokenVersion",
                "CreatedAt", "LastUsedAt", "ExpiresAt", "AbsoluteExpiresAt")
            VALUES ({grant.Digest}, {grant.Subject}, {grant.ClientDigest}, {grant.Resource}, {grant.Scope}, {grant.Version},
                now(), now(), now() + {inactivity} * interval '1 second', now() + {absolute} * interval '1 second')
            ON CONFLICT ("Digest") DO NOTHING
            """, ct) == 1;
    }

    // Single atomic statement: matches only an unrevoked, unexpired row with the exact binding, then slides the
    // inactivity expiry (never past the absolute maximum). Zero rows => invalid_grant.
    public static async Task<bool> ExtendAsync(BlissDbContext db, GeminiMcpAuthority.RefreshGrant grant, CancellationToken ct)
    {
        var inactivity = (int)GeminiMcpAuthority.DurableRefreshInactivity.TotalSeconds;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "GeminiMcpRefreshGrants"
            SET "LastUsedAt" = now(), "ExpiresAt" = LEAST(now() + {inactivity} * interval '1 second', "AbsoluteExpiresAt")
            WHERE "Digest" = {grant.Digest} AND "RevokedAt" IS NULL AND "ExpiresAt" > now() AND "AbsoluteExpiresAt" > now()
              AND "OwnerSubject" = {grant.Subject} AND "ClientDigest" = {grant.ClientDigest} AND "Resource" = {grant.Resource}
              AND "Scope" = {grant.Scope} AND "TokenVersion" = {grant.Version}
            """, ct) == 1;
    }
}
