using Bliss.Api.Runtime;
using H = Bliss.Api.Runtime.CustomQuoteIncrementalMigration.HistoryState;

namespace Bliss.Tests.Api;

// Issue #891: the one-migration custom-quote runner's exact invocation and history classification.
public sealed class CustomQuoteIncrementalMigrationTests
{
    private const string Q = CustomQuoteIncrementalMigration.MigrationId;
    private const string U = CustomQuoteIncrementalMigration.ToleratedPendingId;

    [Fact]
    public void Exact_commands_only()
    {
        var apply = MigrationCommand.CustomQuoteIncrementalArgument;
        var rollback = MigrationCommand.CustomQuoteRollbackArgument;
        Assert.True(MigrationCommand.CustomQuoteIncrementalRequested(["--migrate", apply]));
        Assert.True(MigrationCommand.CustomQuoteIncrementalRequested([apply, "--migrate"]));
        Assert.False(MigrationCommand.CustomQuoteIncrementalRequested([apply]));
        Assert.False(MigrationCommand.CustomQuoteIncrementalRequested(["--migrate", apply, "--extra"]));
        Assert.False(MigrationCommand.CustomQuoteIncrementalRequested(["--migrate", rollback]));
        Assert.True(MigrationCommand.CustomQuoteRollbackRequested(["--migrate", rollback]));
        Assert.False(MigrationCommand.CustomQuoteRollbackRequested(["--migrate", apply]));
        Assert.False(MigrationCommand.CustomQuoteRollbackRequested([rollback]));
    }

    [Fact]
    public void Real_migration_ids_are_the_reviewed_pair()
    {
        Assert.Equal("20261211060000_CustomQuotePersistence", Q);
        Assert.Equal("20261205010000_CreatorIndustryEvidence", U);
    }

    [Fact]
    public void Only_this_migration_or_it_plus_the_tolerated_one_may_be_pending()
    {
        string[] known = ["p1", "p2", U, Q];
        Assert.Equal(H.Pending, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2"]));          // production today
        Assert.Equal(H.Pending, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", U]));
        Assert.Equal(H.Installed, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", Q]));     // after this runner
        Assert.Equal(H.Installed, CustomQuoteIncrementalMigration.Classify(known, known));
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1"]));                // another pending ID
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p2", U]));
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", "unknown"])); // unknown applied ID
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p1", "p2"]));    // duplicate
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify([..known, "future"], ["p1", "p2"]));
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(["p1", U], ["p1"]));            // not known to this build
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify([], []));
    }

    [Fact]
    public void Postcondition_requires_exactly_this_id_added_or_removed()
    {
        string[] known = ["p1", "p2", U, Q];
        string[] before = ["p1", "p2"];
        Assert.True(CustomQuoteIncrementalMigration.PostconditionHolds(known, before, ["p1", "p2", Q], applied: true));
        Assert.False(CustomQuoteIncrementalMigration.PostconditionHolds(known, before, ["p1", "p2", U, Q], applied: true));   // unrelated one applied
        Assert.False(CustomQuoteIncrementalMigration.PostconditionHolds(known, before, ["p1", "p2"], applied: true));
        Assert.False(CustomQuoteIncrementalMigration.PostconditionHolds(known, before, ["p1", Q], applied: true));
        Assert.True(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q], ["p1", "p2"], applied: false));
        Assert.False(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q], ["p1", "p2", Q], applied: false));
    }

    [Fact]
    public void Product_version_has_no_build_metadata()
    {
        var version = CustomQuoteIncrementalMigration.EfProductVersion();
        Assert.Matches(@"\A10\.\d+\.\d+", version);
        Assert.DoesNotContain("+", version);
    }
}
