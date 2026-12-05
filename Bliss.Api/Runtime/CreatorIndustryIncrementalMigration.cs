using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Bliss.Api.Runtime;

// One existing commercial matchmaking migration only. No HTTP start or data backfill.
public static class CreatorIndustryIncrementalMigration
{
    public static bool IsExactHistory(IReadOnlyList<string> known, IReadOnlyList<string> applied, bool installed)
    {
        return known.Count > 0 && known[^1] == MigrationCommand.CreatorIndustryMigrationId
            && applied.SequenceEqual(installed ? known : known.Take(known.Count - 1), StringComparer.Ordinal);
    }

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
            (!installed && (pending.Length != 1 || pending[0] != MigrationCommand.CreatorIndustryMigrationId)))
            throw new InvalidOperationException("Unexpected migration history.");
        if (!await VerifyAsync(connectionString, installed))
            throw new InvalidOperationException("Industry evidence catalog does not match migration history.");
        if (installed) return false;
        await db.GetService<IMigrator>().MigrateAsync(MigrationCommand.CreatorIndustryMigrationId);
        var after = await HostedDatabaseDiagnostic.RunAsync(connectionString);
        if (!after.Success || after.PublicTableCount != before.PublicTableCount + 1 ||
            !await VerifyAsync(connectionString, true) ||
            !IsExactHistory(known, (await db.Database.GetAppliedMigrationsAsync()).ToArray(), true))
            throw new InvalidOperationException("Industry evidence migration postcondition not verified.");
        return true;
    }

    private static async Task<bool> VerifyAsync(string connectionString, bool installed)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                (EXISTS (SELECT 1 FROM public."__EFMigrationsHistory"
                    WHERE "MigrationId" = '20261205010000_CreatorIndustryEvidence')) = @installed
                AND (to_regclass('public."CreatorIndustryEvidence"') IS NOT NULL) = @installed
                AND (to_regclass('public."ContentItems_Id_CreatorId"') IS NOT NULL) = @installed
                AND (to_regclass('public."CreatorIndustryEvidence_one_active"') IS NOT NULL) = @installed
                AND (to_regclass('public."CreatorIndustryEvidence_industry_active"') IS NOT NULL) = @installed
                AND (to_regprocedure('public."CreatorIndustryEvidence_append_only"()') IS NOT NULL) = @installed
                AND (SELECT count(*) FROM pg_catalog.pg_constraint
                    WHERE conrelid = to_regclass('public."CreatorIndustryEvidence"') AND convalidated
                    AND ((conname = 'CreatorIndustryEvidence_content_owner' AND contype = 'f')
                        OR (conname = 'CreatorIndustryEvidence_revocation_complete' AND contype = 'c')))
                    = CASE WHEN @installed THEN 2 ELSE 0 END
                AND (EXISTS (SELECT 1 FROM pg_catalog.pg_trigger
                    WHERE tgrelid = to_regclass('public."CreatorIndustryEvidence"')
                    AND tgname = 'CreatorIndustryEvidence_append_only' AND NOT tgisinternal AND tgenabled = 'O')) = @installed
            """, connection);
        command.Parameters.AddWithValue("installed", installed);
        command.CommandTimeout = 10;
        return (bool)(await command.ExecuteScalarAsync() ?? false);
    }
}
