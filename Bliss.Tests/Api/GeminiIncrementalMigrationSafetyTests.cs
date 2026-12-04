using Bliss.Api.Runtime;

namespace Bliss.Tests.Api;

public sealed class GeminiIncrementalMigrationSafetyTests
{
    private const string Host = "bliss-production.internal";
    private const string Connection = "Host=bliss-production.internal;Database=bliss;Username=fixture;Password=fixture;Ssl Mode=VerifyFull;Trust Server Certificate=false";
    private static readonly string Evidence = new('a', 64);
    private static readonly HostedDatabaseDiagnosticResult Ready = new(true, true, true, 99, "");

    [Fact]
    public void Exact_one_shot_command_and_pinned_production_target()
    {
        Assert.True(MigrationCommand.GeminiIncrementalRequested(["--migrate", MigrationCommand.GeminiIncrementalArgument]));
        Assert.False(MigrationCommand.GeminiIncrementalRequested(["--migrate"]));
        Assert.False(MigrationCommand.GeminiIncrementalRequested([MigrationCommand.GeminiIncrementalArgument]));
        Assert.False(MigrationCommand.GeminiIncrementalRequested(["--migrate", MigrationCommand.GeminiIncrementalArgument, MigrationCommand.CreatorIncrementalArgument]));
        MigrationCommand.ValidateGeminiIncrementalHostedInstall(true, Connection, Ready, Host, "bliss", Evidence);
    }

    [Fact]
    public void Refuses_wrong_environment_target_tls_or_missing_recovery()
    {
        Assert.Throws<InvalidOperationException>(() => MigrationCommand.ValidateGeminiIncrementalHostedInstall(false, Connection, Ready, Host, "bliss", Evidence));
        Assert.Throws<InvalidOperationException>(() => MigrationCommand.ValidateGeminiIncrementalHostedInstall(true, Connection, Ready, "other", "bliss", Evidence));
        Assert.Throws<InvalidOperationException>(() => MigrationCommand.ValidateGeminiIncrementalHostedInstall(true, Connection, Ready, Host, "factory", Evidence));
        Assert.Throws<InvalidOperationException>(() => MigrationCommand.ValidateGeminiIncrementalHostedInstall(true, Connection.Replace("VerifyFull", "Require"), Ready, Host, "bliss", Evidence));
        Assert.Throws<InvalidOperationException>(() => MigrationCommand.ValidateGeminiIncrementalHostedInstall(true, Connection, Ready, Host, "bliss", ""));
        Assert.Throws<InvalidOperationException>(() => MigrationCommand.ValidateGeminiIncrementalHostedInstall(true, Connection, new(true, true, false, 99, ""), Host, "bliss", Evidence));
    }
}
