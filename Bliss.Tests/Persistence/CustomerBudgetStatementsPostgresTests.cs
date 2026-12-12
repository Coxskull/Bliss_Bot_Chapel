using System.Net;
using Bliss.Api.Operations;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-015 T02: the customer's own stated budget on a throwaway PostgreSQL database. The one-shot installer creates
// exactly the append-only table (and re-verifies it on a second run); statements are exact minor units, idempotent per
// subject and key, immutable, and the latest one is what the Commercial Desk evaluates a quote against.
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
            var campaign = Guid.NewGuid();
            await using var conn = new NpgsqlConnection(target);
            await conn.OpenAsync();
            Assert.True(await CustomerBudgetStatements.SchemaPresentAsync(conn, default));
            Assert.True(await CustomerBudgetStatements.ShapeVerifiedAsync(conn, null, default));
            Assert.Null(await CustomerBudgetStatements.LatestAsync(conn, advertiser, default));

            Assert.True(CustomerBudgetStatements.TryParse("6030.76", "PHP", out var minor, out var exponent, out _));
            var (created, first) = await CustomerBudgetStatements.StateAsync(conn, advertiser, campaign, minor, "PHP", exponent,
                "customer-subject", "budget-key-0001", default);
            Assert.Equal(CustomerBudgetStatements.Outcome.Created, created);
            Assert.Equal((603_076L, "PHP", 2, 6030.76m), (first!.AmountMinor, first.CurrencyCode, first.CurrencyExponent, first.Amount));

            // The same request replays the same statement; the same key with any difference is refused; nothing is added.
            var (replayed, again) = await CustomerBudgetStatements.StateAsync(conn, advertiser, campaign, minor, "PHP", exponent,
                "customer-subject", "budget-key-0001", default);
            Assert.Equal((CustomerBudgetStatements.Outcome.Replay, first.Id), (replayed, again!.Id));
            Assert.Equal(CustomerBudgetStatements.Outcome.IdempotencyConflict, (await CustomerBudgetStatements.StateAsync(conn, advertiser,
                campaign, minor + 1, "PHP", exponent, "customer-subject", "budget-key-0001", default)).Outcome);
            Assert.Equal(CustomerBudgetStatements.Outcome.IdempotencyConflict, (await CustomerBudgetStatements.StateAsync(conn, other,
                campaign, minor, "PHP", exponent, "customer-subject", "budget-key-0001", default)).Outcome);

            // A later statement becomes current; earlier statements stay as they were.
            await Task.Delay(5);
            var (_, revised) = await CustomerBudgetStatements.StateAsync(conn, advertiser, null, 750_000, "PHP", 2,
                "customer-subject", "budget-key-0002", default);
            Assert.Equal(revised!.Id, (await CustomerBudgetStatements.LatestAsync(conn, advertiser, default))!.Id);
            Assert.Null(await CustomerBudgetStatements.LatestAsync(conn, other, default));

            async Task<long> Count()
            {
                await using var cmd = new NpgsqlCommand("SELECT count(*) FROM commercial.customer_budget_statements", conn);
                return (long)(await cmd.ExecuteScalarAsync())!;
            }
            Assert.Equal(2, await Count());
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
            foreach (var sql in new[]
            {
                $"INSERT INTO commercial.customer_budget_statements (id, advertiser_id, amount_minor, currency_code, currency_exponent, stated_by_subject, idempotency_key) VALUES ('{Guid.NewGuid()}', '{advertiser}', 0, 'PHP', 2, 's', 'budget-key-zero')",
                $"INSERT INTO commercial.customer_budget_statements (id, advertiser_id, amount_minor, currency_code, currency_exponent, stated_by_subject, idempotency_key) VALUES ('{Guid.NewGuid()}', '{advertiser}', 1, 'php', 2, 's', 'budget-key-lower')",
            })
            {
                await using var bad = new NpgsqlCommand(sql, conn);
                Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => bad.ExecuteNonQueryAsync())).SqlState);
            }
            Assert.Equal(2, await Count());

            // The desk reads the quote advertiser's latest statement as the budget it evaluates (no conversion).
            await using var db = new BlissDbContext(new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(target).Options);
            var budget = await CustomQuoteDesk.CustomerBudgetAsync(db, advertiser, default);
            Assert.Equal(new CustomQuoteDesk.CustomerBudget(revised.Id, 7500.00m, "PHP", CustomerBudgetStatements.Source), budget);
            Assert.Null(await CustomQuoteDesk.CustomerBudgetAsync(db, other, default));
            Assert.Null(await CustomQuoteDesk.CustomerBudgetAsync(db, null, default));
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
