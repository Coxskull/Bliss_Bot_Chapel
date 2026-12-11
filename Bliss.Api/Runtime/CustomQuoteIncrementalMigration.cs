using System.Data;
using System.Reflection;
using Bliss.Infrastructure.Migrations;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Runtime;

// Issue #891: applies (or, while empty, rolls back) ONLY 20261211060000_CustomQuotePersistence, without the EF migrator,
// so an unrelated pending migration (20261205010000_CreatorIndustryEvidence in production) is never touched and stays
// pending. Everything is decided and verified inside ONE transaction that holds a self-conflicting lock on the EF
// history table: the history is read and classified, the catalog is checked, the change is made, and every
// postcondition is verified BEFORE COMMIT; any failure rolls the whole change back. A read-back after COMMIT is
// reported separately, so a lost connection after a verified commit is never reported as a refusal.
public static class CustomQuoteIncrementalMigration
{
    public const string MigrationId = "20261211060000_CustomQuotePersistence";
    // The only other migration that may be pending alongside it; it is left exactly as it is.
    public const string ToleratedPendingId = MigrationCommand.CreatorIndustryMigrationId;

    public enum HistoryState { Refused, Pending, Installed }

    public enum Outcome
    {
        Applied,                         // verified in-transaction, committed, and read back after commit
        AlreadyPresentVerified,          // nothing to do (apply) / already absent (rollback); verified
        CommittedReadbackUnavailable,    // verified in-transaction and committed; the post-commit read-back failed
    }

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

    public static Task<Outcome> ApplyOnceAsync(BlissDbContext db, string connectionString, CancellationToken ct = default) =>
        RunAsync(db.Database.GetMigrations().ToArray(), connectionString, apply: true, ct);

    // Rollback while no evidence exists: the reviewed scoped DownSql (which itself locks all evidence tables ACCESS
    // EXCLUSIVE before its emptiness check, and refuses while any evidence row exists) plus removal of the single
    // history row, verified and committed in the same transaction.
    public static Task<Outcome> RollbackIfEmptyAsync(BlissDbContext db, string connectionString, CancellationToken ct = default) =>
        RunAsync(db.Database.GetMigrations().ToArray(), connectionString, apply: false, ct);

    private static async Task<Outcome> RunAsync(string[] known, string connectionString, bool apply, CancellationToken ct)
    {
        string[] before;
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await Exec(connection, tx, "SET LOCAL lock_timeout = '5s'", ct);
            // Self-conflicting: a second runner (or EF migrator) cannot read or write the history concurrently.
            await Exec(connection, tx, "LOCK TABLE public.\"__EFMigrationsHistory\" IN SHARE ROW EXCLUSIVE MODE", ct);
            before = await AppliedAsync(connection, tx, ct);
            var state = Classify(known, before);
            if (state == HistoryState.Refused) throw new InvalidOperationException("Unexpected migration history.");
            var installed = state == HistoryState.Installed;
            if (!await VerifyAsync(connection, tx, installed, requireEmpty: false, ct))
                throw new InvalidOperationException("Commercial catalog does not match migration history.");
            if (installed == apply) return Outcome.AlreadyPresentVerified;   // transaction disposed: nothing written

            var publicTables = await PublicTableCountAsync(connection, tx, ct);
            if (apply)
            {
                await Exec(connection, tx, CustomQuotePersistence.UpSql, ct);
                await using var history = new NpgsqlCommand(
                    "INSERT INTO public.\"__EFMigrationsHistory\"(\"MigrationId\",\"ProductVersion\") VALUES (@id,@version)", connection, tx);
                history.Parameters.AddWithValue("id", MigrationId);
                history.Parameters.AddWithValue("version", EfProductVersion());
                await history.ExecuteNonQueryAsync(ct);
            }
            else
            {
                await Exec(connection, tx, CustomQuotePersistence.DownSql, ct);
                await using var history = new NpgsqlCommand(
                    "DELETE FROM public.\"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id", connection, tx);
                history.Parameters.AddWithValue("id", MigrationId);
                if (await history.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("History row not removed exactly once.");
            }

            // Postconditions on the SAME transaction, before COMMIT.
            if (!PostconditionHolds(known, before, await AppliedAsync(connection, tx, ct), apply)
                || !await VerifyAsync(connection, tx, apply, requireEmpty: apply, ct)
                || await PublicTableCountAsync(connection, tx, ct) != publicTables)
                throw new InvalidOperationException("Custom quote schema postcondition not verified; rolled back.");
            await tx.CommitAsync(ct);
        }

        // Read-back after commit on a new connection. The change is already verified and committed; a failure here
        // is reported as CommittedReadbackUnavailable, never as a refusal.
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(ct);
            var after = await AppliedAsync(connection, null, ct);
            if (!PostconditionHolds(known, before, after, apply) || !await VerifyAsync(connection, null, apply, requireEmpty: false, ct))
                return Outcome.CommittedReadbackUnavailable;
            return Outcome.Applied;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            return Outcome.CommittedReadbackUnavailable;
        }
    }

    public static bool PostconditionHolds(IReadOnlyList<string> known, IReadOnlyList<string> before, IReadOnlyList<string> after, bool applied)
    {
        var expected = before.ToHashSet(StringComparer.Ordinal);
        if (applied) expected.Add(MigrationId); else expected.Remove(MigrationId);
        return after.ToHashSet(StringComparer.Ordinal).SetEquals(expected) && after.Count == expected.Count
            && Classify(known, after) == (applied ? HistoryState.Installed : HistoryState.Pending);
    }

    private static async Task<string[]> AppliedAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT \"MigrationId\" FROM public.\"__EFMigrationsHistory\" ORDER BY \"MigrationId\"", connection, tx);
        command.CommandTimeout = 10;
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        return ids.ToArray();
    }

    public static async Task<bool> VerifyAsync(string connectionString, bool installed, bool requireEmpty, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return await VerifyAsync(connection, null, installed, requireEmpty, ct);
    }

    // Installed: the history row, the schema and exactly the reviewed objects (3 tables, 1 view, 5 functions,
    // 9 enabled user triggers, the 3 unique settlement indexes). Absent: neither the history row nor the schema.
    private static async Task<bool> VerifyAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, bool installed, bool requireEmpty,
        CancellationToken ct)
    {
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
            """, connection, tx);
        command.Parameters.AddWithValue("id", MigrationId);
        command.Parameters.AddWithValue("installed", installed);
        command.CommandTimeout = 10;
        if (!(bool)(await command.ExecuteScalarAsync(ct) ?? false)) return false;
        if (!installed || !requireEmpty) return true;
        await using var empty = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM commercial.custom_quote_offers) + (SELECT count(*) FROM commercial.custom_quote_acceptances)
                 + (SELECT count(*) FROM commercial.custom_quote_receipt_outcomes) = 0
            """, connection, tx);
        empty.CommandTimeout = 10;
        return (bool)(await empty.ExecuteScalarAsync(ct) ?? false);
    }

    private static async Task<long> PublicTableCountAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind IN ('r','p')
            """, connection, tx);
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
