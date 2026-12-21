using System.Net;
using Bliss.Api.Runtime;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-015 T01: the one-row Tangub City (PH, PHP) economics reference installer, on a disposable PostgreSQL database.
public sealed class EconomicsReferenceMarketInstallerTests
{
    [Theory]
    [InlineData(new[] { "--migrate", "--economics-reference-market" }, true)]
    [InlineData(new[] { "--economics-reference-market", "--migrate" }, true)]
    [InlineData(new[] { "--economics-reference-market" }, false)]
    [InlineData(new[] { "--migrate", "--economics-reference-market", "--custom-quote-incremental" }, false)]
    [InlineData(new[] { "--migrate" }, false)]
    public void Only_the_exact_two_argument_invocation_is_recognized(string[] args, bool expected) =>
        Assert.Equal(expected, MigrationCommand.EconomicsReferenceMarketRequested(args));

    [Fact]
    public void Recovery_evidence_is_required_by_the_shared_hosted_validator()
    {
        var diagnostic = new HostedDatabaseDiagnosticResult(true, true, true, 120, "");
        Assert.Throws<InvalidOperationException>(() => MigrationCommand.ValidateGeminiIncrementalHostedInstall(
            true, "Host=db.example.test;Database=bliss;SSL Mode=VerifyFull", diagnostic, "db.example.test", "bliss", null));
    }

    // Separate database instead of a schema in the shared CI database. Parallel
    // fixtures can drop unrelated relations while pg_indexes evaluates catalog
    // definitions; isolate this installer rehearsal without changing production SQL.
    private sealed class Schema : IAsyncDisposable
    {
        private readonly string _admin;
        private readonly string _name = "econ_ref_" + Guid.NewGuid().ToString("N");
        public string Connection { get; }

        private Schema(string admin)
        {
            _admin = admin;
            Connection = new NpgsqlConnectionStringBuilder(admin) { Database = _name, SearchPath = "public", Pooling = false }.ConnectionString;
        }

        public static async Task<Schema?> CreateAsync(bool withTables = true)
        {
            var admin = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION");
            if (string.IsNullOrWhiteSpace(admin))
            {
                Assert.False(string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase),
                    "BLISS_TEST_POSTGRES_CONNECTION must be configured for CI PostgreSQL coverage.");
                return null;
            }
            var builder = new NpgsqlConnectionStringBuilder(admin);
            var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
            if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
                throw new InvalidOperationException("Reference installer tests require a loopback campaign_test or bliss_ci fixture.");
            var schema = new Schema(admin);
            await using (var connection = new NpgsqlConnection(admin))
            {
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{schema._name}\"", connection);
                await create.ExecuteNonQueryAsync();
            }
            try
            {
                if (withTables)
                {
                    await using var db = new BlissDbContext(new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(schema.Connection).Options);
                    await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
                }
                return schema;
            }
            catch
            {
                await schema.DisposeAsync();
                throw;
            }
        }

        public async Task<int> ExecAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(Connection);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteNonQueryAsync();
        }

        public async Task<List<string>> MarketsAsync()
        {
            await using var connection = new NpgsqlConnection(Connection);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT \"Id\"::text||'|'||\"CountryCode\"||'|'||coalesce(\"CityName\",'')||'|'||coalesce(\"MetroName\",'')||'|'||\"MarketCode\"||'|'||\"CurrencyCode\"||'|'||\"IsActive\"::text FROM \"GeographicMarkets\" ORDER BY \"MarketCode\"",
                connection);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
            return rows;
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(_admin);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static readonly string ExpectedRow =
        $"{EconomicsReferenceMarketInstaller.MarketId}|PH|Tangub City||PH-TANGUB-CITY|PHP|true";
    private const string OtherMarket = """
        INSERT INTO "GeographicMarkets" ("Id","CountryCode","CityName","MetroName","MarketCode","CurrencyCode","IsActive","CreatedAt")
        VALUES ('00000000-0000-4000-8000-0000000000aa','MY','Kuala Lumpur',NULL,'MY-KUALA-LUMPUR','MYR',TRUE,now())
        """;

    [Fact]
    public async Task Inserts_exactly_one_row_once_and_preserves_existing_rows()
    {
        await using var schema = await Schema.CreateAsync();
        if (schema is null) return;
        await schema.ExecAsync(OtherMarket);
        Assert.Equal(EconomicsReferenceMarketInstaller.Outcome.Inserted, await EconomicsReferenceMarketInstaller.ApplyOnceAsync(schema.Connection));
        Assert.Equal(EconomicsReferenceMarketInstaller.Outcome.AlreadyPresentVerified, await EconomicsReferenceMarketInstaller.ApplyOnceAsync(schema.Connection));
        var rows = await schema.MarketsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(ExpectedRow, rows);
        Assert.Contains(rows, r => r.Contains("|MY-KUALA-LUMPUR|MYR|"));   // existing row untouched
    }

    [Theory]
    [InlineData("'00000000-0000-4000-8000-0000000000bb','PH','Tangub City',NULL,'PH-TANGUB-CITY','USD'")]   // same code, other currency
    [InlineData("'00000000-0000-4000-8000-0000000000bb','PH','Tangub',NULL,'PH-TANGUB-CITY','PHP'")]       // same code, other city
    [InlineData("'a1fa0215-ec01-4000-8000-0000000000a1','PH','Tangub City',NULL,'PH-TANGUB','PHP'")]      // same id, other code
    public async Task A_conflicting_row_refuses_and_nothing_changes(string values)
    {
        await using var schema = await Schema.CreateAsync();
        if (schema is null) return;
        await schema.ExecAsync($"INSERT INTO \"GeographicMarkets\" (\"Id\",\"CountryCode\",\"CityName\",\"MetroName\",\"MarketCode\",\"CurrencyCode\",\"IsActive\",\"CreatedAt\") VALUES ({values},TRUE,now())");
        var before = await schema.MarketsAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => EconomicsReferenceMarketInstaller.ApplyOnceAsync(schema.Connection));
        Assert.Equal(before, await schema.MarketsAsync());
    }

    [Fact]
    public async Task An_inactive_copy_is_a_conflict_not_a_match()
    {
        await using var schema = await Schema.CreateAsync();
        if (schema is null) return;
        Assert.Equal(EconomicsReferenceMarketInstaller.Outcome.Inserted, await EconomicsReferenceMarketInstaller.ApplyOnceAsync(schema.Connection));
        await schema.ExecAsync("UPDATE \"GeographicMarkets\" SET \"IsActive\" = FALSE");
        await Assert.ThrowsAsync<InvalidOperationException>(() => EconomicsReferenceMarketInstaller.ApplyOnceAsync(schema.Connection));
    }

    [Fact]
    public async Task A_database_without_the_expected_table_shape_refuses()
    {
        await using var schema = await Schema.CreateAsync(withTables: false);
        if (schema is null) return;
        await schema.ExecAsync("CREATE TABLE \"GeographicMarkets\" (\"Id\" uuid PRIMARY KEY, \"MarketCode\" text)");
        await Assert.ThrowsAsync<InvalidOperationException>(() => EconomicsReferenceMarketInstaller.ApplyOnceAsync(schema.Connection));
        Assert.Equal(0, await schema.ExecAsync("DELETE FROM \"GeographicMarkets\""));   // nothing was inserted
    }

    [Fact]
    public async Task Concurrent_runs_insert_once()
    {
        await using var schema = await Schema.CreateAsync();
        if (schema is null) return;
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => EconomicsReferenceMarketInstaller.ApplyOnceAsync(schema.Connection))));
        Assert.Single(outcomes, x => x == EconomicsReferenceMarketInstaller.Outcome.Inserted);
        Assert.Equal(3, outcomes.Count(x => x == EconomicsReferenceMarketInstaller.Outcome.AlreadyPresentVerified));
        Assert.Equal(new[] { ExpectedRow }, await schema.MarketsAsync());
    }
}
