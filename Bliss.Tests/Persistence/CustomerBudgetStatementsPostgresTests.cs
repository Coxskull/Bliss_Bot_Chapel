using System.Net;
using Bliss.Api.Operations;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-015 T02: the customer's own stated budget on a throwaway PostgreSQL database. The one-shot installer creates
// exactly the append-only table (and re-verifies it on a second run); statements are exact minor units scoped to one
// (advertiser, opportunity) with its market, idempotent per subject and key, immutable; the desk reads exactly the
// quote's scope (no cross-opportunity or advertiser-wide fallback), on the issuing transaction when one is open.
public sealed class CustomerBudgetStatementsPostgresTests
{
    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
            throw new InvalidOperationException("Customer budget tests require a loopback campaign_test or bliss_ci fixture.");
    }

    [CampaignAuthorityPostgresFact]
    public async Task Installs_once_and_stores_exact_idempotent_append_only_statements_read_by_the_desk()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "customer_budget_" + Guid.NewGuid().ToString("N");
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
            // The application model exists (as in production); the budget table is installed separately below.
            await using (var model = new BlissDbContext(new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(target).Options))
                await model.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
            // Without schema "commercial" the installer refuses and creates nothing.
            await Assert.ThrowsAsync<InvalidOperationException>(() => CustomerBudgetStatements.InstallOnceAsync(target));
            await using (var c = new NpgsqlConnection(target))
            {
                await c.OpenAsync();
                await using var schema = new NpgsqlCommand("CREATE SCHEMA commercial", c);
                await schema.ExecuteNonQueryAsync();
                Assert.False(await CustomerBudgetStatements.SchemaPresentAsync(c, default));
            }
            Assert.Equal(CustomerBudgetStatements.InstallOutcome.Installed, await CustomerBudgetStatements.InstallOnceAsync(target));
            Assert.Equal(CustomerBudgetStatements.InstallOutcome.AlreadyPresentVerified, await CustomerBudgetStatements.InstallOnceAsync(target));

            var advertiser = Guid.NewGuid();
            var other = Guid.NewGuid();
            var oppA = Guid.NewGuid();      // PH opportunity (quote A)
            var oppB = Guid.NewGuid();      // ID opportunity (quote B), same advertiser
            var campaign = Guid.NewGuid();
            var scopeA = new CustomerBudgetStatements.Scope(advertiser, oppA, "PH", campaign);
            var scopeB = new CustomerBudgetStatements.Scope(advertiser, oppB, "ID", null);
            await using var conn = new NpgsqlConnection(target);
            await conn.OpenAsync();
            Assert.True(await CustomerBudgetStatements.SchemaPresentAsync(conn, default));
            Assert.True(await CustomerBudgetStatements.ShapeVerifiedAsync(conn, null, default));
            Assert.Null(await CustomerBudgetStatements.LatestAsync(conn, null, advertiser, oppA, default));

            Assert.True(CustomerBudgetStatements.TryParse("6069.67", "PHP", out var minor, out var exponent, out _));
            var (created, first) = await CustomerBudgetStatements.StateAsync(conn, scopeA, minor, "PHP", exponent,
                "customer-subject", "budget-key-0001", default);
            Assert.Equal(CustomerBudgetStatements.Outcome.Created, created);
            Assert.Equal((606_967L, "PHP", 2, 6069.67m, "PH", oppA), (first!.AmountMinor, first.CurrencyCode, first.CurrencyExponent,
                first.Amount, first.MarketCountryCode, first.OpportunityId));

            // The same request replays the same statement; the same key with any difference (amount, scope) is refused.
            var (replayed, again) = await CustomerBudgetStatements.StateAsync(conn, scopeA, minor, "PHP", exponent,
                "customer-subject", "budget-key-0001", default);
            Assert.Equal((CustomerBudgetStatements.Outcome.Replay, first.Id), (replayed, again!.Id));
            foreach (var (scope, amount) in new[] { (scopeA, minor + 1), (scopeB, minor), (scopeA with { AdvertiserId = other }, minor),
                         (scopeA with { CampaignId = null }, minor) })
                Assert.Equal(CustomerBudgetStatements.Outcome.IdempotencyConflict, (await CustomerBudgetStatements.StateAsync(conn, scope,
                    amount, "PHP", exponent, "customer-subject", "budget-key-0001", default)).Outcome);
            await Assert.ThrowsAsync<ArgumentException>(() => CustomerBudgetStatements.StateAsync(conn, scopeA with { OpportunityId = Guid.Empty },
                minor, "PHP", 2, "customer-subject", "budget-key-empty", default));

            // Two opportunities of the same advertiser in two markets stay isolated: a NEWER statement for opportunity B
            // (IDR, ID) never becomes opportunity A's budget, and there is no advertiser-wide fallback.
            await Task.Delay(5);
            Assert.True(CustomerBudgetStatements.TryParse("1500000", "IDR", out var idrMinor, out var idrExponent, out _));
            var (_, forB) = await CustomerBudgetStatements.StateAsync(conn, scopeB, idrMinor, "IDR", idrExponent,
                "customer-subject", "budget-key-0002", default);
            Assert.Equal((150_000_000L, 2), (forB!.AmountMinor, forB.CurrencyExponent));
            Assert.Equal(first.Id, (await CustomerBudgetStatements.LatestAsync(conn, null, advertiser, oppA, default))!.Id);
            Assert.Equal(forB.Id, (await CustomerBudgetStatements.LatestAsync(conn, null, advertiser, oppB, default))!.Id);
            Assert.Null(await CustomerBudgetStatements.LatestAsync(conn, null, other, oppA, default));
            Assert.Null(await CustomerBudgetStatements.LatestAsync(conn, null, advertiser, Guid.NewGuid(), default));

            // A later statement for the same scope supersedes; the earlier one is kept unchanged.
            await Task.Delay(5);
            var (_, revised) = await CustomerBudgetStatements.StateAsync(conn, scopeA with { CampaignId = null }, 750_000, "PHP", 2,
                "customer-subject", "budget-key-0003", default);
            Assert.Equal(revised!.Id, (await CustomerBudgetStatements.LatestAsync(conn, null, advertiser, oppA, default))!.Id);

            async Task<long> Count()
            {
                await using var cmd = new NpgsqlCommand("SELECT count(*) FROM commercial.customer_budget_statements", conn);
                return (long)(await cmd.ExecuteScalarAsync())!;
            }
            Assert.Equal(3, await Count());
            foreach (var sql in new[]
            {
                "UPDATE commercial.customer_budget_statements SET amount_minor = 1",
                "DELETE FROM commercial.customer_budget_statements",
                "TRUNCATE commercial.customer_budget_statements",
            })
            {
                await using var mutate = new NpgsqlCommand(sql, conn);
                var error = await Assert.ThrowsAsync<PostgresException>(() => mutate.ExecuteNonQueryAsync());
                Assert.Contains("append-only", error.MessageText);
            }
            string Insert(string amount, string currency, string market) =>
                $"INSERT INTO commercial.customer_budget_statements (id, advertiser_id, advertiser_opportunity_id, market_country_code, amount_minor, currency_code, currency_exponent, stated_by_subject, idempotency_key) VALUES ('{Guid.NewGuid()}', '{advertiser}', '{oppA}', '{market}', {amount}, '{currency}', 2, 's', 'budget-key-{Guid.NewGuid():N}')";
            foreach (var sql in new[] { Insert("0", "PHP", "PH"), Insert("1", "php", "PH"), Insert("1", "PHP", "ph"), Insert("1", "PHP", "PHL") })
            {
                await using var bad = new NpgsqlCommand(sql, conn);
                var error = await Assert.ThrowsAsync<PostgresException>(() => bad.ExecuteNonQueryAsync());
                Assert.True(error.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.StringDataRightTruncation, error.SqlState);
            }
            Assert.Equal(3, await Count());

            // The desk reads exactly the quote's (advertiser, opportunity) scope with its stated market.
            await using var db = new BlissDbContext(new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(target).Options);
            Assert.Equal(new CustomQuoteDesk.CustomerBudget(revised.Id, 7500.00m, "PHP", CustomerBudgetStatements.Source, "PH"),
                await CustomQuoteDesk.CustomerBudgetAsync(db, advertiser, oppA, default));
            Assert.Equal(new CustomQuoteDesk.CustomerBudget(forB.Id, 1_500_000.00m, "IDR", CustomerBudgetStatements.Source, "ID"),
                await CustomQuoteDesk.CustomerBudgetAsync(db, advertiser, oppB, default));
            Assert.Null(await CustomQuoteDesk.CustomerBudgetAsync(db, other, oppA, default));
            Assert.Null(await CustomQuoteDesk.CustomerBudgetAsync(db, advertiser, null, default));

            // Snapshot semantics: inside an open issuing transaction the desk reads on that transaction. A statement written in
            // the same transaction is visible; one written by a concurrent, uncommitted transaction is not.
            await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted))
            {
                var ambient = (NpgsqlConnection)db.Database.GetDbConnection();
                var inside = Guid.NewGuid();
                await using (var write = new NpgsqlCommand($"INSERT INTO commercial.customer_budget_statements (id, advertiser_id, advertiser_opportunity_id, market_country_code, amount_minor, currency_code, currency_exponent, stated_by_subject, idempotency_key, stated_at) VALUES ('{inside}', '{advertiser}', '{oppA}', 'PH', 800000, 'PHP', 2, 's', 'budget-key-inside', now() + interval '1 second')",
                                 ambient, (NpgsqlTransaction)tx.GetDbTransaction()))
                    await write.ExecuteNonQueryAsync();
                await using var concurrent = new NpgsqlConnection(target);
                await concurrent.OpenAsync();
                await using var concurrentTx = await concurrent.BeginTransactionAsync();
                await using (var write = new NpgsqlCommand($"INSERT INTO commercial.customer_budget_statements (id, advertiser_id, advertiser_opportunity_id, market_country_code, amount_minor, currency_code, currency_exponent, stated_by_subject, idempotency_key, stated_at) VALUES ('{Guid.NewGuid()}', '{advertiser}', '{oppA}', 'PH', 900000, 'PHP', 2, 's2', 'budget-key-concurrent', now() + interval '1 minute')",
                                 concurrent, concurrentTx))
                    await write.ExecuteNonQueryAsync();
                Assert.Equal(inside, (await CustomQuoteDesk.CustomerBudgetAsync(db, advertiser, oppA, default))!.RecordId);
                await concurrentTx.RollbackAsync();
                await tx.RollbackAsync();
            }
            Assert.Equal(revised.Id, (await CustomQuoteDesk.CustomerBudgetAsync(db, advertiser, oppA, default))!.RecordId);
            Assert.Equal(3, await Count());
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
