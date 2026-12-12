using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Bliss.Domain.Commercial;
using Npgsql;

namespace Bliss.Api.Operations;

/// <summary>
/// AGM-015 T02: the authenticated advertiser's own stated budget for ONE advertiser opportunity (the scope a quote is
/// written against), in exact minor units of one ISO 4217 currency, with the opportunity's market country recorded at
/// statement time. Append-only. Scope and semantics:
/// - The current budget for (advertiser, opportunity) is the latest statement for exactly that pair. There is no
///   fallback to another opportunity, campaign or advertiser-wide row, and no time-based expiry: a statement stays
///   current until the customer states a newer one for the same scope.
/// - The desk evaluates the quote against it only in the quote's own currency and market; a different currency or
///   market is reported as a mismatch (never converted, never skipped in favour of an older matching row).
/// - The budget never changes a price or the customer terms. Its record id is bound into the staff preview digest, so a
///   statement made after a preview makes issuance refuse (PREVIEW_CHANGED); issuance reads it inside the issuing
///   transaction.
/// - Amounts are parsed from the customer's exact major-unit decimal using the ISO 4217 exponent (e.g. IDR 2). Legacy
///   public-intake minor amounts (different exponent conventions, unauthenticated) are never copied in.
/// Stored in schema "commercial" by its own guarded one-shot installer (--migrate --customer-budget-statements).
/// </summary>
public static class CustomerBudgetStatements
{
    public const string Source = "ADVERTISER_BUDGET_STATEMENT";
    public const string TableName = "commercial.customer_budget_statements";
    public const long MaximumMinor = 9_000_000_000_000_000;   // within bigint and the composer's long arithmetic

    public const string Ddl = """
        CREATE TABLE commercial.customer_budget_statements (
            id uuid PRIMARY KEY,
            advertiser_id uuid NOT NULL,
            advertiser_opportunity_id uuid NOT NULL,
            market_country_code char(2) NOT NULL CHECK (market_country_code ~ '^[A-Z]{2}$'),
            campaign_id uuid NULL,
            amount_minor bigint NOT NULL CHECK (amount_minor > 0),
            currency_code char(3) NOT NULL CHECK (currency_code ~ '^[A-Z]{3}$'),
            currency_exponent smallint NOT NULL CHECK (currency_exponent BETWEEN 0 AND 4),
            stated_by_subject text NOT NULL CHECK (length(stated_by_subject) BETWEEN 1 AND 256),
            idempotency_key text NOT NULL CHECK (length(idempotency_key) BETWEEN 8 AND 128),
            stated_at timestamptz NOT NULL DEFAULT now(),
            CONSTRAINT customer_budget_statements_idempotency UNIQUE (stated_by_subject, idempotency_key)
        );
        CREATE INDEX customer_budget_statements_latest ON commercial.customer_budget_statements
            (advertiser_id, advertiser_opportunity_id, stated_at DESC, id DESC);
        CREATE FUNCTION commercial.customer_budget_statements_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION 'customer_budget_statements is append-only'; END $$;
        CREATE TRIGGER customer_budget_statements_no_update BEFORE UPDATE OR DELETE ON commercial.customer_budget_statements
            FOR EACH ROW EXECUTE FUNCTION commercial.customer_budget_statements_append_only();
        CREATE TRIGGER customer_budget_statements_no_truncate BEFORE TRUNCATE ON commercial.customer_budget_statements
            FOR EACH STATEMENT EXECUTE FUNCTION commercial.customer_budget_statements_append_only();
        """;

    public sealed record Scope(Guid AdvertiserId, Guid OpportunityId, string MarketCountryCode, Guid? CampaignId);

    public sealed record Statement(Guid Id, Guid AdvertiserId, Guid OpportunityId, string MarketCountryCode, Guid? CampaignId,
        long AmountMinor, string CurrencyCode, int CurrencyExponent, DateTime StatedAt)
    {
        public decimal Amount => AmountMinor / Pow10(CurrencyExponent);
    }

    public enum Outcome { Created, Replay, IdempotencyConflict }

    private static readonly Regex ExactDecimal = new(@"\A(0|[1-9][0-9]{0,15})(\.[0-9]{1,4})?\z", RegexOptions.CultureInvariant);

    private static decimal Pow10(int exponent) => exponent switch { 0 => 1m, 1 => 10m, 2 => 100m, 3 => 1000m, _ => 10000m };

    /// <summary>An exact decimal string in the currency's minor units, or a refusal code (no rounding, no conversion).</summary>
    public static bool TryParse(string? amount, string? currency, out long minor, out int exponent, out string? refusal)
    {
        minor = 0; exponent = 0; refusal = null;
        var code = currency?.Trim().ToUpperInvariant();
        if (code is null || !Iso4217.TryExponent(code, out exponent)) { refusal = "CURRENCY_UNSUPPORTED"; return false; }
        if (amount is null || !ExactDecimal.IsMatch(amount)) { refusal = "BUDGET_AMOUNT_NOT_EXACT_DECIMAL"; return false; }
        var value = decimal.Parse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        var scaled = value * Pow10(exponent);
        if (scaled != decimal.Truncate(scaled)) { refusal = "BUDGET_AMOUNT_NOT_EXACT_MINOR_UNITS"; return false; }
        if (scaled <= 0 || scaled > MaximumMinor) { refusal = "BUDGET_AMOUNT_OUT_OF_RANGE"; return false; }
        minor = (long)scaled;
        return true;
    }

    public static async Task<bool> SchemaPresentAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass('commercial.customer_budget_statements') IS NOT NULL", connection);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public static async Task<(Outcome Outcome, Statement? Statement)> StateAsync(NpgsqlConnection connection, Scope scope,
        long amountMinor, string currency, int exponent, string subject, string idempotencyKey, CancellationToken ct)
    {
        if (scope.AdvertiserId == Guid.Empty || scope.OpportunityId == Guid.Empty || scope.MarketCountryCode is not { Length: 2 })
            throw new ArgumentException("Explicit advertiser, opportunity and market scope required.");
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@k, 0))", connection, tx))
        {
            lockCommand.Parameters.AddWithValue("k", "bliss:customer-budget:" + subject + ":" + idempotencyKey);
            await lockCommand.ExecuteNonQueryAsync(ct);
        }
        await using (var find = new NpgsqlCommand($"SELECT {Columns} FROM {TableName} WHERE stated_by_subject = @s AND idempotency_key = @k", connection, tx))
        {
            find.Parameters.AddWithValue("s", subject);
            find.Parameters.AddWithValue("k", idempotencyKey);
            await using var reader = await find.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var existing = Read(reader);
                await reader.CloseAsync();
                await tx.RollbackAsync(ct);
                // A key names one statement: the same request replays, any difference is refused.
                return existing.AdvertiserId == scope.AdvertiserId && existing.OpportunityId == scope.OpportunityId
                    && existing.MarketCountryCode == scope.MarketCountryCode && existing.CampaignId == scope.CampaignId
                    && existing.AmountMinor == amountMinor
                    && existing.CurrencyCode == currency && existing.CurrencyExponent == exponent
                    ? (Outcome.Replay, existing) : (Outcome.IdempotencyConflict, null);
            }
        }
        Statement created;
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO {TableName} (id, advertiser_id, advertiser_opportunity_id, market_country_code, campaign_id, amount_minor,
                currency_code, currency_exponent, stated_by_subject, idempotency_key)
            VALUES (@id, @a, @o, @mc, @c, @m, @cur, @e, @s, @k) RETURNING {Columns}
            """, connection, tx))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("a", scope.AdvertiserId);
            insert.Parameters.AddWithValue("o", scope.OpportunityId);
            insert.Parameters.AddWithValue("mc", scope.MarketCountryCode);
            insert.Parameters.AddWithValue("c", (object?)scope.CampaignId ?? DBNull.Value);
            insert.Parameters.AddWithValue("m", amountMinor);
            insert.Parameters.AddWithValue("cur", currency);
            insert.Parameters.AddWithValue("e", (short)exponent);
            insert.Parameters.AddWithValue("s", subject);
            insert.Parameters.AddWithValue("k", idempotencyKey);
            await using var reader = await insert.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            created = Read(reader);
        }
        await tx.CommitAsync(ct);
        return (Outcome.Created, created);
    }

    /// <summary>The current budget for exactly (advertiser, opportunity): the latest statement for that pair, or null (none
    /// stated, or schema not installed). Read on the caller's connection and, when given, inside its transaction.</summary>
    public static async Task<Statement?> LatestAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid advertiserId,
        Guid opportunityId, CancellationToken ct)
    {
        await using (var present = new NpgsqlCommand("SELECT to_regclass('commercial.customer_budget_statements') IS NOT NULL", connection, tx))
            if (!(bool)(await present.ExecuteScalarAsync(ct))!) return null;
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {TableName} WHERE advertiser_id = @a AND advertiser_opportunity_id = @o ORDER BY stated_at DESC, id DESC LIMIT 1",
            connection, tx);
        command.Parameters.AddWithValue("a", advertiserId);
        command.Parameters.AddWithValue("o", opportunityId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    /// <summary>The advertiser's most recent statements (bounded), newest first, for staff review.</summary>
    public static async Task<IReadOnlyList<Statement>> ForAdvertiserAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        Guid advertiserId, int limit, CancellationToken ct)
    {
        await using (var present = new NpgsqlCommand("SELECT to_regclass('commercial.customer_budget_statements') IS NOT NULL", connection, tx))
            if (!(bool)(await present.ExecuteScalarAsync(ct))!) return [];
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {TableName} WHERE advertiser_id = @a ORDER BY stated_at DESC, id DESC LIMIT @n", connection, tx);
        command.Parameters.AddWithValue("a", advertiserId);
        command.Parameters.AddWithValue("n", Math.Clamp(limit, 1, 50));
        var rows = new List<Statement>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(Read(reader));
        return rows;
    }

    /// <summary>One statement by id (immutable), or null; read on the caller's connection and transaction.</summary>
    public static async Task<Statement?> ByIdAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid id, CancellationToken ct)
    {
        await using (var present = new NpgsqlCommand("SELECT to_regclass('commercial.customer_budget_statements') IS NOT NULL", connection, tx))
            if (!(bool)(await present.ExecuteScalarAsync(ct))!) return null;
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {TableName} WHERE id = @id", connection, tx);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    private const string Columns =
        "id, advertiser_id, advertiser_opportunity_id, market_country_code, campaign_id, amount_minor, currency_code, currency_exponent, stated_at";

    private static Statement Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3),
        r.IsDBNull(4) ? null : r.GetGuid(4), r.GetInt64(5), r.GetString(6), r.GetInt16(7), r.GetDateTime(8));

    // ---- Guarded one-shot installer (no EF migrator; no other object touched) ----

    public enum InstallOutcome { Installed, AlreadyPresentVerified }

    public static async Task<InstallOutcome> InstallOnceAsync(string connectionString, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await Exec(connection, tx, "SET LOCAL lock_timeout = '5s'", ct);
        await Exec(connection, tx, "SELECT pg_advisory_xact_lock(hashtextextended('bliss:customer-budget-statements-install', 0))", ct);
        if (!await ScalarBool(connection, tx, "SELECT to_regnamespace('commercial') IS NOT NULL", ct))
            throw new InvalidOperationException("Schema commercial is not installed.");
        if (await ScalarBool(connection, tx, "SELECT to_regclass('commercial.customer_budget_statements') IS NOT NULL", ct))
        {
            if (!await ShapeVerifiedAsync(connection, tx, ct)) throw new InvalidOperationException("Existing table has an unexpected shape.");
            await tx.RollbackAsync(ct);
            return InstallOutcome.AlreadyPresentVerified;
        }
        await Exec(connection, tx, Ddl, ct);
        if (!await ShapeVerifiedAsync(connection, tx, ct)) throw new InvalidOperationException("Installed table not verified.");
        await tx.CommitAsync(ct);
        return InstallOutcome.Installed;
    }

    public static async Task<bool> ShapeVerifiedAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT
              (SELECT count(*) FROM information_schema.columns WHERE table_schema = 'commercial' AND table_name = 'customer_budget_statements'),
              (SELECT count(*) FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'commercial' AND c.relname = 'customer_budget_statements' AND NOT t.tgisinternal AND t.tgenabled <> 'D'),
              (SELECT count(*) FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'commercial' AND c.relname = 'customer_budget_statements' AND k.contype = 'u'
                  AND k.conname = 'customer_budget_statements_idempotency')
            """, connection, tx);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && reader.GetInt64(0) == 11 && reader.GetInt64(1) == 2 && reader.GetInt64(2) == 1;
    }

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, c, tx);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> ScalarBool(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, c, tx);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }
}
