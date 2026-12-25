using System.Net;
using Bliss.Api.Runtime;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Bliss.Tests.Persistence;

// On a throwaway production-shaped database (every migration applied except CreatorIndustryEvidence, as production reports
// live on 2026-12-25), the reviewed runner applies exactly that migration in one transaction, is idempotent, rolls back only
// while empty (refusing and keeping evidence otherwise), and refuses any other pending set or a catalog/history mismatch.
public sealed class CreatorIndustryReviewedMigrationPostgresTests
{
    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
            throw new InvalidOperationException("Creator industry runner tests require a loopback campaign_test or bliss_ci fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Applies_only_creator_industry_and_rolls_back_only_while_empty()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "industry_runner_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(connection))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        builder.Database = database;
        var target = builder.ConnectionString;
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(target).Options;
            await using var db = new BlissDbContext(options);
            const string U = CreatorIndustryReviewedMigration.MigrationId;
            var known = db.Database.GetMigrations().ToList();
            var industry = known.IndexOf(U);
            Assert.True(industry > 0);
            string[] Pending() => db.Database.GetPendingMigrations().ToArray();
            async Task<string?> Scalar(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return (await cmd.ExecuteScalarAsync())?.ToString();
            }

            // Production shape: everything before the industry migration via EF, the custom-quote stages via their runner.
            await db.GetService<IMigrator>().MigrateAsync(known[industry - 1]);
            // While other migrations are also pending, the reviewed runner refuses and writes nothing.
            await Assert.ThrowsAsync<InvalidOperationException>(() => CreatorIndustryReviewedMigration.ApplyOnceAsync(db, target));
            Assert.Equal("True", await Scalar("SELECT to_regclass('public.\"CreatorIndustryEvidence\"') IS NULL"));
            while (Pending().Length > 1)
                Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            Assert.Equal([U], Pending());
            Assert.True(await CreatorIndustryReviewedMigration.VerifyAsync(target, installed: false));

            // Rollback with nothing installed: verified absent, nothing written.
            Assert.Equal(CreatorIndustryReviewedMigration.Outcome.AlreadyPresentVerified,
                await CreatorIndustryReviewedMigration.RollbackIfEmptyAsync(db, target));

            // Apply exactly once.
            Assert.Equal(CreatorIndustryReviewedMigration.Outcome.Applied, await CreatorIndustryReviewedMigration.ApplyOnceAsync(db, target));
            Assert.Empty(Pending());
            Assert.True(await CreatorIndustryReviewedMigration.VerifyAsync(target, installed: true));
            Assert.Equal(CustomQuoteIncrementalMigration.EfProductVersion(), await Scalar(
                $"SELECT \"ProductVersion\" FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\"='{U}'"));
            Assert.Equal(CreatorIndustryReviewedMigration.Outcome.AlreadyPresentVerified,
                await CreatorIndustryReviewedMigration.ApplyOnceAsync(db, target));

            // Rollback while empty, then apply again.
            Assert.Equal(CreatorIndustryReviewedMigration.Outcome.Applied, await CreatorIndustryReviewedMigration.RollbackIfEmptyAsync(db, target));
            Assert.Equal([U], Pending());
            Assert.True(await CreatorIndustryReviewedMigration.VerifyAsync(target, installed: false));
            Assert.Equal(CreatorIndustryReviewedMigration.Outcome.Applied, await CreatorIndustryReviewedMigration.ApplyOnceAsync(db, target));

            // With recorded evidence, rollback refuses and keeps everything (synthetic row; FK checks bypassed only here).
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await using var insert = new NpgsqlCommand("""
                    SET session_replication_role = replica;
                    INSERT INTO "CreatorIndustryEvidence"("Id","CreatorId","ContentItemId","Industry","EvidenceReference","EvidenceSha256","ReviewerSubject","ReviewedAt")
                    VALUES (gen_random_uuid(), gen_random_uuid(), NULL, 'HOTEL', 'synthetic', repeat('a',64), 'staff-test', now());
                    SET session_replication_role = origin;
                    """, c);
                await insert.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAnyAsync<Exception>(() => CreatorIndustryReviewedMigration.RollbackIfEmptyAsync(db, target));
            Assert.Empty(Pending());
            Assert.Equal("1", await Scalar("SELECT count(*) FROM \"CreatorIndustryEvidence\""));
            Assert.True(await CreatorIndustryReviewedMigration.VerifyAsync(target, installed: true));

            // A catalog/history mismatch is refused: history row removed by hand while the objects remain.
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await using var delete = new NpgsqlCommand($"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\"='{U}'", c);
                await delete.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => CreatorIndustryReviewedMigration.ApplyOnceAsync(db, target));
            Assert.Equal("1", await Scalar("SELECT count(*) FROM \"CreatorIndustryEvidence\""));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(connection);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
