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

    private const string OfferInsert = """
        INSERT INTO commercial.custom_quote_offers(id,quote_id,version_number,advertiser_id,order_reference,market_country,market_profile_id,
         currency_code,subtotal_minor,margin_basis_points,margin_minor,tax_jurisdiction,tax_basis_points,tax_source_reference,tax_minor,amount_minor,
         cost_evidence,issued_at,expires_at,binding_digest,issued_by_subject,approval_decision_id,idempotency_key)
        VALUES (gen_random_uuid(),gen_random_uuid(),1,gen_random_uuid(),'ORD-TEST','PH',gen_random_uuid(),'PHP',100,0,0,'PH',0,'synthetic',0,100,
         '[{}]',date_trunc('second',now()),date_trunc('second',now())+interval '1 day',md5(random()::text)||md5(random()::text),'staff-test',
         gen_random_uuid(),gen_random_uuid()::text)
        """;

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
            const string U = CustomQuoteIncrementalMigration.ToleratedPendingId, Q = CustomQuoteIncrementalMigration.MigrationId,
                P = CustomQuoteIncrementalMigration.PaymentsMigrationId, O = CustomQuoteIncrementalMigration.ProductionMigrationId;
            var industry = known.IndexOf(U);
            Assert.True(industry > 0);
            Assert.Equal(Q, known[industry + 1]);
            Assert.Equal(P, known[industry + 2]);
            Assert.Equal(O, known[^1]);
            Assert.Equal(industry + 4, known.Count);   // nothing else between them: the shape production has
            await db.GetService<IMigrator>().MigrateAsync(known[industry - 1]);
            string[] Pending() => db.Database.GetPendingMigrations().ToArray();
            Assert.Equal([U, Q, P, O], Pending());

            async Task<string?> Scalar(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return (await cmd.ExecuteScalarAsync())?.ToString();
            }
            var industryTable = "SELECT to_regclass('public.\"CreatorIndustryEvidence\"') IS NULL";

            // One step per invocation, in order: stage 2 first...
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            Assert.Equal([U, P, O], Pending());
            Assert.Equal("True", await Scalar(industryTable));   // the unrelated migration was not applied
            Assert.True(await CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: true));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, false, requireEmpty: false));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyProductionAsync(target, false, requireEmpty: false));
            Assert.Equal(CustomQuoteIncrementalMigration.EfProductVersion(), await Scalar(
                $"SELECT \"ProductVersion\" FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\"='{Q}'"));
            // ...then stage 5 (production's next step)...
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            Assert.Equal([U, O], Pending());
            Assert.True(await CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, true, requireEmpty: true));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyProductionAsync(target, false, requireEmpty: false));
            // ...then stage 7.
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            Assert.Equal([U], Pending());
            Assert.Equal("True", await Scalar(industryTable));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyProductionAsync(target, true, requireEmpty: true));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, true, requireEmpty: true));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: true));

            // Idempotent: a further run verifies and changes nothing.
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.AlreadyPresentVerified, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));

            // Rollback removes exactly the LAST step: stage 7, then stage 5 (stage 2 settlement check restored), then stage 2.
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));
            Assert.Equal([U, O], Pending());
            Assert.True(await CustomQuoteIncrementalMigration.VerifyProductionAsync(target, false, requireEmpty: false));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, true, requireEmpty: true));
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));
            Assert.Equal([U, P, O], Pending());
            Assert.True(await CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, false, requireEmpty: false));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: true));
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));
            Assert.Equal([U, Q, P, O], Pending());
            Assert.Equal("0", await Scalar("SELECT count(*) FROM pg_namespace WHERE nspname='commercial'"));
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.AlreadyPresentVerified, await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));

            // Catalog/history mismatch: a pre-existing "commercial" schema without the history row is refused untouched.
            await Scalar("CREATE SCHEMA commercial");
            await Assert.ThrowsAsync<InvalidOperationException>(() => CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            Assert.Equal("0", await Scalar("SELECT count(*) FROM pg_class WHERE relnamespace='commercial'::regnamespace"));
            Assert.Equal([U, Q, P, O], Pending());
            await Scalar("DROP SCHEMA commercial");

            // Re-applied (stage 2 only), then an evidence row exists: rollback refuses and keeps both the row and the history entry.
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            await Scalar(OfferInsert);

            await Assert.ThrowsAsync<PostgresException>(() => CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));
            Assert.Equal("1", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));
            Assert.Equal([U, P, O], Pending());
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

    // Factory finding on #896: rollback must exclude writers before its emptiness check. Two orders are exercised:
    // (1) an uncommitted insert makes rollback wait, then refuse, keeping the row; (2) a reader holding the view makes
    // rollback wait; an insert queued behind it can never commit evidence that rollback then drops.
    [CampaignAuthorityPostgresFact]
    public async Task Rollback_excludes_concurrent_writers_before_checking_emptiness()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_race_" + Guid.NewGuid().ToString("N");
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
            await db.GetService<IMigrator>().MigrateAsync(known[known.IndexOf(CustomQuoteIncrementalMigration.ToleratedPendingId) - 1]);
            async Task<string?> Scalar(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return (await cmd.ExecuteScalarAsync())?.ToString();
            }
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));

            // (1) Uncommitted insert, then rollback: rollback waits for the writer, then sees its committed row and refuses.
            await using (var writer = new NpgsqlConnection(target))
            {
                await writer.OpenAsync();
                await using var tx = await writer.BeginTransactionAsync();
                await using (var insert = new NpgsqlCommand(OfferInsert, writer, tx)) await insert.ExecuteNonQueryAsync();
                var rollback = CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target);
                await Task.Delay(1000);
                Assert.False(rollback.IsCompleted, "rollback must wait for the open writer");
                await tx.CommitAsync();
                Assert.Contains("evidence exists", (await Assert.ThrowsAsync<PostgresException>(() => rollback)).MessageText);
            }
            Assert.Equal("1", await Scalar("SELECT count(*) FROM commercial.custom_quote_offers"));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: false));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(connection);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }

        // (2) Fresh database: a reader holds the view; rollback queues for ACCESS EXCLUSIVE; an insert queues behind it.
        database = "custom_quote_race2_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(connection))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        builder.Database = database;
        target = builder.ConnectionString;
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(target).Options;
            await using var db = new BlissDbContext(options);
            var known = db.Database.GetMigrations().ToList();
            await db.GetService<IMigrator>().MigrateAsync(known[known.IndexOf(CustomQuoteIncrementalMigration.ToleratedPendingId) - 1]);
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));

            await using var reader = new NpgsqlConnection(target);
            await reader.OpenAsync();
            await using var readTx = await reader.BeginTransactionAsync();
            await using (var read = new NpgsqlCommand("SELECT count(*) FROM commercial.custom_quote_settled_by_currency", reader, readTx))
                await read.ExecuteScalarAsync();
            var rollback = CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target);
            await Task.Delay(750);
            Assert.False(rollback.IsCompleted, "rollback must wait for the reader");
            async Task<int> Insert()
            {
                await using var w = new NpgsqlConnection(target);
                await w.OpenAsync();
                await using var cmd = new NpgsqlCommand(OfferInsert, w);
                return await cmd.ExecuteNonQueryAsync();
            }
            var insert = Insert();
            await Task.Delay(750);
            Assert.False(insert.IsCompleted, "the insert must queue behind the rollback's exclusive lock");
            await readTx.CommitAsync();
            // Rollback runs on an empty schema and completes; the queued insert can then only fail: no evidence was
            // committed before the drop, so none was lost.
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await rollback);
            await Assert.ThrowsAsync<PostgresException>(() => insert);
            await using var check = new NpgsqlConnection(target);
            await check.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM pg_namespace WHERE nspname='commercial'", check);
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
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

    // The installed catalog is verified by definition, not name: a settlement index that lost its MATCHED predicate
    // or a disabled trigger is refused. A rollback that keeps the schema for an unrelated object still verifies that
    // every owned object is gone, and a later apply then refuses (the schema is not exclusively ours any more).
    [CampaignAuthorityPostgresFact]
    public async Task Verifies_reviewed_definitions_and_owned_object_absence_after_rollback()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_verify_" + Guid.NewGuid().ToString("N");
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
            await db.GetService<IMigrator>().MigrateAsync(known[known.IndexOf(CustomQuoteIncrementalMigration.ToleratedPendingId) - 1]);
            async Task<string?> Scalar(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return (await cmd.ExecuteScalarAsync())?.ToString();
            }
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));

            await Scalar("DROP INDEX commercial.custom_quote_one_settlement_per_receipt");
            await Scalar("CREATE UNIQUE INDEX custom_quote_one_settlement_per_receipt ON commercial.custom_quote_receipt_outcomes(provider, receipt_id)");
            Assert.False(await CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: false));
            await Assert.ThrowsAsync<InvalidOperationException>(() => CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
            await Scalar("DROP INDEX commercial.custom_quote_one_settlement_per_receipt");
            await Scalar("CREATE UNIQUE INDEX custom_quote_one_settlement_per_receipt ON commercial.custom_quote_receipt_outcomes(provider, receipt_id) WHERE outcome='MATCHED'");
            Assert.True(await CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: true));

            await Scalar("ALTER TABLE commercial.custom_quote_offers DISABLE TRIGGER custom_quote_offers_no_mutation");
            Assert.False(await CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: false));
            await Scalar("ALTER TABLE commercial.custom_quote_offers ENABLE TRIGGER custom_quote_offers_no_mutation");

            await Scalar("CREATE TABLE commercial.unrelated_note(x int)");
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.Applied, await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));
            Assert.True(await CustomQuoteIncrementalMigration.VerifyAsync(target, false, requireEmpty: false));
            Assert.Equal("unrelated_note", await Scalar("SELECT string_agg(relname,',') FROM pg_class WHERE relnamespace='commercial'::regnamespace"));
            Assert.Equal("0", await Scalar("SELECT count(*) FROM pg_proc WHERE pronamespace='commercial'::regnamespace"));
            Assert.Equal(CustomQuoteIncrementalMigration.Outcome.AlreadyPresentVerified, await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(db, target));
            await Assert.ThrowsAsync<InvalidOperationException>(() => CustomQuoteIncrementalMigration.ApplyOnceAsync(db, target));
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
