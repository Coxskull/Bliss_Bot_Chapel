using System.Data;
using System.Reflection;
using Bliss.Infrastructure.Migrations;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Runtime;

// Issue #891: applies (or, while empty, rolls back) ONLY 20261211060000_CustomQuotePersistence, without the EF migrator,
// so an unrelated pending migration (20261205010000_CreatorIndustryEvidence in production) is never touched and stays
// pending. One transaction: the reviewed migration SQL plus its single history row. No HTTP start, no data write.
public static class CustomQuoteIncrementalMigration
{
    public const string MigrationId = "20261211060000_CustomQuotePersistence";
    // The only other migration that may be pending alongside it; it is left exactly as it is.
    public const string ToleratedPendingId = MigrationCommand.CreatorIndustryMigrationId;

    public enum HistoryState { Refused, Pending, Installed }

    // Applied history must be a subset of the known migrations, and the pending set must be exactly
    // {MigrationId} or {ToleratedPendingId, MigrationId} (Pending), or empty or {ToleratedPendingId} (Installed).
    public static HistoryState Classify(IReadOnlyList<string> known, IReadOnlyList<string> applied)
    {
        if (!known.Contains(MigrationId, StringComparer.Ordinal) || applied.Count != applied.Distinct(StringComparer.Ordinal).Count()
            || applied.Any(x => !known.Contains(x, StringComparer.Ordinal)))
            return HistoryState.Refused;
        var pending = known.Where(x => !applied.Contains(x, StringComparer.Ordinal)).ToHashSet(StringComparer.Ordinal);
        if (pending.SetEquals([MigrationId]) || pending.SetEquals([ToleratedPendingId, MigrationId])) return HistoryState.Pending;
        if (pending.Count == 0 || pending.SetEquals([ToleratedPendingId])) return HistoryState.Installed;
        return HistoryState.Refused;
    }

    // Returns true when this run applied the migration, false when it was already present and verified.
    public static async Task<bool> ApplyOnceAsync(BlissDbContext db, string connectionString, CancellationToken ct = default)
    {
        var known = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var state = Classify(known, applied);
        if (state == HistoryState.Refused) throw new InvalidOperationException("Unexpected migration history.");
        var installed = state == HistoryState.Installed;
        if (!await VerifyAsync(connectionString, installed, requireEmpty: false, ct))
            throw new InvalidOperationException("Commercial catalog does not match migration history.");
        if (installed) return false;

        var publicTables = await PublicTableCountAsync(connectionString, ct);
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await Exec(connection, tx, "SET LOCAL lock_timeout = '5s'", ct);
            await Exec(connection, tx, CustomQuotePersistence.UpSql, ct);
            await using (var history = new NpgsqlCommand(
                "INSERT INTO public.\"__EFMigrationsHistory\"(\"MigrationId\",\"ProductVersion\") VALUES (@id,@version)", connection, tx))
            {
                history.Parameters.AddWithValue("id", MigrationId);
                history.Parameters.AddWithValue("version", EfProductVersion());
                await history.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }

        var after = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        if (Classify(known, after) != HistoryState.Installed
            || !after.ToHashSet(StringComparer.Ordinal).SetEquals([..applied, MigrationId])
            || !await VerifyAsync(connectionString, true, requireEmpty: true, ct)
            || await PublicTableCountAsync(connectionString, ct) != publicTables)
            throw new InvalidOperationException("Custom quote migration postcondition not verified.");
        return true;
    }

    // Rollback while no evidence exists: the reviewed scoped DownSql plus removal of the single history row, in one
    // transaction. DownSql itself refuses (and so the whole transaction rolls back) if any evidence row exists.
    public static async Task<bool> RollbackIfEmptyAsync(BlissDbContext db, string connectionString, CancellationToken ct = default)
    {
        var known = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var state = Classify(known, applied);
        if (state == HistoryState.Refused) throw new InvalidOperationException("Unexpected migration history.");
        if (state == HistoryState.Pending)
        {
            if (!await VerifyAsync(connectionString, false, requireEmpty: false, ct))
                throw new InvalidOperationException("Commercial catalog does not match migration history.");
            return false;
        }
        if (!await VerifyAsync(connectionString, true, requireEmpty: false, ct))
            throw new InvalidOperationException("Commercial catalog does not match migration history.");
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await Exec(connection, tx, "SET LOCAL lock_timeout = '5s'", ct);
            await Exec(connection, tx, CustomQuotePersistence.DownSql, ct);
            await using (var history = new NpgsqlCommand(
                "DELETE FROM public.\"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id", connection, tx))
            {
                history.Parameters.AddWithValue("id", MigrationId);
                if (await history.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("History row not removed exactly once.");
            }
            await tx.CommitAsync(ct);
        }
        var after = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        if (Classify(known, after) != HistoryState.Pending || after.Contains(MigrationId, StringComparer.Ordinal)
            || !await VerifyAsync(connectionString, false, requireEmpty: false, ct))
            throw new InvalidOperationException("Custom quote rollback postcondition not verified.");
        return true;
    }

    // Installed: the history row, the schema and exactly the reviewed objects (3 tables, 1 view, 5 functions,
    // 9 enabled user triggers, the 3 unique settlement indexes). Absent: neither the history row nor the schema.
    public static async Task<bool> VerifyAsync(string connectionString, bool installed, bool requireEmpty, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            WITH n AS (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname = 'commercial')
            SELECT
                (EXISTS (SELECT 1 FROM public."__EFMigrationsHistory" WHERE "MigrationId" = @id)) = @installed
                AND (EXISTS (SELECT 1 FROM n)) = @installed
                AND (NOT @installed OR (
                    (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relkind = 'r'
                        AND c.relname IN ('custom_quote_offers','custom_quote_acceptances','custom_quote_receipt_outcomes')) = 3
                    AND (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relkind = 'v'
                        AND c.relname = 'custom_quote_settled_by_currency') = 1
                    AND (SELECT count(*) FROM pg_catalog.pg_proc p, n WHERE p.pronamespace = n.oid AND p.proname IN
                        ('reject_mutation','lock_quote','check_offer_issue','check_acceptance','check_settlement')) = 5
                    AND (SELECT count(*) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid, n
                        WHERE c.relnamespace = n.oid AND NOT t.tgisinternal AND t.tgenabled = 'O') = 9
                    AND (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relkind = 'i'
                        AND c.relname IN ('custom_quote_one_settlement_per_offer','custom_quote_one_settlement_per_payment',
                            'custom_quote_one_settlement_per_receipt')) = 3))
            """, connection);
        command.Parameters.AddWithValue("id", MigrationId);
        command.Parameters.AddWithValue("installed", installed);
        command.CommandTimeout = 10;
        if (!(bool)(await command.ExecuteScalarAsync(ct) ?? false)) return false;
        if (!installed || !requireEmpty) return true;
        await using var empty = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM commercial.custom_quote_offers) + (SELECT count(*) FROM commercial.custom_quote_acceptances)
                 + (SELECT count(*) FROM commercial.custom_quote_receipt_outcomes) = 0
            """, connection);
        empty.CommandTimeout = 10;
        return (bool)(await empty.ExecuteScalarAsync(ct) ?? false);
    }

    private static async Task<long> PublicTableCountAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind IN ('r','p')
            """, connection);
        command.CommandTimeout = 10;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    private static async Task Exec(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync(ct);
    }

    // The same product version string EF writes into "__EFMigrationsHistory" (informational version without build metadata).
    public static string EfProductVersion()
    {
        var version = typeof(DbContext).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "10.0.0";
        var plus = version.IndexOf('+');
        return plus >= 0 ? version[..plus] : version;
    }
}
