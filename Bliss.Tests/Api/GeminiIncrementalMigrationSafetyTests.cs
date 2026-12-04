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
            reconciliation = MigrationCommand.GeminiReconciliationMigrationId, mcp = MigrationCommand.GeminiMcpCodeMigrationId;
        Assert.Equal(new[] { evidence, failure, reconciliation, mcp }, MigrationCommand.GeminiIncrementalSequence);
        Assert.Equal(4, GeminiIncrementalMigration.AppliedBefore([]));
        Assert.Equal(3, GeminiIncrementalMigration.AppliedBefore([mcp]));
        Assert.Equal(2, GeminiIncrementalMigration.AppliedBefore([reconciliation, mcp]));
        Assert.Equal(1, GeminiIncrementalMigration.AppliedBefore([failure, reconciliation, mcp]));
        Assert.Equal(0, GeminiIncrementalMigration.AppliedBefore([evidence, failure, reconciliation, mcp]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([evidence]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([failure]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([failure, evidence, reconciliation]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([failure, "20261204140000_Other"]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([evidence, failure, reconciliation, "20261204140000_Other"]));
        Assert.Null(GeminiIncrementalMigration.AppliedBefore([MigrationCommand.CreatorMigrationId]));
    }

    [Fact]
    public void One_finite_failure_enumeration_equals_every_SafeFailureCode_output()
    {
        var providerCodes = new[] { "GEMINI_RESERVATION_REQUIRED", "GEMINI_NOT_CONFIGURED", "GEMINI_PROMPT_INVALID",
            "GEMINI_RESPONSE_TOO_LARGE", "GEMINI_MODEL_MISMATCH", "GEMINI_INVALID_OUTPUT", "GEMINI_INCOMPLETE_OUTPUT",
            "GEMINI_NON_TEXT_OUTPUT", "GEMINI_USAGE_INVALID", "GEMINI_OVER_RESERVATION", "GEMINI_RESPONSE_ID_INVALID",
            "GEMINI_INVALID_RESPONSE", "GEMINI_HTTP_400", "GEMINI_HTTP_401", "GEMINI_HTTP_403", "GEMINI_HTTP_404",
            "GEMINI_HTTP_408", "GEMINI_HTTP_429", "GEMINI_HTTP_500", "GEMINI_HTTP_502", "GEMINI_HTTP_503", "GEMINI_HTTP_504",
            "GEMINI_OUTPUT_TOKEN_LIMIT", "GEMINI_OUTPUT_SAFETY_BLOCKED", "GEMINI_FAKE_CODE", "GEMINI_HTTP_418", "not-a-provider-code" };
        var outputs = providerCodes
            .Select(code => GeminiSecondOpinionProvider.SafeFailureCode(new AiProviderException(code)))
            .Concat([
                GeminiSecondOpinionProvider.SafeFailureCode(new OperationCanceledException(), true),
                GeminiSecondOpinionProvider.SafeFailureCode(new OperationCanceledException()),
                GeminiSecondOpinionProvider.SafeFailureCode(new HttpRequestException("body")),
                GeminiSecondOpinionProvider.SafeFailureCode(new IOException("body")),
                GeminiSecondOpinionProvider.SafeFailureCode(new InvalidOperationException("secret"))
            ]).ToHashSet(StringComparer.Ordinal);
        // Unknown provider codes fall back; they are never passed through.
        Assert.Equal("GEMINI_PROVIDER_FAILURE", GeminiSecondOpinionProvider.SafeFailureCode(new AiProviderException("GEMINI_FAKE_CODE")));
        Assert.Equal(29, GeminiSecondOpinionProvider.FailureCodes.Count);
        Assert.Equal(GeminiSecondOpinionProvider.FailureCodes.Count, GeminiSecondOpinionProvider.FailureCodes.Distinct().Count());
        Assert.True(outputs.SetEquals(GeminiSecondOpinionProvider.FailureCodes));
        Assert.All(GeminiSecondOpinionProvider.FailureCodes, code => Assert.True(StaffGeminiAdvisoryController.PersistableFailureCode(code), code));
        foreach (var bad in new string?[] { null, "", "GEMINI_FAKE_CODE", "GEMINI_HTTP_418", "GEMINI_x", "GEMINI_HTTP_503 ",
            "provider said: overloaded", "gemini_http_503", "GEMINI_HTTP_503\nsecret" })
            Assert.False(StaffGeminiAdvisoryController.PersistableFailureCode(bad), bad ?? "null");
    }

    [Fact]
    public void Migration_constraint_lists_exactly_the_same_codes_in_order_and_Down_preserves_stored_codes()
    {
        var migration = new Bliss.Infrastructure.Migrations.GeminiFailureCode();
        var up = string.Concat(migration.UpOperations.Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>().Select(x => x.Sql));
        var listed = System.Text.RegularExpressions.Regex.Matches(up, @"'(GEMINI_[A-Z0-9_]+)'").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(GeminiSecondOpinionProvider.FailureCodes.ToArray(), listed);
        Assert.DoesNotContain("~", up);
        var down = string.Concat(migration.DownOperations.Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>().Select(x => x.Sql));
        Assert.True(down.IndexOf("\"FailureCode\" IS NOT NULL", StringComparison.Ordinal) < down.IndexOf("DROP COLUMN", StringComparison.Ordinal));
        Assert.Contains("RAISE EXCEPTION", down);
        Assert.Contains("LOCK TABLE", down);
    }

    // Exact rendering of the constraint by PostgreSQL 16 (pg_get_constraintdef), built from the same list.
    internal static string RenderedConstraint(IEnumerable<string> codes, string comparison = "= ANY ((ARRAY[{0}])::text[])") =>
        "CHECK (((\"FailureCode\" IS NULL) OR (((\"Status\")::text = 'UNKNOWN'::text) AND ((\"FailureCode\")::text "
        + string.Format(comparison, string.Join(", ", codes.Select(code => "'" + code + "'::character varying"))) + "))))";

    [Fact]
    public void Incremental_postcondition_checks_constraint_semantics_not_only_its_name()
    {
        var codes = GeminiSecondOpinionProvider.FailureCodes;
        Assert.True(GeminiIncrementalMigration.FailureCodeConstraintMatches(RenderedConstraint(codes)));
        Assert.False(GeminiIncrementalMigration.FailureCodeConstraintMatches(null));
        Assert.False(GeminiIncrementalMigration.FailureCodeConstraintMatches(RenderedConstraint(codes.Append("GEMINI_FAKE_CODE"))));
        Assert.False(GeminiIncrementalMigration.FailureCodeConstraintMatches(RenderedConstraint(codes.Skip(1))));
        Assert.False(GeminiIncrementalMigration.FailureCodeConstraintMatches(RenderedConstraint(codes.Reverse())));
        Assert.False(GeminiIncrementalMigration.FailureCodeConstraintMatches(
            "CHECK (((\"FailureCode\" IS NULL) OR (((\"Status\")::text = 'UNKNOWN'::text) AND ((\"FailureCode\")::text ~ '^GEMINI_[A-Z0-9_]{3,40}$'::text))))"));
        Assert.False(GeminiIncrementalMigration.FailureCodeConstraintMatches(RenderedConstraint(codes).Replace(") AND (", ") OR (")));
        Assert.False(GeminiIncrementalMigration.FailureCodeConstraintMatches(RenderedConstraint(codes).Replace("'UNKNOWN'", "'ANSWERED'")));
    }
}
