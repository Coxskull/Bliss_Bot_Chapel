using System.Net;
using Bliss.Api.Runtime;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Issue #891: on a throwaway production-shaped database (every migration applied except CreatorIndustryEvidence and
// CustomQuotePersistence, as in production on 2026-12-08), the runner applies ONLY CustomQuotePersistence, leaves the
// unrelated migration pending and untouched, is idempotent, refuses a catalog/history mismatch, and rolls back while empty.
public sealed class CustomQuoteIncrementalMigrationPostgresTests
{
    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
            throw new InvalidOperationException("Custom quote runner tests require a loopback campaign_test or bliss_ci fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Applies_only_the_custom_quote_migration_and_rolls_back_while_empty()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_runner_" + Guid.NewGuid().ToString("N");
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
            var known = db.Database.GetMigrations().ToList();
            var industry = known.IndexOf(CustomQuoteIncrementalMigration.ToleratedPendingId);
            Assert.True(industry > 0);
            Assert.Equal(CustomQuoteIncrementalMigration.MigrationId, known[^1]);
            Assert.Equal(industry + 2, known.Count);   // nothing else between them: the shape production has
            await db.GetService<IMigrator>().MigrateAsync(known[industry - 1]);
            string[] Pending() => db.Database.GetPendingMigrations().ToArray();
            Assert.Equal([CustomQuoteIncrementalMigration.ToleratedPendingId, CustomQuoteIncrementalMigration.MigrationId], Pending());

            async Task<string?> Scalar(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return (await cmd.ExecuteScalarAsync())?.ToString();
            }
            var industryTable = "SELECT to_regclass('public.\"CreatorIndustryEvidence\"') IS NULL";

            Assert.True(await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            Assert.Equal([CustomQuoteIncrementalMigration.ToleratedPendingId], Pending());
            Assert.Equal("True", await Scalar(industryTable));   // the unrelated migration was not applied
            Assert.True(await CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: true));
            Assert.Equal(CustomQuoteIncrementalMigration.EfProductVersion(), await Scalar(
                $"SELECT \"ProductVersion\" FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\"='{CustomQuoteIncrementalMigration.MigrationId}'"));

            // Idempotent: a second run verifies and changes nothing.
            Assert.False(await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));

            // Rollback while empty removes the objects and the single history row; the unrelated one stays pending.
            Assert.True(await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));
            Assert.Equal([CustomQuoteIncrementalMigration.ToleratedPendingId, CustomQuoteIncrementalMigration.MigrationId], Pending());
            Assert.Equal("0", await Scalar("SELECT count(*) FROM pg_namespace WHERE nspname='commercial'"));
            Assert.False(await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));

            // Catalog/history mismatch: a pre-existing "commercial" schema without the history row is refused untouched.
            await Scalar("CREATE SCHEMA commercial");
            await Assert.ThrowsAsync<InvalidOperationException>(() => CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            Assert.Equal("0", await Scalar("SELECT count(*) FROM pg_class WHERE relnamespace='commercial'::regnamespace"));
            Assert.Equal([CustomQuoteIncrementalMigration.ToleratedPendingId, CustomQuoteIncrementalMigration.MigrationId], Pending());
            await Scalar("DROP SCHEMA commercial");

            // Re-applied, then an evidence row exists: rollback refuses and keeps both the row and the history entry.
            Assert.True(await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            await Scalar("""
                INSERT INTO commercial.custom_quote_offers(id,quote_id,version_number,advertiser_id,order_reference,market_country,market_profile_id,
                 currency_code,subtotal_minor,margin_basis_points,margin_minor,tax_jurisdiction,tax_basis_points,tax_source_reference,tax_minor,amount_minor,
                 cost_evidence,issued_at,expires_at,binding_digest,issued_by_subject,approval_decision_id,idempotency_key)
                VALUES (gen_random_uuid(),gen_random_uuid(),1,gen_random_uuid(),'ORD-TEST','PH',gen_random_uuid(),'PHP',100,0,0,'PH',0,'synthetic',0,100,
                 '[{}]',date_trunc('second',now()),date_trunc('second',now())+interval '1 day',repeat('a',64),'staff-test',gen_random_uuid(),'k1')
                """);
            await Assert.ThrowsAsync<PostgresException>(() => CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));
            Assert.Equal("1", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));
            Assert.Equal([CustomQuoteIncrementalMigration.ToleratedPendingId], Pending());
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
