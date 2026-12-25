using System.Data;
using Bliss.Infrastructure.Migrations;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Runtime;

// Reviewed one-step remediation for 20261205010000_CreatorIndustryEvidence (docs/bliss/creator-industry-evidence-remediation.md).
// The legacy --creator-industry-incremental runner refuses since #896 because the migration is no longer the last known one.
// This runner applies exactly the reviewed CreatorIndustryEvidence.UpSql and its single history row in ONE transaction that holds
// a self-conflicting lock on the EF history table, only when it is the ONLY pending migration and none of its objects exist, and
// verifies every postcondition BEFORE COMMIT. Rollback is allowed only while the evidence table is empty (the reviewed Down SQL
// refuses otherwise) and removes exactly that history row. No EF migrator, no data backfill, no other migration touched.
public static class CreatorIndustryReviewedMigration
{
    public const string MigrationId = MigrationCommand.CreatorIndustryMigrationId;

    public enum HistoryState { Refused, Pending, Installed }

    public enum Outcome
    {
        Applied,                       // verified in-transaction, committed, and read back after commit
        AlreadyPresentVerified,        // apply: already installed and verified; rollback: already absent and verified
        CommittedReadbackUnavailable,  // verified in-transaction and committed; the post-commit read-back failed
    }

    // Applied history must be a distinct subset of the known migrations. Pending: exactly { CreatorIndustryEvidence }.
    // Installed: nothing pending. Anything else is refused.
    public static HistoryState Classify(IReadOnlyList<string> known, IReadOnlyList<string> applied)
    {
        if (!known.Contains(MigrationId, StringComparer.Ordinal)
            || applied.Count != applied.Distinct(StringComparer.Ordinal).Count()
            || applied.Any(x => !known.Contains(x, StringComparer.Ordinal)))
            return HistoryState.Refused;
        var pending = known.Where(x => !applied.Contains(x, StringComparer.Ordinal)).ToArray();
        return pending.Length switch
        {
            0 => HistoryState.Installed,
            1 when pending[0] == MigrationId => HistoryState.Pending,
            _ => HistoryState.Refused
        };
    }

    public static Task<Outcome> ApplyOnceAsync(BlissDbContext db, string connectionString, CancellationToken ct = default) =>
        RunAsync(db.Database.GetMigrations().ToArray(), connectionString, apply: true, ct);

    public static Task<Outcome> RollbackIfEmptyAsync(BlissDbContext db, string connectionString, CancellationToken ct = default) =>
        RunAsync(db.Database.GetMigrations().ToArray(), connectionString, apply: false, ct);

    // Reviewed Down SQL, preceded by an ACCESS EXCLUSIVE lock so no evidence row can be inserted between its emptiness check
    // and the drop. The DO block raises while any evidence row exists.
    public const string RollbackSql = """
        LOCK TABLE public."CreatorIndustryEvidence" IN ACCESS EXCLUSIVE MODE;
        DO 'BEGIN
            IF EXISTS (SELECT 1 FROM "CreatorIndustryEvidence") THEN
                RAISE EXCEPTION ''Recorded creator industry evidence cannot be dropped.'';
            END IF;
        END';
        DROP TABLE "CreatorIndustryEvidence";
        DROP FUNCTION "CreatorIndustryEvidence_append_only"();
        DROP INDEX "ContentItems_Id_CreatorId";
        """;

    private static async Task<Outcome> RunAsync(string[] known, string connectionString, bool apply, CancellationToken ct)
    {
        string[] before;
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await Exec(connection, tx, "SET LOCAL lock_timeout = '5s'", ct);
            // Self-conflicting: a second runner (or the EF migrator) cannot read or write the history concurrently.
            await Exec(connection, tx, "LOCK TABLE public.\"__EFMigrationsHistory\" IN SHARE ROW EXCLUSIVE MODE", ct);
            before = await AppliedAsync(connection, tx, ct);
            var state = Classify(known, before);
            if (state == HistoryState.Refused) throw new InvalidOperationException("Unexpected migration history.");
            var installed = state == HistoryState.Installed;
            // Precondition: the catalog matches the history exactly (all objects present and valid, or none of them).
            if (!await VerifyAsync(connection, tx, installed, ct))
                throw new InvalidOperationException("Industry evidence catalog does not match migration history.");
            if (installed == apply) return Outcome.AlreadyPresentVerified;   // transaction disposed: nothing written

            var publicTables = await PublicTableCountAsync(connection, tx, ct);
            if (apply)
            {
                await Exec(connection, tx, CreatorIndustryEvidence.UpSql, ct);
                await using var history = new NpgsqlCommand(
                    "INSERT INTO public.\"__EFMigrationsHistory\"(\"MigrationId\",\"ProductVersion\") VALUES (@id,@version)", connection, tx);
                history.Parameters.AddWithValue("id", MigrationId);
                history.Parameters.AddWithValue("version", CustomQuoteIncrementalMigration.EfProductVersion());
                await history.ExecuteNonQueryAsync(ct);
            }
            else
            {
                await Exec(connection, tx, RollbackSql, ct);
                await using var history = new NpgsqlCommand(
                    "DELETE FROM public.\"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id", connection, tx);
                history.Parameters.AddWithValue("id", MigrationId);
                if (await history.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("History row not removed exactly once.");
            }

            // Postconditions on the SAME transaction, before COMMIT: exact history delta, catalog by definition, table count +-1.
            var after = await AppliedAsync(connection, tx, ct);
            if (!PostconditionHolds(known, before, after, apply)
                || !await VerifyAsync(connection, tx, apply, ct)
                || await PublicTableCountAsync(connection, tx, ct) != publicTables + (apply ? 1 : -1))
                throw new InvalidOperationException("Industry evidence postcondition not verified; rolled back.");
            await tx.CommitAsync(ct);
        }

        // Independent read-back after commit. A failure here is reported separately and never as a refusal.
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(ct);
            var after = await AppliedAsync(connection, null, ct);
            return PostconditionHolds(known, before, after, apply) && await VerifyAsync(connection, null, apply, ct)
                ? Outcome.Applied : Outcome.CommittedReadbackUnavailable;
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
        return after.Count == expected.Count && after.ToHashSet(StringComparer.Ordinal).SetEquals(expected)
            && Classify(known, after) == (applied ? HistoryState.Installed : HistoryState.Pending);
    }

    public static async Task<bool> VerifyAsync(string connectionString, bool installed, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return await VerifyAsync(connection, null, installed, ct);
    }

    // Same object set as the legacy runner's check, inside the caller's transaction: history row, table, both indexes on the
    // new table, the ContentItems composite index, the function, both validated constraints and the enabled trigger.
    private static async Task<bool> VerifyAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, bool installed, CancellationToken ct)
    {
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
                AND (NOT @installed OR EXISTS (SELECT 1 FROM pg_catalog.pg_index i
                    WHERE i.indexrelid = to_regclass('public."ContentItems_Id_CreatorId"') AND i.indisunique AND i.indisvalid))
            """, connection, tx);
        command.Parameters.AddWithValue("installed", installed);
        command.CommandTimeout = 10;
        return (bool)(await command.ExecuteScalarAsync(ct) ?? false);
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
}
