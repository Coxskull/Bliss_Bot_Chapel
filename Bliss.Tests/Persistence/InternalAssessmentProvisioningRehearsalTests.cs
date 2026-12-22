using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-015 T02: rehearses the in-process provisioning command on a SEPARATE disposable PostgreSQL database migrated with the
// real migration chain (serializable transaction, idempotence, ambiguity refusal). Never accepts any other connection.
public sealed class InternalAssessmentProvisioningRehearsalTests
{
    private const string DisposableConnection =
        "Host=127.0.0.1;Port=5432;Database=bliss_initial_migration_ci;Username=postgres;Password=postgres";

    [InitialMigrationPostgresFact]
    public async Task Apply_is_transactional_idempotent_and_refuses_ambiguous_internal_markers_on_postgres()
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
        var config = new ConfigurationBuilder().Build();
        async Task<InternalAssessmentProvisioning.Receipt> Run(string mode)
        {
            await using var db = new BlissDbContext(options);
            return await InternalAssessmentProvisioning.RunAsync(db, mode, config,
                async ct => (await db.Database.GetPendingMigrationsAsync(ct)).ToList(),
                ct => InternalAssessmentProvisioning.MissingSchemaContract(db, ct), CancellationToken.None);
        }
        // Not migrated: refused before any read or write.
        Assert.Equal("REFUSED_MIGRATIONS_NOT_CURRENT", (await Run("APPLY")).Outcome);
        // The hosted production shape: everything applied except the reviewed-unrelated CreatorIndustryEvidence.
        await using (var db = new BlissDbContext(options))
            await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db)
                .MigrateAsync("20261204170000_GeminiMcpConsumedCodes");
        var production = await Run("INSPECT");
        Assert.Equal(("INSPECT_ABSENT", "PRESENT", true), (production.Outcome, production.SchemaContract, production.PendingUnrelatedToT02Only));
        Assert.Equal(["20261205010000_CreatorIndustryEvidence", "20261211060000_CustomQuotePersistence", "20261211120000_CustomQuotePayments",
                "20261212030000_CustomQuoteProduction"],
            production.PendingMigrations);
        await using (var db = new BlissDbContext(options)) await db.Database.MigrateAsync();

        var inspected = await Run("INSPECT");
        Assert.Equal(("INSPECT_ABSENT", true, "PRESENT"), (inspected.Outcome, inspected.MigrationsCurrent, inspected.SchemaContract));
        var created = await Run("APPLY");
        Assert.Equal(("CREATED", true, true), (created.Outcome, created.Created, created.MigrationsCurrent));
        Assert.Equal("INTERNAL_ASSESSMENT", created.WorkspaceStatus);
        var again = await Run("APPLY");
        Assert.Equal(("ALREADY_PRESENT_VERIFIED", false), (again.Outcome, again.Created));
        Assert.Equal("INSPECT_PRESENT_VERIFIED", (await Run("INSPECT")).Outcome);
        await using (var db = new BlissDbContext(options))
        {
            Assert.Equal(1, await db.WeddingPlannerWorkspaces.CountAsync());
            Assert.Equal(1, await db.WeddingPlannerAuditEvents.CountAsync(x => x.WorkspaceId == InternalAssessmentProvisioning.WorkspaceId && x.Action == "WORKSPACE_OPENED"));
            // A second internal-marked workspace makes the state ambiguous: never another creation, reported as such.
            var other = new Advertiser { Id = Guid.NewGuid(), Name = "Alpha Internal Sandbox", CreatedAt = DateTime.UtcNow };
            db.Advertisers.Add(other);
            db.WeddingPlannerWorkspaces.Add(new WeddingPlannerWorkspace { Id = Guid.NewGuid(), AdvertiserId = other.Id, SourceSystem = "STAFF", IdempotencyKey = "x",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var ambiguous = await Run("APPLY");
        Assert.Equal("REFUSED_AMBIGUOUS_OR_CONFLICTING", ambiguous.Outcome);
        Assert.Equal(2, ambiguous.InternalCandidates.Count);
        await using (var db = new BlissDbContext(options)) Assert.Equal(2, await db.WeddingPlannerWorkspaces.CountAsync());
    }
}
