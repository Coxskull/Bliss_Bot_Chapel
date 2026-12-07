using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Bliss.Api.Runtime;

// Exactly one additive migration (durable Gemini MCP refresh grants). No HTTP start, no data backfill,
// no other pending migration. Every other migration must already be applied in order.
public static class GeminiMcpRefreshIncrementalMigration
{
    public static bool IsExactHistory(IReadOnlyList<string> known, IReadOnlyList<string> applied, bool installed) =>
        known.Count > 0 && known[^1] == MigrationCommand.McpRefreshMigrationId
        && applied.SequenceEqual(installed ? known : known.Take(known.Count - 1), StringComparer.Ordinal);

    public static async Task<bool> ApplyOnceAsync(BlissDbContext db, string connectionString,
        HostedDatabaseDiagnosticResult before)
    {
        if (!before.Success || !before.MigrationHistoryPresent || before.PublicTableCount < 90)
            throw new InvalidOperationException("Existing verified EF catalog required.");
        var known = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToArray();
        var installed = pending.Length == 0;
        if (!IsExactHistory(known, applied, installed) ||
            (!installed && (pending.Length != 1 || pending[0] != MigrationCommand.McpRefreshMigrationId)))
            throw new InvalidOperationException("Unexpected migration history.");
        if (!await VerifyAsync(connectionString, installed))
            throw new InvalidOperationException("Refresh grant catalog does not match migration history.");
        if (installed) return false;
        await db.GetService<IMigrator>().MigrateAsync(MigrationCommand.McpRefreshMigrationId);
        var after = await HostedDatabaseDiagnostic.RunAsync(connectionString);
        if (!after.Success || after.PublicTableCount != before.PublicTableCount + 1 ||
            !await VerifyAsync(connectionString, true) ||
            !IsExactHistory(known, (await db.Database.GetAppliedMigrationsAsync()).ToArray(), true))
            throw new InvalidOperationException("Refresh grant migration postcondition not verified.");
        return true;
    }

    private static async Task<bool> VerifyAsync(string connectionString, bool installed)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                (EXISTS (SELECT 1 FROM public."__EFMigrationsHistory"
                    WHERE "MigrationId" = '20261208010000_GeminiMcpRefreshGrants')) = @installed
                AND (to_regclass('public."GeminiMcpRefreshGrants"') IS NOT NULL) = @installed
                AND (to_regclass('public."GeminiMcpRefreshGrants_owner_active"') IS NOT NULL) = @installed
                AND (SELECT count(*) FROM pg_catalog.pg_constraint
                    WHERE conrelid = to_regclass('public."GeminiMcpRefreshGrants"') AND convalidated
                    AND ((contype = 'p' AND pg_get_constraintdef(oid) = 'PRIMARY KEY ("Digest")')
                        OR (conname = 'GeminiMcpRefreshGrants_times' AND contype = 'c')))
                    = CASE WHEN @installed THEN 2 ELSE 0 END
                AND (SELECT count(*) FROM information_schema.columns
                    WHERE table_schema = 'public' AND table_name = 'GeminiMcpRefreshGrants')
                    = CASE WHEN @installed THEN 11 ELSE 0 END
            """, connection);
        command.Parameters.AddWithValue("installed", installed);
        command.CommandTimeout = 10;
        return (bool)(await command.ExecuteScalarAsync() ?? false);
    }
}
