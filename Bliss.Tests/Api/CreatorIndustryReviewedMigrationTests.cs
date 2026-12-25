using Bliss.Api.Runtime;

namespace Bliss.Tests.Api;

public sealed class CreatorIndustryReviewedMigrationTests
{
    private const string U = CreatorIndustryReviewedMigration.MigrationId;

    [Fact]
    public void Exact_commands_only()
    {
        var apply = MigrationCommand.CreatorIndustryReviewedArgument;
        var rollback = MigrationCommand.CreatorIndustryReviewedRollbackArgument;
        Assert.True(MigrationCommand.CreatorIndustryReviewedRequested(["--migrate", apply]));
        Assert.True(MigrationCommand.CreatorIndustryReviewedRollbackRequested([rollback, "--migrate"]));
        Assert.False(MigrationCommand.CreatorIndustryReviewedRequested([apply]));
        Assert.False(MigrationCommand.CreatorIndustryReviewedRequested(["--migrate", apply, rollback]));
        Assert.False(MigrationCommand.CreatorIndustryReviewedRollbackRequested(["--migrate", apply]));
        Assert.False(MigrationCommand.CreatorIndustryReviewedRequested(["--migrate", MigrationCommand.CreatorIndustryIncrementalArgument]));
    }

    [Fact]
    public void Only_the_industry_migration_may_be_pending()
    {
        string[] known = ["a", U, "b", "c"];
        Assert.Equal(CreatorIndustryReviewedMigration.HistoryState.Pending, CreatorIndustryReviewedMigration.Classify(known, ["a", "b", "c"]));
        Assert.Equal(CreatorIndustryReviewedMigration.HistoryState.Installed, CreatorIndustryReviewedMigration.Classify(known, known));
        Assert.Equal(CreatorIndustryReviewedMigration.HistoryState.Refused, CreatorIndustryReviewedMigration.Classify(known, ["a", "b"]));       // c also pending
        Assert.Equal(CreatorIndustryReviewedMigration.HistoryState.Refused, CreatorIndustryReviewedMigration.Classify(known, ["a", U, "b"]));    // other pending
        Assert.Equal(CreatorIndustryReviewedMigration.HistoryState.Refused, CreatorIndustryReviewedMigration.Classify(known, [.. known, "x"])); // unknown applied
        Assert.Equal(CreatorIndustryReviewedMigration.HistoryState.Refused, CreatorIndustryReviewedMigration.Classify(known, ["a", "a", "b", "c"]));
        Assert.Equal(CreatorIndustryReviewedMigration.HistoryState.Refused, CreatorIndustryReviewedMigration.Classify(["a", "b"], ["a"]));
    }

    [Fact]
    public void Postcondition_is_the_exact_single_row_delta()
    {
        string[] known = ["a", U, "b"];
        Assert.True(CreatorIndustryReviewedMigration.PostconditionHolds(known, ["a", "b"], ["a", "b", U], applied: true));
        Assert.True(CreatorIndustryReviewedMigration.PostconditionHolds(known, ["a", "b", U], ["a", "b"], applied: false));
        Assert.False(CreatorIndustryReviewedMigration.PostconditionHolds(known, ["a", "b"], ["a", "b"], applied: true));
        Assert.False(CreatorIndustryReviewedMigration.PostconditionHolds(known, ["a", "b"], ["a", U], applied: true));
    }

    [Fact]
    public void Rollback_locks_before_its_emptiness_check_and_mirrors_the_reviewed_down()
    {
        var sql = CreatorIndustryReviewedMigration.RollbackSql;
        Assert.True(sql.IndexOf("ACCESS EXCLUSIVE", StringComparison.Ordinal) < sql.IndexOf("IF EXISTS", StringComparison.Ordinal));
        Assert.Contains("cannot be dropped", sql);
        Assert.DoesNotContain("TRUNCATE", sql);
        Assert.DoesNotContain("DELETE FROM \"CreatorIndustryEvidence\"", sql);
    }
}
