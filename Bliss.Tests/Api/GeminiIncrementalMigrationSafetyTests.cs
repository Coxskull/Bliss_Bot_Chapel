using Bliss.Api.Controllers;
using Bliss.Api.Operations;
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

    [Fact]
    public void Incremental_path_applies_only_an_exact_ordered_suffix_of_the_gemini_sequence()
    {
        const string evidence = MigrationCommand.GeminiMigrationId, failure = MigrationCommand.GeminiFailureCodeMigrationId,
            reconciliation = MigrationCommand.GeminiReconciliationMigrationId;
        Assert.Equal(new[] { evidence, failure, reconciliation }, MigrationCommand.GeminiIncrementalSequence);
        Assert.Equal(3, GeminiIncrementalMigration.AppliedBefore([]));
        Assert.Equal(2, GeminiIncrementalMigration.AppliedBefore([reconciliation]));
        Assert.Equal(1, GeminiIncrementalMigration.AppliedBefore([failure, reconciliation]));
        Assert.Equal(0, GeminiIncrementalMigration.AppliedBefore([evidence, failure, reconciliation]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([evidence]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([failure]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([failure, evidence, reconciliation]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([failure, "20261204140000_Other"]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([evidence, failure, reconciliation, "20261204140000_Other"]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([MigrationCommand.CreatorMigrationId]));
    }

    [Fact]
    public void Every_fixed_dispatch_failure_category_is_persistable_and_free_text_is_not()
    {
        var categories = new[] { "GEMINI_RESERVATION_REQUIRED", "GEMINI_NOT_CONFIGURED", "GEMINI_PROMPT_INVALID",
            "GEMINI_RESPONSE_TOO_LARGE", "GEMINI_MODEL_MISMATCH", "GEMINI_INVALID_OUTPUT", "GEMINI_INCOMPLETE_OUTPUT",
            "GEMINI_NON_TEXT_OUTPUT", "GEMINI_USAGE_INVALID", "GEMINI_OVER_RESERVATION", "GEMINI_RESPONSE_ID_INVALID",
            "GEMINI_INVALID_RESPONSE", "GEMINI_HTTP_400", "GEMINI_HTTP_401", "GEMINI_HTTP_403", "GEMINI_HTTP_404",
            "GEMINI_HTTP_408", "GEMINI_HTTP_429", "GEMINI_HTTP_500", "GEMINI_HTTP_502", "GEMINI_HTTP_503", "GEMINI_HTTP_504",
            "GEMINI_OUTPUT_TOKEN_LIMIT", "GEMINI_OUTPUT_SAFETY_BLOCKED", "not-a-provider-code" }
            .Select(code => GeminiSecondOpinionProvider.SafeFailureCode(new AiProviderException(code)))
            .Concat([
                GeminiSecondOpinionProvider.SafeFailureCode(new OperationCanceledException(), true),
                GeminiSecondOpinionProvider.SafeFailureCode(new OperationCanceledException()),
                GeminiSecondOpinionProvider.SafeFailureCode(new HttpRequestException("body")),
                GeminiSecondOpinionProvider.SafeFailureCode(new IOException("body")),
                GeminiSecondOpinionProvider.SafeFailureCode(new InvalidOperationException("secret"))
            ]).Distinct().ToArray();
        Assert.Contains("GEMINI_PROVIDER_FAILURE", categories);
        Assert.Contains("GEMINI_UNCLASSIFIED_FAILURE", categories);
        Assert.All(categories, code => Assert.True(StaffGeminiAdvisoryController.PersistableFailureCode(code), code));
        foreach (var bad in new string?[] { null, "", "GEMINI_x", "GEMINI_HTTP_503 ", "provider said: overloaded",
            "GEMINI_" + new string('A', 41), "gemini_http_503", "GEMINI_HTTP_503\nsecret" })
            Assert.False(StaffGeminiAdvisoryController.PersistableFailureCode(bad), bad ?? "null");
    }
}
