using Npgsql;

namespace Bliss.Api.Runtime;

public static class MigrationCommand
{
    public const string Argument = "--migrate";
    // A separate, explicit path that never exposes any hosted HTTP routes.
    public const string InitialInstallArgument = "--initial-install-empty-hosted-db";
    public const string CreatorIncrementalArgument = "--task4-creator-incremental";
    public const string CreatorIncrementalCompletionLine =
        "TASK4_CREATOR_INCREMENTAL_SCHEMA=PASS_PREVIEW_AND_ADVERTISER_UNCHANGED";
    public const string CreatorIncrementalAlreadyPresentLine =
        "TASK4_CREATOR_INCREMENTAL_SCHEMA=ALREADY_PRESENT_VERIFIED";
    public const string CreatorMigrationId = "20261107100000_SecureCreatorRegistration";
    public const string CreatorIndustryIncrementalArgument = "--creator-industry-incremental";
    public const string CreatorIndustryMigrationId = "20261205010000_CreatorIndustryEvidence";
    public static bool CreatorIndustryIncrementalRequested(string[] args) =>
        args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(CreatorIndustryIncrementalArgument, StringComparer.Ordinal);

    // Issue #891: exactly one migration (20261211060000_CustomQuotePersistence), applied or rolled back while empty,
    // without the EF migrator, so an unrelated pending migration is never applied by it.
    // Reviewed one-step CreatorIndustryEvidence remediation (docs/bliss/creator-industry-evidence-remediation.md).
    public const string CreatorIndustryReviewedArgument = "--creator-industry-reviewed";
    public const string CreatorIndustryReviewedRollbackArgument = "--creator-industry-reviewed-rollback";
    public static bool CreatorIndustryReviewedRequested(string[] args) =>
        args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(CreatorIndustryReviewedArgument, StringComparer.Ordinal);
    public static bool CreatorIndustryReviewedRollbackRequested(string[] args) =>
        args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(CreatorIndustryReviewedRollbackArgument, StringComparer.Ordinal);
    public const string CustomQuoteIncrementalArgument = "--custom-quote-incremental";
    public const string CustomQuoteRollbackArgument = "--custom-quote-incremental-rollback";
    public static bool CustomQuoteIncrementalRequested(string[] args) =>
        args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(CustomQuoteIncrementalArgument, StringComparer.Ordinal);
    public static bool CustomQuoteRollbackRequested(string[] args) =>
        args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(CustomQuoteRollbackArgument, StringComparer.Ordinal);

    // AGM-015 T02: the append-only customer budget statements table in schema "commercial", without the EF migrator.
    public const string CustomerBudgetStatementsArgument = "--customer-budget-statements";
    public static bool CustomerBudgetStatementsRequested(string[] args) =>
        args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(CustomerBudgetStatementsArgument, StringComparer.Ordinal);

    // AGM-015 T01: one additive economics reference row (Tangub City, PH, PHP) without the EF migrator.
    public const string EconomicsReferenceMarketArgument = "--economics-reference-market";
    public static bool EconomicsReferenceMarketRequested(string[] args) =>
        args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(EconomicsReferenceMarketArgument, StringComparer.Ordinal);

    public const string GeminiIncrementalArgument = "--gemini-engineering-incremental";
    public const string GeminiMigrationId = "20261203180000_GeminiEngineeringEvidence";
    public const string GeminiFailureCodeMigrationId = "20261204120000_GeminiFailureCode";
    public const string GeminiReconciliationMigrationId = "20261204130000_InternalGeminiAdvisoryReconciliations";
    public const string GeminiMcpCodeMigrationId = "20261204170000_GeminiMcpConsumedCodes";
    // The only migrations the Gemini incremental path may apply, in this order.
    public static readonly string[] GeminiIncrementalSequence = [GeminiMigrationId, GeminiFailureCodeMigrationId, GeminiReconciliationMigrationId, GeminiMcpCodeMigrationId];
    public const string GeminiIncrementalCompletionLine = "GEMINI_ENGINEERING_SCHEMA=PASS";
    public const string GeminiIncrementalAlreadyPresentLine = "GEMINI_ENGINEERING_SCHEMA=ALREADY_PRESENT_VERIFIED";

    public static bool GeminiIncrementalRequested(string[] args) =>
        args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(GeminiIncrementalArgument, StringComparer.Ordinal);

    public static void ValidateGeminiIncrementalHostedInstall(
        bool isProduction, string? connectionString, HostedDatabaseDiagnosticResult diagnostic,
        string? expectedHost, string? expectedDatabase, string? recoveryManifestSha256)
    {
        if (!isProduction || !diagnostic.Success || !diagnostic.MigrationHistoryPresent
            || diagnostic.PublicTableCount < 90)
            throw new InvalidOperationException("Gemini migration requires populated TLS-verified production catalog.");
        if (string.IsNullOrWhiteSpace(recoveryManifestSha256)
            || !System.Text.RegularExpressions.Regex.IsMatch(recoveryManifestSha256, @"\A[0-9a-f]{64}\z"))
            throw new InvalidOperationException("Gemini migration requires current recovery evidence.");
        if (string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(expectedHost)
            || string.IsNullOrWhiteSpace(expectedDatabase))
            throw new InvalidOperationException("Gemini migration requires a pinned target.");
        NpgsqlConnectionStringBuilder actual;
        try { actual = new NpgsqlConnectionStringBuilder(connectionString); }
        catch (ArgumentException) { throw new InvalidOperationException("Gemini migration target invalid."); }
        if (actual.SslMode != SslMode.VerifyFull || actual.TrustServerCertificate
            || !string.Equals(actual.Host.Trim().TrimEnd('.'), expectedHost.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            || actual.Database != "bliss" || actual.Database != expectedDatabase.Trim())
            throw new InvalidOperationException("Gemini migration target or TLS mismatch.");
    }
    public const string CompletionLine =
        "Migrations applied. Hosted acceptance was not claimed. Delivery remains NOT_SENT.";
    public const string InitialInstallCompletionLine =
        "Initial schema installed. Restricted preview still required. Delivery remains NOT_SENT.";

    public static bool Requested(string[] args) =>
        args.Any(argument => string.Equals(argument, Argument, StringComparison.Ordinal));

    public static bool InitialInstallRequested(string[] args) =>
        args.Length == 2
        && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(InitialInstallArgument, StringComparer.Ordinal);
    public static bool CreatorIncrementalRequested(string[] args) =>
        args.Length == 2
        && args.Contains(Argument, StringComparer.Ordinal)
        && args.Contains(CreatorIncrementalArgument, StringComparer.Ordinal);

    public static void ValidateCreatorIncrementalHostedInstall(
        bool restrictedPreview, bool isProduction, bool advertiserRegistrationEnabled,
        bool creatorRegistrationEnabled, string? connectionString,
        HostedDatabaseDiagnosticResult diagnostic, string? expectedHost,
        string? expectedDatabase, string? recoveryManifestSha256)
    {
        // This mode is NOT initial schema installation and must preserve the
        // existing advertiser signup lane while creator signup remains OFF.
        if (!restrictedPreview || !isProduction || !advertiserRegistrationEnabled
            || creatorRegistrationEnabled)
            throw new InvalidOperationException("Creator migration requires locked Production, live advertiser registration and creator signup OFF.");
        if (!diagnostic.Success || diagnostic.PublicTableCount < 90
            || !diagnostic.MigrationHistoryPresent)
            throw new InvalidOperationException("Creator migration refused: populated TLS-verified EF catalog required.");
        if (string.IsNullOrWhiteSpace(recoveryManifestSha256)
            || recoveryManifestSha256.Length != 64
            || recoveryManifestSha256.Any(c => (c < '0' || c > '9') && (c < 'a' || c > 'f')))
            throw new InvalidOperationException("Creator migration requires a 64-hex recent recovery evidence receipt.");
        if (string.IsNullOrWhiteSpace(expectedHost)
            || string.IsNullOrWhiteSpace(expectedDatabase)
            || string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Creator migration requires an explicit pinned database identity.");
        NpgsqlConnectionStringBuilder actual;
        try { actual = new NpgsqlConnectionStringBuilder(connectionString); }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("Creator migration refused: invalid database settings.");
        }
        if (actual.SslMode != SslMode.VerifyFull || actual.TrustServerCertificate
            || !string.Equals(actual.Host.Trim().TrimEnd('.'),
                expectedHost.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(actual.Database, expectedDatabase.Trim(), StringComparison.Ordinal)
            || !string.Equals(actual.Database, "bliss", StringComparison.Ordinal))
            throw new InvalidOperationException("Creator migration refused: target database or VerifyFull TLS mismatch.");
    }

    public static void ValidateInitialEmptyHostedInstall(
        bool restrictedPreview,
        bool isProduction,
        string? connectionString,
        HostedDatabaseDiagnosticResult diagnostic,
        string? expectedHost,
        string? expectedDatabase,
        string? backupEvidenceId)
    {
        if (!restrictedPreview || !isProduction)
            throw new InvalidOperationException("Initial install requires Production restricted-preview mode.");
        if (!diagnostic.Connected || !diagnostic.TlsVerified
            || diagnostic.MigrationHistoryPresent || diagnostic.PublicTableCount != 0)
            throw new InvalidOperationException("Initial install refused: TLS-verified empty schema not established.");
        if (string.IsNullOrWhiteSpace(backupEvidenceId)
            || backupEvidenceId.Trim().Length < 8
            || string.IsNullOrWhiteSpace(expectedHost)
            || string.IsNullOrWhiteSpace(expectedDatabase)
            || string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Initial install requires verified backup evidence and explicit database identity.");

        NpgsqlConnectionStringBuilder actual;
        try { actual = new NpgsqlConnectionStringBuilder(connectionString); }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("Initial install refused: invalid database configuration.");
        }
        if (actual.SslMode != SslMode.VerifyFull
            || actual.TrustServerCertificate
            || !string.Equals(actual.Host.Trim().TrimEnd('.'),
                expectedHost.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(actual.Database, expectedDatabase.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("Initial install refused: target identity or TLS mode mismatch.");
    }
}
