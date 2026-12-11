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

    private const string P = CustomQuoteIncrementalMigration.PaymentsMigrationId;
    private const string O = CustomQuoteIncrementalMigration.ProductionMigrationId;

    [Fact]
    public void Real_migration_ids_are_the_reviewed_steps()
    {
        Assert.Equal("20261211060000_CustomQuotePersistence", Q);
        Assert.Equal("20261211120000_CustomQuotePayments", P);
        Assert.Equal("20261212030000_CustomQuoteProduction", O);
        Assert.Equal([Q, P, O], CustomQuoteIncrementalMigration.Steps);
        Assert.Equal("20261205010000_CreatorIndustryEvidence", U);
    }

    [Fact]
    public void Steps_apply_in_order_and_only_with_the_tolerated_unrelated_migration_pending()
    {
        string[] known = ["p1", "p2", U, Q, P, O];
        Assert.Equal(H.Pending, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2"]));             // production before stage 2
        Assert.Equal(H.Pending, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", Q]));          // production today
        Assert.Equal(H.Pending, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", U, Q]));
        Assert.Equal(H.Pending, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", Q, P]));
        Assert.Equal(H.Installed, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", Q, P, O]));
        Assert.Equal(H.Installed, CustomQuoteIncrementalMigration.Classify(known, known));
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", P]));          // P before Q
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", Q, O]));       // O before P
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", O]));          // O alone
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1", Q]));                // another pending ID
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p2", Q, "unknown"]));
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(known, ["p1", "p1", "p2"]));
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify([..known, "future"], ["p1", "p2", Q]));
        Assert.Equal(H.Refused, CustomQuoteIncrementalMigration.Classify(["p1", U, Q, P], ["p1"]));          // build without O
        Assert.Equal(Q, CustomQuoteIncrementalMigration.NextStep(["p1", "p2"]));
        Assert.Equal(P, CustomQuoteIncrementalMigration.NextStep(["p1", "p2", Q]));
        Assert.Equal(O, CustomQuoteIncrementalMigration.NextStep(["p1", "p2", Q, P]));
        Assert.Null(CustomQuoteIncrementalMigration.NextStep(["p1", Q, P, O]));
        Assert.Equal(O, CustomQuoteIncrementalMigration.LastAppliedStep(["p1", Q, P, O]));
        Assert.Equal(P, CustomQuoteIncrementalMigration.LastAppliedStep(["p1", Q, P]));
        Assert.Equal(Q, CustomQuoteIncrementalMigration.LastAppliedStep(["p1", Q]));
        Assert.Null(CustomQuoteIncrementalMigration.LastAppliedStep(["p1"]));
    }

    [Fact]
    public void Postcondition_requires_exactly_the_step_added_or_removed()
    {
        string[] known = ["p1", "p2", U, Q, P, O];
        Assert.True(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q], ["p1", "p2", Q, P], P, applied: true));
        Assert.False(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q], ["p1", "p2", U, Q, P], P, applied: true));
        Assert.False(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q], ["p1", "p2", Q], P, applied: true));
        Assert.True(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q, P], ["p1", "p2", Q], P, applied: false));
        Assert.False(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q, P], ["p1", "p2"], P, applied: false));
        Assert.True(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2"], ["p1", "p2", Q], Q, applied: true));
        Assert.True(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q, P], ["p1", "p2", Q, P, O], O, applied: true));
        Assert.True(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q, P, O], ["p1", "p2", Q, P], O, applied: false));
        Assert.False(CustomQuoteIncrementalMigration.PostconditionHolds(known, ["p1", "p2", Q, P, O], ["p1", "p2", Q], O, applied: false));
    }

    [Fact]
    public void Product_version_has_no_build_metadata()
    {
        var version = CustomQuoteIncrementalMigration.EfProductVersion();
        Assert.Matches(@"\A10\.\d+\.\d+", version);
        Assert.DoesNotContain("+", version);
    }
}
