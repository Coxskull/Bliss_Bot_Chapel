using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-015 T02: rehearses scripts/t02-internal-assessment/{provision,verify,rollback}.sql on a SEPARATE disposable database
// built from the exact exported idempotent migration SQL. Never accepts any connection but the CI loopback fixture.
public sealed class InternalAssessmentProvisioningRehearsalTests
{
    private const string DisposableConnection =
        "Host=127.0.0.1;Port=5432;Database=bliss_initial_migration_ci;Username=postgres;Password=postgres";
    private const string Workspace = "a1fa0215-0002-4000-8000-00000000b001", Advertiser = "a1fa0215-0002-4000-8000-00000000a001";

    private static string Script(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "scripts", "t02-internal-assessment", name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(name);
    }

    private static async Task Exec(string connection, string sql)
    {
        // A fresh connection per run: a failed script leaves nothing behind (the server rolls the transaction back on close).
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        await using var command = c.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> Count(string connection, string sql)
    {
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        await using var command = c.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [InitialMigrationPostgresFact]
    public async Task Provisioning_is_idempotent_conflict_safe_verifiable_and_rolls_back_only_without_dependents()
    {
        var configured = Environment.GetEnvironmentVariable("BLISS_INITIAL_MIGRATION_CI");
        Assert.Equal(DisposableConnection, configured);
        await using (var admin = new NpgsqlConnection(configured))
        {
            await admin.OpenAsync();
            foreach (var statement in new[] { "DROP DATABASE IF EXISTS bliss_t02_provision_ci", "CREATE DATABASE bliss_t02_provision_ci" })
            {
                await using var create = admin.CreateCommand();
                create.CommandText = statement; // database DDL cannot share a transaction block
                await create.ExecuteNonQueryAsync();
            }
        }
        var target = new NpgsqlConnectionStringBuilder(configured) { Database = "bliss_t02_provision_ci" }.ConnectionString;
        var options = new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(target).Options;
        await using (var db = new BlissDbContext(options))
            await Exec(target, db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent));

        var provision = Script("provision.sql");
        string Rows(string table, string where) => $"SELECT count(*) FROM \"{table}\" WHERE {where}";

        // A pre-existing advertiser with the internal name but another id is never adopted; nothing is written.
        await Exec(target, $"INSERT INTO \"Advertisers\" (\"Id\",\"Name\",\"CreatedAt\") VALUES ('{Guid.NewGuid()}','ALPHA INTERNAL - ACADEMY ASSESSMENT (NOT A CUSTOMER)',now())");
        var conflict = await Assert.ThrowsAsync<PostgresException>(() => Exec(target, provision));
        Assert.Contains("T02_PROVISION_ADVERTISER_NAME_CONFLICT", conflict.MessageText);
        Assert.Equal(0, await Count(target, Rows("WeddingPlannerWorkspaces", "true")));
        await Exec(target, "DELETE FROM \"Advertisers\"");

        // Twice: exactly one advertiser, workspace and opening audit event.
        await Exec(target, provision);
        await Exec(target, provision);
        Assert.Equal(1, await Count(target, Rows("Advertisers", "true")));
        Assert.Equal(1, await Count(target, Rows("WeddingPlannerWorkspaces", $"\"Id\"='{Workspace}' AND \"AdvertiserId\"='{Advertiser}' AND \"Status\"='ACTIVE' AND \"IsPrimary\"")));
        Assert.Equal(1, await Count(target, Rows("WeddingPlannerAuditEvents", $"\"WorkspaceId\"='{Workspace}' AND \"Action\"='WORKSPACE_OPENED'")));
        Assert.Equal(0, await Count(target, Rows("WeddingPlannerBrandDna", "true")));

        // The canonical model reads it like any staff-opened workspace.
        await using (var db = new BlissDbContext(options))
        {
            var row = await db.WeddingPlannerWorkspaces.AsNoTracking().Include(x => x.Advertiser).SingleAsync();
            Assert.Equal((Guid.Parse(Workspace), "ACTIVE", "ALPHA_INTERNAL_ASSESSMENT"), (row.Id, row.Status, row.SourceSystem));
            Assert.Null(row.Advertiser.Website);
            Assert.Null(row.Advertiser.CountryCode);
        }

        // Verification query: identifiers and statuses only.
        await using (var c = new NpgsqlConnection(target))
        {
            await c.OpenAsync();
            await using var command = c.CreateCommand();
            command.CommandText = Script("verify.sql");
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(Guid.Parse(Workspace), reader.GetGuid(reader.GetOrdinal("workspace_id")));
            Assert.True(reader.GetBoolean(reader.GetOrdinal("internal_name")));
            Assert.True(reader.GetBoolean(reader.GetOrdinal("no_contact_data")));
            Assert.Equal(1, reader.GetInt64(reader.GetOrdinal("opened_events")));
            Assert.True(reader.IsDBNull(reader.GetOrdinal("latest_brand_dna_status")));
            Assert.False(await reader.ReadAsync());
        }

        // A tampered row is never silently accepted on re-run.
        await Exec(target, $"UPDATE \"Advertisers\" SET \"Website\"='https://example.test' WHERE \"Id\"='{Advertiser}'");
        Assert.Contains("T02_PROVISION_ADVERTISER_ID_CONFLICT", (await Assert.ThrowsAsync<PostgresException>(() => Exec(target, provision))).MessageText);
        await Exec(target, $"UPDATE \"Advertisers\" SET \"Website\"=NULL WHERE \"Id\"='{Advertiser}'");

        // Rollback removes only the untouched provisioning, and refuses once any other record references it.
        var rollback = Script("rollback.sql");
        await Exec(target, rollback);
        Assert.Equal(0, await Count(target, Rows("WeddingPlannerWorkspaces", "true")));
        Assert.Equal(0, await Count(target, Rows("Advertisers", "true")));
        Assert.Equal(0, await Count(target, Rows("WeddingPlannerAuditEvents", "true")));
        await Exec(target, provision);
        await Exec(target, $"INSERT INTO \"WeddingPlannerAuditEvents\" (\"Id\",\"AdvertiserId\",\"WorkspaceId\",\"Action\",\"ActorType\",\"ActorLabel\",\"Outcome\",\"OccurredAt\") " +
            $"VALUES ('{Guid.NewGuid()}','{Advertiser}','{Workspace}','BRAND_DNA_SAVED','OPERATOR','staff','CREATED',now())");
        Assert.Contains("T02_ROLLBACK_REFUSED_DEPENDENT_RECORDS", (await Assert.ThrowsAsync<PostgresException>(() => Exec(target, rollback))).MessageText);
        Assert.Equal(1, await Count(target, Rows("WeddingPlannerWorkspaces", "true")));
    }
}
