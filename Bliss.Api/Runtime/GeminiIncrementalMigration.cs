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
        if (pending.Length == 0)
        {
            if (!await VerifyAsync(connectionString, true))
                throw new InvalidOperationException("Gemini schema not verified.");
            return false;
        }
        if (pending.Length != 1 || pending[0] != MigrationCommand.GeminiMigrationId
            || !await VerifyAsync(connectionString, false))
            throw new InvalidOperationException("Unexpected migration or schema; no changes.");
        await db.GetService<IMigrator>().MigrateAsync(MigrationCommand.GeminiMigrationId);
        var after = await HostedDatabaseDiagnostic.RunAsync(connectionString);
        if (!after.Success || after.PublicTableCount != before.PublicTableCount
            || !await VerifyAsync(connectionString, true))
            throw new InvalidOperationException("Gemini migration postcondition not verified.");
        return true;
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
