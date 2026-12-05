using Bliss.Api.Runtime;

namespace Bliss.Tests.Api;

public sealed class CreatorIndustryIncrementalMigrationTests
{
    [Fact]
    public void Exact_command_only()
    {
        var flag = MigrationCommand.CreatorIndustryIncrementalArgument;
        Assert.True(MigrationCommand.CreatorIndustryIncrementalRequested(["--migrate", flag]));
        Assert.True(MigrationCommand.CreatorIndustryIncrementalRequested([flag, "--migrate"]));
        Assert.False(MigrationCommand.CreatorIndustryIncrementalRequested([flag]));
        Assert.False(MigrationCommand.CreatorIndustryIncrementalRequested(["--migrate", flag, "--extra"]));
        Assert.False(MigrationCommand.CreatorIndustryIncrementalRequested(["--migrate", MigrationCommand.GeminiIncrementalArgument]));
    }

    [Fact]
    public void Requires_exact_prior_or_complete_migration_history()
    {
        var industry = MigrationCommand.CreatorIndustryMigrationId;
        string[] known = ["prior1", "prior2", industry];
        Assert.True(CreatorIndustryIncrementalMigration.IsExactHistory(known, ["prior1", "prior2"], false));
        Assert.True(CreatorIndustryIncrementalMigration.IsExactHistory(known, known, true));
        Assert.False(CreatorIndustryIncrementalMigration.IsExactHistory(known, ["prior2"], false));
        Assert.False(CreatorIndustryIncrementalMigration.IsExactHistory(known, ["prior1", "prior2", "extra"], false));
        Assert.False(CreatorIndustryIncrementalMigration.IsExactHistory(known, ["prior1", "prior2"], true));
        Assert.False(CreatorIndustryIncrementalMigration.IsExactHistory([..known, "future"], known, false));
        Assert.False(CreatorIndustryIncrementalMigration.IsExactHistory([], [], false));
    }
}
