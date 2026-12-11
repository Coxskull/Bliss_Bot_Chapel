using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// AGM-015 T02: in-process one-shot provisioning (INSPECT / APPLY) and the commercial isolation of the internal workspace.
public sealed class InternalAssessmentProvisioningTests
{
    private static BlissDbContext Db(string name) => new(new DbContextOptionsBuilder<BlissDbContext>().UseInMemoryDatabase(name)
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options);
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();
    private static Task<InternalAssessmentProvisioning.Receipt> Run(BlissDbContext db, string? mode, IConfiguration? config = null, bool migrated = true,
        string[]? pending = null, string[]? missing = null) =>
        InternalAssessmentProvisioning.RunAsync(db, mode, config ?? Config(),
            _ => Task.FromResult<IReadOnlyList<string>>(pending ?? (migrated ? [] : ["29990101000000_SomethingThatTouchesT02"])),
            _ => Task.FromResult<IReadOnlyList<string>>(missing ?? []), CancellationToken.None);

    private static async Task Customer(BlissDbContext db)
    {
        var advertiser = new Advertiser { Id = Guid.NewGuid(), Name = "Real Customer Pharmacy", Website = "https://customer.example", CreatedAt = DateTime.UtcNow };
        db.Advertisers.Add(advertiser);
        db.WeddingPlannerWorkspaces.Add(new WeddingPlannerWorkspace { Id = Guid.NewGuid(), AdvertiserId = advertiser.Id, SourceSystem = "BLISS", IdempotencyKey = "c",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Inspect_never_writes_and_apply_creates_exactly_one_internal_workspace_then_reverifies()
    {
        await using var db = Db(Guid.NewGuid().ToString());
        await Customer(db);
        var inspect = await Run(db, "INSPECT");
        Assert.Equal(("INSPECT", "INSPECT_ABSENT", "NOT_PINNED"), (inspect.Mode, inspect.Outcome, inspect.Target));
        Assert.Equal((1, 1), (inspect.Workspaces, inspect.Advertisers));
        Assert.Empty(inspect.InternalCandidates); // the customer is never an internal candidate
        Assert.Equal(1, await db.WeddingPlannerWorkspaces.CountAsync());

        var apply = await Run(db, "APPLY");
        Assert.Equal(("CREATED", true, "INTERNAL_ASSESSMENT"), (apply.Outcome, apply.Created, apply.WorkspaceStatus));
        var only = Assert.Single(apply.InternalCandidates);
        Assert.True(only.IsProvisioned);
        Assert.Equal(InternalAssessmentProvisioning.WorkspaceId, only.WorkspaceId);
        db.ChangeTracker.Clear();
        var ws = await db.WeddingPlannerWorkspaces.Include(x => x.Advertiser).SingleAsync(x => x.Id == InternalAssessmentProvisioning.WorkspaceId);
        Assert.Equal(("INTERNAL_ASSESSMENT", true, null, null), (ws.Status, ws.IsPrimary, ws.Advertiser.Website, ws.Advertiser.CountryCode));
        Assert.Single(await db.WeddingPlannerAuditEvents.Where(x => x.WorkspaceId == ws.Id && x.Action == "WORKSPACE_OPENED").ToListAsync());

        // Repeated boots: nothing more is written.
        Assert.Equal("ALREADY_PRESENT_VERIFIED", (await Run(db, "APPLY")).Outcome);
        Assert.Equal("INSPECT_PRESENT_VERIFIED", (await Run(db, "INSPECT")).Outcome);
        Assert.Equal(2, await db.WeddingPlannerWorkspaces.CountAsync());
        Assert.Equal(1, await db.WeddingPlannerAuditEvents.CountAsync());
        // The customer row is untouched.
        Assert.Equal("ACTIVE", (await db.WeddingPlannerWorkspaces.SingleAsync(x => x.Id != ws.Id)).Status);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("")]
    [InlineData("PROVISION")]
    public async Task Invalid_modes_are_refused_without_reading(string mode)
    {
        await using var db = Db(Guid.NewGuid().ToString());
        var receipt = await Run(db, mode);
        Assert.Equal(("INVALID", "REFUSED_INVALID_MODE"), (receipt.Mode, receipt.Outcome));
    }

    [Fact]
    public async Task Wrong_target_unmigrated_database_and_conflicting_activation_are_refused()
    {
        await using var db = Db(Guid.NewGuid().ToString());
        Assert.Equal("REFUSED_WRONG_TARGET", (await Run(db, "APPLY", Config(("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST", "db.example")))).Outcome);
        Assert.Equal("REFUSED_MIGRATIONS_NOT_CURRENT", (await Run(db, "APPLY", migrated: false)).Outcome);
        var conflict = await Run(db, "APPLY", Config((FactoryArtworkCustody.WorkspaceSetting, Guid.NewGuid().ToString("D"))));
        Assert.Equal(("REFUSED_CONFIGURED_WORKSPACE_CONFLICT", "OTHER_OR_INVALID"), (conflict.Outcome, conflict.ConfiguredWorkspace));
        Assert.Equal(0, await db.WeddingPlannerWorkspaces.CountAsync());
        // Activation already pointing at the provisioned workspace is fine (and is never set by the command).
        Assert.Equal("MATCHES_PROVISIONED", (await Run(db, "INSPECT",
            Config((FactoryArtworkCustody.WorkspaceSetting, InternalAssessmentProvisioning.WorkspaceId.ToString("D"))))).ConfiguredWorkspace);
    }

    [Fact]
    public async Task Any_other_internal_marker_or_a_tampered_fixed_row_blocks_creation()
    {
        await using var db = Db(Guid.NewGuid().ToString());
        var other = new Advertiser { Id = Guid.NewGuid(), Name = "ALPHA INTERNAL demo", CreatedAt = DateTime.UtcNow };
        db.Advertisers.Add(other);
        db.WeddingPlannerWorkspaces.Add(new WeddingPlannerWorkspace { Id = Guid.NewGuid(), AdvertiserId = other.Id, SourceSystem = "STAFF", IdempotencyKey = "k",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var receipt = await Run(db, "APPLY");
        Assert.Equal("REFUSED_AMBIGUOUS_OR_CONFLICTING", receipt.Outcome);
        Assert.False(Assert.Single(receipt.InternalCandidates).IsProvisioned);
        Assert.Equal(1, await db.WeddingPlannerWorkspaces.CountAsync());

        await using var tampered = Db(Guid.NewGuid().ToString());
        tampered.Advertisers.Add(new Advertiser { Id = InternalAssessmentProvisioning.AdvertiserId, Name = "Someone Else", CreatedAt = DateTime.UtcNow });
        await tampered.SaveChangesAsync();
        Assert.Equal("REFUSED_AMBIGUOUS_OR_CONFLICTING", (await Run(tampered, "APPLY")).Outcome);
        Assert.Equal(0, await tampered.WeddingPlannerWorkspaces.CountAsync());
    }

    [Fact]
    public async Task The_internal_workspace_cannot_enter_paid_image_consent_creative_approval_or_factory_custody_as_commercial()
    {
        await using var db = Db(Guid.NewGuid().ToString());
        await Run(db, "APPLY");
        db.ChangeTracker.Clear();
        var ws = InternalAssessmentProvisioning.WorkspaceId;
        // Paid provider image consent requires an ACTIVE primary workspace.
        var brief = new AcademyProductionBrief { Id = Guid.NewGuid(), WorkspaceId = ws, BrandDnaId = Guid.NewGuid(), Family = "pharmacy", IdempotencyKey = "campaign" };
        db.AcademyProductionBriefs.Add(brief);
        await db.SaveChangesAsync();
        Assert.Null(await CampaignImageAuthorization.Current(db, ws, brief.Id, CancellationToken.None));
        // Commercial creative approvals are refused.
        var approval = new CreativeApprovalService(db);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => approval.DecideAsync(ws, "Ad", "APPROVE", "OPERATOR", "k", CancellationToken.None));
        Assert.Contains("active commercial workspace", error.Message);
        // Factory custody recognises it as internal; an ACTIVE (commercial) workspace is never internal.
        Assert.True(await FactoryArtworkCustody.IsInternalWorkspace(db, ws, CancellationToken.None));
        await Customer(db);
        var customer = await db.WeddingPlannerWorkspaces.Where(x => x.Id != ws).Select(x => x.Id).SingleAsync();
        Assert.False(await FactoryArtworkCustody.IsInternalWorkspace(db, customer, CancellationToken.None));
    }

    [Fact]
    public async Task Only_reviewed_unrelated_pending_migrations_with_the_exact_t02_schema_contract_present_may_proceed()
    {
        await using var db = Db(Guid.NewGuid().ToString());
        // The production case: CreatorIndustryEvidence pending, T02 contract present -> preflight proceeds and reports it.
        var inspect = await Run(db, "INSPECT", pending: ["20261205010000_CreatorIndustryEvidence"]);
        Assert.Equal("INSPECT_ABSENT", inspect.Outcome);
        Assert.Equal((false, true, "PRESENT"), (inspect.MigrationsCurrent, inspect.PendingUnrelatedToT02Only, inspect.SchemaContract));
        Assert.Equal(["20261205010000_CreatorIndustryEvidence"], inspect.PendingMigrations);
        Assert.Equal("CREATED", (await Run(db, "APPLY", pending: ["20261205010000_CreatorIndustryEvidence"])).Outcome);

        // Any other pending migration refuses, and the receipt names every pending ID.
        var other = await Run(db, "APPLY", pending: ["20261205010000_CreatorIndustryEvidence", "20261210000000_Unreviewed"]);
        Assert.Equal(("REFUSED_MIGRATIONS_NOT_CURRENT", false), (other.Outcome, other.PendingUnrelatedToT02Only));
        Assert.Equal(["20261205010000_CreatorIndustryEvidence", "20261210000000_Unreviewed"], other.PendingMigrations);
        // A missing contract column refuses even with nothing pending.
        var missing = await Run(db, "APPLY", missing: ["WeddingPlannerWorkspaces.Status"]);
        Assert.Equal(("REFUSED_SCHEMA_CONTRACT_MISSING", "MISSING"), (missing.Outcome, missing.SchemaContract));
        Assert.Equal(["WeddingPlannerWorkspaces.Status"], missing.SchemaContractMissing);
    }

    [Fact]
    public void Every_allowlisted_pending_migration_touches_no_t02_contract_table()
    {
        var sql = new Dictionary<string, string> { ["20261205010000_CreatorIndustryEvidence"] = Bliss.Infrastructure.Migrations.CreatorIndustryEvidence.UpSql,
            ["20261211060000_CustomQuotePersistence"] = Bliss.Infrastructure.Migrations.CustomQuotePersistence.UpSql,
            ["20261211120000_CustomQuotePayments"] = Bliss.Infrastructure.Migrations.CustomQuotePayments.UpSql,
            ["20261212030000_CustomQuoteProduction"] = Bliss.Infrastructure.Migrations.CustomQuoteProduction.UpSql };
        Assert.Equal(InternalAssessmentProvisioning.UnrelatedPendingMigrations.Order(), sql.Keys.Order());
        foreach (var (id, text) in sql)
            foreach (var table in InternalAssessmentProvisioning.SchemaContractColumns.Keys)
                Assert.False(text.Contains("\"" + table + "\"", StringComparison.Ordinal), $"{id} touches {table}");
        Assert.Contains("20261205010000_CreatorIndustryEvidence", File.ReadAllText(FindMigration("20261205010000_CreatorIndustryEvidence.cs")));
        Assert.Contains("20261211060000_CustomQuotePersistence", File.ReadAllText(FindMigration("20261211060000_CustomQuotePersistence.cs")));
        Assert.Contains("20261211120000_CustomQuotePayments", File.ReadAllText(FindMigration("20261211120000_CustomQuotePayments.cs")));
        Assert.Contains("20261212030000_CustomQuoteProduction", File.ReadAllText(FindMigration("20261212030000_CustomQuoteProduction.cs")));
    }

    private static string FindMigration(string file)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "Bliss.Infrastructure", "Migrations", file);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(file);
    }
}
