using System.Data;
using System.Reflection;
using Bliss.Infrastructure.Migrations;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Runtime;

// Issue #891: applies (or, while empty, rolls back) the reviewed commercial schema steps ONE AT A TIME, in order,
// without the EF migrator, so an unrelated pending migration (20261205010000_CreatorIndustryEvidence in production) is
// never touched and stays pending. Steps: 20261211060000_CustomQuotePersistence (stage 2), then
// 20261211120000_CustomQuotePayments (stage 5), then 20261212030000_CustomQuoteProduction (stage 7). Each invocation applies exactly the NEXT pending step or rolls back
// exactly the LAST applied step. Everything is decided and verified inside ONE transaction holding a self-conflicting
// lock on the EF history table, with every postcondition checked BEFORE COMMIT; a post-commit read-back failure is
// reported separately and never as a refusal.
public static class CustomQuoteIncrementalMigration
{
    public const string MigrationId = "20261211060000_CustomQuotePersistence";
    public const string PaymentsMigrationId = "20261211120000_CustomQuotePayments";
    public const string ProductionMigrationId = "20261212030000_CustomQuoteProduction";
    // The ordered commercial steps this runner may apply.
    public static readonly string[] Steps = [MigrationId, PaymentsMigrationId, ProductionMigrationId];
    // The only other migration that may be pending alongside them; it is left exactly as it is.
    public const string ToleratedPendingId = MigrationCommand.CreatorIndustryMigrationId;

    public enum HistoryState { Refused, Pending, Installed }

    public enum Outcome
    {
        Applied,                         // verified in-transaction, committed, and read back after commit
        AlreadyPresentVerified,          // nothing to do (apply) / already absent (rollback); verified
        CommittedReadbackUnavailable,    // verified in-transaction and committed; the post-commit read-back failed
    }

    public enum CatalogState
    {
        Installed,      // history row + exactly the reviewed objects of the step
        SchemaAbsent,   // stage 2 only: no history row and no "commercial" schema at all (precondition for applying it)
        OwnedAbsent,    // no history row and none of the step's own objects
    }

    // Applied history must be a subset of the known migrations; the pending set may only contain the tolerated
    // unrelated migration and commercial steps; applied steps must be a prefix of Steps. Pending if any step is pending.
    public static HistoryState Classify(IReadOnlyList<string> known, IReadOnlyList<string> applied)
    {
        if (Steps.Any(step => !known.Contains(step, StringComparer.Ordinal)) || applied.Count != applied.Distinct(StringComparer.Ordinal).Count()
            || applied.Any(x => !known.Contains(x, StringComparer.Ordinal)))
            return HistoryState.Refused;
        var pending = known.Where(x => !applied.Contains(x, StringComparer.Ordinal)).ToHashSet(StringComparer.Ordinal);
        if (pending.Any(x => x != ToleratedPendingId && !Steps.Contains(x, StringComparer.Ordinal))) return HistoryState.Refused;
        var appliedSteps = Steps.Select(step => applied.Contains(step, StringComparer.Ordinal)).ToArray();
        for (var i = 1; i < appliedSteps.Length; i++) if (appliedSteps[i] && !appliedSteps[i - 1]) return HistoryState.Refused;
        return appliedSteps.All(x => x) ? HistoryState.Installed : HistoryState.Pending;
    }

    public static string? NextStep(IReadOnlyList<string> applied) => Steps.FirstOrDefault(step => !applied.Contains(step, StringComparer.Ordinal));
    public static string? LastAppliedStep(IReadOnlyList<string> applied) => Steps.LastOrDefault(step => applied.Contains(step, StringComparer.Ordinal));

    public static Task<Outcome> ApplyOnceAsync(BlissDbContext db, string connectionString, CancellationToken ct = default) =>
        RunAsync(db.Database.GetMigrations().ToArray(), connectionString, apply: true, ct);

    // Rollback of the LAST applied step while it holds no evidence (each step's reviewed DownSql locks its tables
    // ACCESS EXCLUSIVE before its emptiness check and refuses while any evidence row exists).
    public static Task<Outcome> RollbackIfEmptyAsync(BlissDbContext db, string connectionString, CancellationToken ct = default) =>
        RunAsync(db.Database.GetMigrations().ToArray(), connectionString, apply: false, ct);

    private static string UpSql(string step) => step switch
    {
        MigrationId => CustomQuotePersistence.UpSql, PaymentsMigrationId => CustomQuotePayments.UpSql,
        ProductionMigrationId => CustomQuoteProduction.UpSql, _ => throw new InvalidOperationException("Unknown step.")
    };

    private static string DownSql(string step) => step switch
    {
        MigrationId => CustomQuotePersistence.DownSql, PaymentsMigrationId => CustomQuotePayments.DownSql,
        ProductionMigrationId => CustomQuoteProduction.DownSql, _ => throw new InvalidOperationException("Unknown step.")
    };

    private static Task<bool> VerifyStepAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, string step, CatalogState state, bool requireEmpty,
        CancellationToken ct) => step switch
    {
        MigrationId => VerifyPersistenceAsync(connection, tx, state, requireEmpty, ct),
        PaymentsMigrationId => VerifyPaymentsAsync(connection, tx, state, requireEmpty, ct),
        ProductionMigrationId => VerifyProductionAsync(connection, tx, state, requireEmpty, ct),
        _ => throw new InvalidOperationException("Unknown step.")
    };

    private static async Task<Outcome> RunAsync(string[] known, string connectionString, bool apply, CancellationToken ct)
    {
        string[] before;
        string step;
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await Exec(connection, tx, "SET LOCAL lock_timeout = '5s'", ct);
            // Self-conflicting: a second runner (or EF migrator) cannot read or write the history concurrently.
            await Exec(connection, tx, "LOCK TABLE public.\"__EFMigrationsHistory\" IN SHARE ROW EXCLUSIVE MODE", ct);
            before = await AppliedAsync(connection, tx, ct);
            if (Classify(known, before) == HistoryState.Refused) throw new InvalidOperationException("Unexpected migration history.");
            var applied = Steps.Where(x => before.Contains(x, StringComparer.Ordinal)).ToArray();
            var pendingSteps = Steps.Where(x => !before.Contains(x, StringComparer.Ordinal)).ToArray();

            // Precondition: every applied step exactly installed; every pending step's objects absent (stage 2 pending
            // requires no schema at all when applying; an already-absent rollback allows an unrelated kept schema).
            foreach (var a in applied)
                if (!await VerifyStepAsync(connection, tx, a, CatalogState.Installed, requireEmpty: false, ct))
                    throw new InvalidOperationException("Commercial catalog does not match migration history.");
            foreach (var p in pendingSteps)
                if (!await VerifyStepAsync(connection, tx, p, p == MigrationId && apply ? CatalogState.SchemaAbsent : CatalogState.OwnedAbsent, false, ct))
                    throw new InvalidOperationException("Commercial catalog does not match migration history.");

            var next = apply ? NextStep(before) : LastAppliedStep(before);
            if (next is null) return Outcome.AlreadyPresentVerified;   // transaction disposed: nothing written
            step = next;

            var publicTables = await PublicTableCountAsync(connection, tx, ct);
            if (apply)
            {
                await Exec(connection, tx, UpSql(step), ct);
                await using var history = new NpgsqlCommand(
                    "INSERT INTO public.\"__EFMigrationsHistory\"(\"MigrationId\",\"ProductVersion\") VALUES (@id,@version)", connection, tx);
                history.Parameters.AddWithValue("id", step);
                history.Parameters.AddWithValue("version", EfProductVersion());
                await history.ExecuteNonQueryAsync(ct);
            }
            else
            {
                await Exec(connection, tx, DownSql(step), ct);
                await using var history = new NpgsqlCommand(
                    "DELETE FROM public.\"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id", connection, tx);
                history.Parameters.AddWithValue("id", step);
                if (await history.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("History row not removed exactly once.");
            }

            // Postconditions on the SAME transaction, before COMMIT: exact history delta, this step installed (and
            // empty) or absent, every other step unchanged, public table count unchanged.
            var after = await AppliedAsync(connection, tx, ct);
            if (!PostconditionHolds(known, before, after, step, apply)
                || !await VerifyStepAsync(connection, tx, step, apply ? CatalogState.Installed : CatalogState.OwnedAbsent, requireEmpty: apply, ct)
                || !await OthersUnchangedAsync(connection, tx, after, step, ct)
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
            if (!PostconditionHolds(known, before, after, step, apply)
                || !await VerifyStepAsync(connection, null, step, apply ? CatalogState.Installed : CatalogState.OwnedAbsent, requireEmpty: false, ct))
                return Outcome.CommittedReadbackUnavailable;
            return Outcome.Applied;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            return Outcome.CommittedReadbackUnavailable;
        }
    }

    private static async Task<bool> OthersUnchangedAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string[] after, string changed, CancellationToken ct)
    {
        foreach (var other in Steps.Where(x => x != changed))
        {
            var installed = after.Contains(other, StringComparer.Ordinal);
            if (!await VerifyStepAsync(connection, tx, other, installed ? CatalogState.Installed : CatalogState.OwnedAbsent, false, ct)) return false;
        }
        return true;
    }

    public static bool PostconditionHolds(IReadOnlyList<string> known, IReadOnlyList<string> before, IReadOnlyList<string> after, string step, bool applied)
    {
        var expected = before.ToHashSet(StringComparer.Ordinal);
        if (applied) expected.Add(step); else expected.Remove(step);
        return after.ToHashSet(StringComparer.Ordinal).SetEquals(expected) && after.Count == expected.Count
            && Classify(known, after) != HistoryState.Refused
            && after.Contains(step, StringComparer.Ordinal) == applied;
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

    // Stage 2 state (kept for callers and tests): installed = exactly the reviewed stage 2 objects.
    public static async Task<bool> VerifyAsync(string connectionString, bool installed, bool requireEmpty, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return await VerifyPersistenceAsync(connection, null, installed ? CatalogState.Installed : CatalogState.OwnedAbsent, requireEmpty, ct);
    }

    public static async Task<bool> VerifyPaymentsAsync(string connectionString, bool installed, bool requireEmpty, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return await VerifyPaymentsAsync(connection, null, installed ? CatalogState.Installed : CatalogState.OwnedAbsent, requireEmpty, ct);
    }

    public static async Task<bool> VerifyProductionAsync(string connectionString, bool installed, bool requireEmpty, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return await VerifyProductionAsync(connection, null, installed ? CatalogState.Installed : CatalogState.OwnedAbsent, requireEmpty, ct);
    }

    public static readonly string[] ProductionRelations = ["custom_quote_production_orders", "custom_quote_production_events"];
    public static readonly string[] ProductionFunctions = ["check_production_order", "check_production_event"];

    // Stage 7 state. Installed: history row, and the two tables' columns, constraints, indexes and trigger bindings equal
    // the reviewed catalog definition, both function bodies equal the migration text, and (when required) both tables
    // are empty. Absent: no history row and none of the stage 7 tables or functions.
    private static async Task<bool> VerifyProductionAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CatalogState state, bool requireEmpty,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            WITH n AS (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname = 'commercial'),
            history AS (SELECT EXISTS (SELECT 1 FROM public."__EFMigrationsHistory" WHERE "MigrationId" = @id) AS present),
            owned AS (
                SELECT (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relname = ANY(@relations))
                     + (SELECT count(*) FROM pg_catalog.pg_proc p, n WHERE p.pronamespace = n.oid AND p.proname = ANY(@functions)) AS objects)
            SELECT CASE @state
              WHEN 'Installed' THEN (SELECT present FROM history) AND (SELECT objects FROM owned) = 4
              ELSE NOT (SELECT present FROM history) AND (SELECT objects FROM owned) = 0
            END
            """, connection, tx) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("id", ProductionMigrationId);
        command.Parameters.AddWithValue("state", state.ToString());
        command.Parameters.AddWithValue("relations", ProductionRelations);
        command.Parameters.AddWithValue("functions", ProductionFunctions);
        if (!(bool)(await command.ExecuteScalarAsync(ct) ?? false)) return false;
        if (state != CatalogState.Installed) return true;
        await using (var catalog = new NpgsqlCommand(CustomQuoteProduction.CatalogQuery, connection, tx) { CommandTimeout = 10 })
        {
            var lines = new List<string>();
            await using var reader = await catalog.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) lines.Add(reader.GetString(0));
            if (!lines.SequenceEqual(CustomQuoteProduction.CatalogDefinition, StringComparer.Ordinal)) return false;
        }
        if (!await BodiesMatchAsync(connection, tx, CustomQuotePayments.FunctionBodies(CustomQuoteProduction.UpSql), ct)) return false;
        if (!requireEmpty) return true;
        await using var empty = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM commercial.custom_quote_production_orders) + (SELECT count(*) FROM commercial.custom_quote_production_events) = 0
            """, connection, tx) { CommandTimeout = 10 };
        return (bool)(await empty.ExecuteScalarAsync(ct) ?? false);
    }

    public static readonly string[] OwnedRelations =
        ["custom_quote_offers", "custom_quote_acceptances", "custom_quote_receipt_outcomes", "custom_quote_settled_by_currency"];
    public static readonly string[] OwnedFunctions = ["reject_mutation", "lock_quote", "check_offer_issue", "check_acceptance", "check_settlement"];
    public static readonly string[] OwnedTriggers =
    [
        "custom_quote_acceptances_check", "custom_quote_acceptances_no_mutation", "custom_quote_acceptances_no_truncate",
        "custom_quote_offers_issue_check", "custom_quote_offers_no_mutation", "custom_quote_offers_no_truncate",
        "custom_quote_receipt_outcomes_check", "custom_quote_receipt_outcomes_no_mutation", "custom_quote_receipt_outcomes_no_truncate",
    ];

    public static readonly string[] PaymentRelations =
        ["custom_quote_payment_instructions", "custom_quote_payment_bindings", "custom_quote_payment_events"];
    public static readonly string[] PaymentFunctions = ["check_payment_instruction", "check_payment_binding", "check_payment_event"];
    public static readonly string[] PaymentTriggers =
    [
        "custom_quote_payment_bindings_check", "custom_quote_payment_bindings_no_mutation", "custom_quote_payment_bindings_no_truncate",
        "custom_quote_payment_events_check", "custom_quote_payment_events_no_mutation", "custom_quote_payment_events_no_truncate",
        "custom_quote_payment_instructions_check", "custom_quote_payment_instructions_no_mutation", "custom_quote_payment_instructions_no_truncate",
    ];

    // Stage 5 state. Installed: history row, the 3 tables, 3 functions, exactly the 9 named enabled triggers on them, the
    // two partial unique payment-link indexes, and the scoped settlement check (pre-recorded session + linked intent).
    // Absent: no history row, none of those objects, and the stage 2 settlement check restored.
    private static async Task<bool> VerifyPaymentsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CatalogState state, bool requireEmpty,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            WITH n AS (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname = 'commercial'),
            history AS (SELECT EXISTS (SELECT 1 FROM public."__EFMigrationsHistory" WHERE "MigrationId" = @id) AS present),
            settle AS (SELECT p.prosrc FROM pg_catalog.pg_proc p, n WHERE p.pronamespace = n.oid AND p.proname = 'check_settlement'),
            owned AS (
                SELECT (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relname = ANY(@relations))
                     + (SELECT count(*) FROM pg_catalog.pg_proc p, n WHERE p.pronamespace = n.oid AND p.proname = ANY(@functions)) AS objects),
            links AS (
                SELECT c.relname, i.indisunique AND i.indisvalid
                       AND replace(pg_catalog.pg_get_expr(i.indpred, i.indrelid), ' ', '') = '((event)::text=''PAYMENT_LINKED''::text)' AS reviewed,
                       (SELECT string_agg(a.attname, ',' ORDER BY k.ord) FROM unnest(i.indkey) WITH ORDINALITY k(attnum, ord)
                        JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum) AS columns
                FROM pg_catalog.pg_index i JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid, n
                WHERE c.relnamespace = n.oid AND c.relname LIKE 'custom\_quote\_one\_payment\_link\_per\_%')
            SELECT CASE @state
              WHEN 'Installed' THEN (SELECT present FROM history)
                AND (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relkind = 'r' AND c.relname = ANY(@relations)) = 3
                AND (SELECT count(*) FROM pg_catalog.pg_proc p, n WHERE p.pronamespace = n.oid AND p.proname = ANY(@functions)) = 3
                AND (SELECT array_agg(t.tgname::text ORDER BY t.tgname) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid, n
                     WHERE c.relnamespace = n.oid AND NOT t.tgisinternal AND t.tgenabled = 'O' AND c.relname = ANY(@relations)) = @triggers
                AND (SELECT count(*) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid, n
                     WHERE c.relnamespace = n.oid AND NOT t.tgisinternal AND c.relname = ANY(@relations)) = 9
                AND (SELECT count(*) FROM links WHERE reviewed AND (
                        (relname = 'custom_quote_one_payment_link_per_intent' AND columns = 'provider,payment_intent_id')
                     OR (relname = 'custom_quote_one_payment_link_per_instruction' AND columns = 'instruction_id'))) = 2
                AND (SELECT count(*) FROM links) = 2
                AND (SELECT count(*) FROM settle WHERE position('QUOTE_SETTLEMENT_NOT_PRE_RECORDED' IN prosrc) > 0) = 1
              ELSE NOT (SELECT present FROM history) AND (SELECT objects FROM owned) = 0
                AND NOT EXISTS (SELECT 1 FROM settle WHERE position('QUOTE_SETTLEMENT_NOT_PRE_RECORDED' IN prosrc) > 0)
            END
            """, connection, tx);
        command.Parameters.AddWithValue("id", PaymentsMigrationId);
        command.Parameters.AddWithValue("state", state.ToString());
        command.Parameters.AddWithValue("relations", PaymentRelations);
        command.Parameters.AddWithValue("functions", PaymentFunctions);
        command.Parameters.AddWithValue("triggers", PaymentTriggers.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        command.CommandTimeout = 10;
        if (!(bool)(await command.ExecuteScalarAsync(ct) ?? false)) return false;
        if (state != CatalogState.Installed) return true;
        // By definition, not by name: every column, constraint, index and trigger binding equals the reviewed catalog,
        // and every function body equals the migration text exactly.
        if (!(await CatalogLinesAsync(connection, tx, ct)).SequenceEqual(CustomQuotePayments.CatalogDefinition, StringComparer.Ordinal)) return false;
        if (!await BodiesMatchAsync(connection, tx, CustomQuotePayments.FunctionBodies(CustomQuotePayments.UpSql), ct)) return false;
        if (!requireEmpty) return true;
        await using var empty = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM commercial.custom_quote_payment_instructions) + (SELECT count(*) FROM commercial.custom_quote_payment_bindings)
                 + (SELECT count(*) FROM commercial.custom_quote_payment_events) = 0
            """, connection, tx);
        empty.CommandTimeout = 10;
        return (bool)(await empty.ExecuteScalarAsync(ct) ?? false);
    }

    private static async Task<bool> VerifyPersistenceAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CatalogState state, bool requireEmpty,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            WITH n AS (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname = 'commercial'),
            receipts AS (SELECT c.oid FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relname = 'custom_quote_receipt_outcomes'),
            settlement AS (
                SELECT c.relname, i.indisunique AND i.indisvalid AND i.indrelid = (SELECT oid FROM receipts)
                       AND replace(pg_catalog.pg_get_expr(i.indpred, i.indrelid), ' ', '') = '((outcome)::text=''MATCHED''::text)' AS reviewed,
                       (SELECT string_agg(a.attname, ',' ORDER BY k.ord) FROM unnest(i.indkey) WITH ORDINALITY k(attnum, ord)
                        JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum) AS columns
                FROM pg_catalog.pg_index i JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid, n
                WHERE c.relnamespace = n.oid AND c.relname LIKE 'custom\_quote\_one\_settlement\_per\_%'),
            history AS (SELECT EXISTS (SELECT 1 FROM public."__EFMigrationsHistory" WHERE "MigrationId" = @id) AS present),
            owned AS (
                SELECT (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relname = ANY(@relations))
                     + (SELECT count(*) FROM pg_catalog.pg_proc p, n WHERE p.pronamespace = n.oid AND p.proname = ANY(@functions)) AS objects)
            SELECT CASE @state
              WHEN 'SchemaAbsent' THEN NOT (SELECT present FROM history) AND NOT EXISTS (SELECT 1 FROM n)
              WHEN 'OwnedAbsent' THEN NOT (SELECT present FROM history) AND (SELECT objects FROM owned) = 0
              ELSE (SELECT present FROM history) AND EXISTS (SELECT 1 FROM n)
                AND (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relkind = 'r'
                     AND c.relname IN ('custom_quote_offers','custom_quote_acceptances','custom_quote_receipt_outcomes')) = 3
                AND (SELECT count(*) FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relkind = 'v'
                     AND c.relname = 'custom_quote_settled_by_currency') = 1
                AND (SELECT count(*) FROM pg_catalog.pg_proc p, n WHERE p.pronamespace = n.oid AND p.proname = ANY(@functions)) = 5
                AND (SELECT array_agg(t.tgname::text ORDER BY t.tgname) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid, n
                     WHERE c.relnamespace = n.oid AND NOT t.tgisinternal AND t.tgenabled = 'O'
                       AND c.relname IN ('custom_quote_offers','custom_quote_acceptances','custom_quote_receipt_outcomes')) = @triggers
                AND (SELECT count(*) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid, n
                     WHERE c.relnamespace = n.oid AND NOT t.tgisinternal
                       AND c.relname IN ('custom_quote_offers','custom_quote_acceptances','custom_quote_receipt_outcomes')) = 9
                AND (SELECT count(*) FROM settlement WHERE reviewed AND (
                        (relname = 'custom_quote_one_settlement_per_offer' AND columns = 'offer_id')
                     OR (relname = 'custom_quote_one_settlement_per_payment' AND columns = 'provider,provider_payment_reference')
                     OR (relname = 'custom_quote_one_settlement_per_receipt' AND columns = 'provider,receipt_id'))) = 3
                AND (SELECT count(*) FROM settlement) = 3
            END
            """, connection, tx);
        command.Parameters.AddWithValue("id", MigrationId);
        command.Parameters.AddWithValue("state", state.ToString());
        command.Parameters.AddWithValue("relations", OwnedRelations);
        command.Parameters.AddWithValue("functions", OwnedFunctions);
        command.Parameters.AddWithValue("triggers", OwnedTriggers.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        command.CommandTimeout = 10;
        if (!(bool)(await command.ExecuteScalarAsync(ct) ?? false)) return false;
        if (state != CatalogState.Installed) return true;
        // Function bodies exactly as reviewed; check_settlement is the stage 2 body, or the stage 5 body once stage 5 replaced it.
        var stage2 = CustomQuotePayments.FunctionBodies(CustomQuotePersistence.UpSql);
        var stage5Settlement = CustomQuotePayments.FunctionBodies(CustomQuotePayments.UpSql)["check_settlement"];
        var bodies = await BodiesAsync(connection, tx, stage2.Keys.ToArray(), ct);
        foreach (var (name, body) in stage2)
            if (!bodies.TryGetValue(name, out var actual) || actual != body && !(name == "check_settlement" && actual == stage5Settlement))
                return false;
        if (!requireEmpty) return true;
        await using var empty = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM commercial.custom_quote_offers) + (SELECT count(*) FROM commercial.custom_quote_acceptances)
                 + (SELECT count(*) FROM commercial.custom_quote_receipt_outcomes) = 0
            """, connection, tx);
        empty.CommandTimeout = 10;
        return (bool)(await empty.ExecuteScalarAsync(ct) ?? false);
    }

    private static async Task<string[]> CatalogLinesAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(CustomQuotePayments.CatalogQuery, connection, tx) { CommandTimeout = 10 };
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) lines.Add(reader.GetString(0));
        return lines.ToArray();
    }

    private static async Task<Dictionary<string, string>> BodiesAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, string[] names, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT p.proname, p.prosrc FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = 'commercial' AND p.proname = ANY(@names)
            """, connection, tx) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("names", names);
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!bodies.TryAdd(reader.GetString(0), reader.GetString(1))) bodies[reader.GetString(0)] = "\u0000overloaded";
        return bodies;
    }

    private static async Task<bool> BodiesMatchAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, IReadOnlyDictionary<string, string> expected,
        CancellationToken ct)
    {
        var actual = await BodiesAsync(connection, tx, expected.Keys.ToArray(), ct);
        return expected.All(e => actual.TryGetValue(e.Key, out var body) && body == e.Value);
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
