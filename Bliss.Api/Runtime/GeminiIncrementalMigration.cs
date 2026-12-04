using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Bliss.Api.Runtime;

// Explicit one-shot additive rollout on the existing Bliss database.
// No provider, HTTP server, signup change, or other pending migration.
public static class GeminiIncrementalMigration
{
    public static async Task<bool> ApplyOnceAsync(BlissDbContext db, string connectionString,
        HostedDatabaseDiagnosticResult before)
    {
        if (!before.Success || !before.MigrationHistoryPresent || before.PublicTableCount < 90)
            throw new InvalidOperationException("Existing EF catalog required.");
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToArray();
        var applied = AppliedBefore(pending)
            ?? throw new InvalidOperationException("Unexpected migration or schema; no changes.");
        // Every step's precondition is the exact verified schema of the previous step.
        if (!await VerifyAsync(connectionString, applied >= 1) || !await VerifyFailureCodeAsync(connectionString, applied >= 2)
            || !await VerifyReconciliationAsync(connectionString, applied >= 3)
            || !await VerifyMcpCodesAsync(connectionString, applied >= 4))
            throw new InvalidOperationException(pending.Length == 0 ? "Gemini schema not verified." : "Unexpected migration or schema; no changes.");
        if (pending.Length == 0) return false;
        var migrator = db.GetService<IMigrator>();
        for (var step = applied; step < MigrationCommand.GeminiIncrementalSequence.Length; step++)
        {
            await migrator.MigrateAsync(MigrationCommand.GeminiIncrementalSequence[step]);
            if (!await VerifyAsync(connectionString, true) || !await VerifyFailureCodeAsync(connectionString, step >= 1)
                || !await VerifyReconciliationAsync(connectionString, step >= 2)
                || !await VerifyMcpCodesAsync(connectionString, step >= 3))
                throw new InvalidOperationException("Gemini migration postcondition not verified.");
        }
        var after = await HostedDatabaseDiagnostic.RunAsync(connectionString);
        if (!after.Success || after.PublicTableCount != before.PublicTableCount + (applied < 3 ? 1 : 0) + (applied < 4 ? 1 : 0))
            throw new InvalidOperationException("Gemini migration postcondition not verified.");
        return true;
    }

    // Number of sequence migrations already applied, or null when the pending set is anything other than
    // an exact, ordered suffix of the Gemini sequence (another pending migration is never applied here).
    public static int? AppliedBefore(IReadOnlyList<string> pending)
    {
        var sequence = MigrationCommand.GeminiIncrementalSequence;
        if (pending.Count > sequence.Length) return null;
        var applied = sequence.Length - pending.Count;
        for (var i = 0; i < pending.Count; i++)
            if (!string.Equals(pending[i], sequence[applied + i], StringComparison.Ordinal)) return null;
        return applied;
    }

    private static async Task<bool> VerifyMcpCodesAsync(string connectionString, bool applied)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM public."__EFMigrationsHistory"
                WHERE "MigrationId" = '20261204170000_GeminiMcpConsumedCodes'
            ) = @applied
              AND (to_regclass('public."GeminiMcpConsumedCodes"') IS NOT NULL) = @applied
              AND EXISTS (
                SELECT 1 FROM pg_catalog.pg_constraint
                WHERE conrelid=to_regclass('public."GeminiMcpConsumedCodes"')
                AND contype='p' AND pg_get_constraintdef(oid) = 'PRIMARY KEY ("Digest")'
              ) = @applied
              AND EXISTS (
                SELECT 1 FROM information_schema.columns WHERE table_schema='public'
                AND table_name='GeminiMcpConsumedCodes' AND column_name='Digest'
                AND data_type='character varying' AND character_maximum_length=64 AND is_nullable='NO'
              ) = @applied
            """, connection);
        command.Parameters.AddWithValue("applied", applied);
        command.CommandTimeout = 10;
        return (bool)(await command.ExecuteScalarAsync() ?? false);
    }

    private static async Task<bool> VerifyReconciliationAsync(string connectionString, bool applied)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM public."__EFMigrationsHistory"
                WHERE "MigrationId" = '20261204130000_InternalGeminiAdvisoryReconciliations'
            ) = @applied
              AND (to_regclass('public."InternalGeminiAdvisoryReconciliations"') IS NOT NULL) = @applied
              AND (SELECT count(*) FROM pg_catalog.pg_trigger
                WHERE tgrelid = to_regclass('public."InternalGeminiAdvisoryReconciliations"') AND NOT tgisinternal
                AND tgenabled = 'O' AND tgname IN ('gemini_advisory_reconciliations_immutable',
                    'gemini_advisory_reconciliations_no_truncate')) = CASE WHEN @applied THEN 2 ELSE 0 END
            """, connection);
        command.Parameters.AddWithValue("applied", applied);
        command.CommandTimeout = 10;
        return (bool)(await command.ExecuteScalarAsync() ?? false);
    }

    private static async Task<bool> VerifyFailureCodeAsync(string connectionString, bool applied)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                    SELECT 1 FROM public."__EFMigrationsHistory"
                    WHERE "MigrationId" = '20261204120000_GeminiFailureCode'),
                EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_schema='public' AND table_name='InternalGeminiAdvisoryReceipts'
                    AND column_name='FailureCode'),
                EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_schema='public' AND table_name='InternalGeminiAdvisoryReceipts'
                    AND column_name='FailureCode' AND data_type='character varying'
                    AND character_maximum_length=48 AND is_nullable='YES'),
                (SELECT pg_catalog.pg_get_constraintdef(c.oid) FROM pg_catalog.pg_constraint c
                    WHERE c.conrelid=to_regclass('public."InternalGeminiAdvisoryReceipts"')
                    AND c.conname='gemini_advisory_failure_code' AND c.contype='c' AND c.convalidated)
            """, connection);
        command.CommandTimeout = 10;
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return false;
        var history = reader.GetBoolean(0);
        var columnPresent = reader.GetBoolean(1);
        var columnExact = reader.GetBoolean(2);
        var definition = reader.IsDBNull(3) ? null : reader.GetString(3);
        return applied
            ? history && columnExact && FailureCodeConstraintMatches(definition)
            : !history && !columnPresent && definition is null;
    }

    // The constraint must allow exactly NULL, or the finite FailureCodes list in order on an UNKNOWN receipt.
    // PostgreSQL renders IN (...) as = ANY (ARRAY[...]) with casts; those, parentheses and whitespace are
    // removed before an exact comparison, so a renamed look-alike (for example a regex) is not accepted.
    public static bool FailureCodeConstraintMatches(string? definition)
    {
        if (string.IsNullOrEmpty(definition)) return false;
        static string Normalize(string text) => System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(text, @"::(?:character varying|text)(?:\[\])?", ""),
            @"[\s()]", "");
        var expected = "CHECK\"FailureCode\"ISNULLOR\"Status\"='UNKNOWN'AND\"FailureCode\"=ANYARRAY["
            + string.Join(",", Bliss.Api.Operations.GeminiSecondOpinionProvider.FailureCodes.Select(code => "'" + code + "'")) + "]";
        return string.Equals(Normalize(definition), expected, StringComparison.Ordinal);
    }

    private static async Task<bool> VerifyAsync(string connectionString, bool applied)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM public."__EFMigrationsHistory"
                WHERE "MigrationId" = '20261203120000_InternalGeminiAdvisoryReceipts'
            ) AND to_regclass('public."InternalGeminiAdvisoryReceipts"') IS NOT NULL
              AND EXISTS (
                SELECT 1 FROM public."__EFMigrationsHistory"
                WHERE "MigrationId" = '20261203180000_GeminiEngineeringEvidence'
              ) = @applied
              AND EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema='public' AND table_name='InternalGeminiAdvisoryReceipts'
                AND column_name='EvidenceSha256' AND data_type='character varying'
                AND character_maximum_length=64 AND is_nullable='YES'
              ) = @applied
              AND EXISTS (
                SELECT 1 FROM pg_catalog.pg_constraint
                WHERE conrelid=to_regclass('public."InternalGeminiAdvisoryReceipts"')
                AND conname='gemini_advisory_topic_evidence' AND contype='c' AND convalidated
              ) = @applied
              AND EXISTS (
                SELECT 1 FROM pg_catalog.pg_constraint
                WHERE conrelid=to_regclass('public."InternalGeminiAdvisoryReceipts"')
                AND conname='InternalGeminiAdvisoryReceipts_Topic_check' AND contype='c' AND convalidated
              ) <> @applied
            """, connection);
        command.Parameters.AddWithValue("applied", applied);
        command.CommandTimeout = 10;
        return (bool)(await command.ExecuteScalarAsync() ?? false);
    }
}
