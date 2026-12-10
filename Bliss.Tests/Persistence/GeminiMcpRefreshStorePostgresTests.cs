using Bliss.Api.Operations;
using Bliss.Infrastructure.Migrations;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Real PostgreSQL: the exact migration SQL plus the store's record/extend statements. Disposable schema only.
public sealed class GeminiMcpRefreshStorePostgresTests
{
    private static GeminiMcpAuthority.RefreshGrant Grant(char digest = 'a', string scope = "alpha.engineering.inspect") =>
        new(new string(digest, 64), "11111111-1111-4111-8111-111111111111", new string('c', 64), "https://bliss.example/mcp", scope, "1");

    [CampaignAuthorityPostgresFact]
    public async Task Grants_are_digest_only_slide_atomically_and_fail_closed_on_any_mismatch_revocation_or_expiry()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "mcp_refresh_test_" + Guid.NewGuid().ToString("N");
        var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        async Task<object?> Scalar(string sql)
        {
            await using var c = new NpgsqlConnection(scoped);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c);
            return await cmd.ExecuteScalarAsync();
        }
        try
        {
            await using var db = new BlissDbContext(new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(scoped).Options);
            Assert.False(await GeminiMcpRefreshStore.SchemaPresentAsync(db, default));
            await Scalar(GeminiMcpRefreshGrants.UpSql);
            Assert.True(await GeminiMcpRefreshStore.SchemaPresentAsync(db, default));

            var grant = Grant();
            Assert.True(await GeminiMcpRefreshStore.RecordAsync(db, grant, default));
            Assert.False(await GeminiMcpRefreshStore.RecordAsync(db, grant, default)); // digest is unique
            Assert.Equal(11L, (long)(await Scalar("""SELECT count(*) FROM information_schema.columns WHERE table_name = 'GeminiMcpRefreshGrants' AND table_schema = current_schema()"""))!);

            // Push the sliding expiry close to now, then extend: it moves forward but never past the absolute cap.
            await Scalar("""UPDATE "GeminiMcpRefreshGrants" SET "ExpiresAt" = now() + interval '1 minute'""");
            Assert.True(await GeminiMcpRefreshStore.ExtendAsync(db, grant, default));
            Assert.True((bool)(await Scalar("""SELECT "ExpiresAt" > now() + interval '29 days' AND "ExpiresAt" <= "AbsoluteExpiresAt" AND "LastUsedAt" >= "CreatedAt" FROM "GeminiMcpRefreshGrants" """))!);
            await Scalar("""UPDATE "GeminiMcpRefreshGrants" SET "AbsoluteExpiresAt" = now() + interval '2 days', "ExpiresAt" = now() + interval '1 day'""");
            Assert.True(await GeminiMcpRefreshStore.ExtendAsync(db, grant, default));
            Assert.True((bool)(await Scalar("""SELECT "ExpiresAt" = "AbsoluteExpiresAt" FROM "GeminiMcpRefreshGrants" """))!);

            // Any binding mismatch matches no row.
            foreach (var other in new[]
                     {
                         grant with { Digest = new string('b', 64) }, grant with { Subject = "22222222-2222-4222-8222-222222222222" },
                         grant with { ClientDigest = new string('d', 64) }, grant with { Resource = "https://other.example/mcp" },
                         grant with { Scope = "alpha.engineering.inspect alpha.engineering.execute" }, grant with { Version = "2" }
                     })
                Assert.False(await GeminiMcpRefreshStore.ExtendAsync(db, other, default));

            // Inactivity expiry, absolute expiry and revocation all fail closed.
            await Scalar("""UPDATE "GeminiMcpRefreshGrants" SET "ExpiresAt" = now() - interval '1 second', "AbsoluteExpiresAt" = now() + interval '1 day'""");
            Assert.False(await GeminiMcpRefreshStore.ExtendAsync(db, grant, default));
            var revoked = Grant('e');
            Assert.True(await GeminiMcpRefreshStore.RecordAsync(db, revoked, default));
            await Scalar("""UPDATE "GeminiMcpRefreshGrants" SET "RevokedAt" = now() WHERE "Digest" = repeat('e', 64)""");
            Assert.False(await GeminiMcpRefreshStore.ExtendAsync(db, revoked, default));

            // Constraints reject malformed rows (no raw token can be stored in the digest column).
            await Assert.ThrowsAsync<PostgresException>(() => Scalar("""
                INSERT INTO "GeminiMcpRefreshGrants" VALUES ('not-a-digest', 's', repeat('c', 64), 'https://x/mcp', 'x', '1', now(), now(), now(), now() + interval '1 day', NULL)
                """));
            await Assert.ThrowsAsync<PostgresException>(() => Scalar("""
                INSERT INTO "GeminiMcpRefreshGrants" VALUES (repeat('f', 64), 's', repeat('c', 64), 'https://x/mcp', 'x', '1', now(), now(), now() + interval '2 days', now() + interval '1 day', NULL)
                """));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
