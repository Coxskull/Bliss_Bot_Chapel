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
            || !await VerifyReconciliationAsync(connectionString, applied >= 3))
            throw new InvalidOperationException(pending.Length == 0 ? "Gemini schema not verified." : "Unexpected migration or schema; no changes.");
        if (pending.Length == 0) return false;
        var migrator = db.GetService<IMigrator>();
        for (var step = applied; step < MigrationCommand.GeminiIncrementalSequence.Length; step++)
        {
            await migrator.MigrateAsync(MigrationCommand.GeminiIncrementalSequence[step]);
            if (!await VerifyAsync(connectionString, true) || !await VerifyFailureCodeAsync(connectionString, step >= 1)
                || !await VerifyReconciliationAsync(connectionString, step >= 2))
                throw new InvalidOperationException("Gemini migration postcondition not verified.");
        }
        var after = await HostedDatabaseDiagnostic.RunAsync(connectionString);
        if (!after.Success || after.PublicTableCount != before.PublicTableCount + (applied < 3 ? 1 : 0))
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
                WHERE "MigrationId" = '20261204120000_GeminiFailureCode'
              ) = @applied
              AND EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema='public' AND table_name='InternalGeminiAdvisoryReceipts'
                AND column_name='FailureCode' AND data_type='character varying'
                AND character_maximum_length=48 AND is_nullable='YES'
              ) = @applied
              AND EXISTS (
                SELECT 1 FROM pg_catalog.pg_constraint
                WHERE conrelid=to_regclass('public."InternalGeminiAdvisoryReceipts"')
                AND conname='gemini_advisory_failure_code' AND contype='c' AND convalidated
              ) = @applied
            """, connection);
        command.Parameters.AddWithValue("applied", applied);
        command.CommandTimeout = 10;
        return (bool)(await command.ExecuteScalarAsync() ?? false);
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
