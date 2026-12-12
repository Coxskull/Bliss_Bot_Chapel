using System.Data;
using Npgsql;

namespace Bliss.Api.Runtime;

/// <summary>
/// AGM-015 T01: one additive reference-data row, the Tangub City, Philippines market (PHP), needed before staff can queue
/// a research run for the captured Tangub tariff. Not a benchmark, price, fixture or quote. One-shot, idempotent,
/// owner-gated (<c>--migrate --economics-reference-market</c>), run without the EF migrator so no pending schema migration
/// is touched. Existing rows are never changed: a conflicting row with the same code or id refuses.
/// </summary>
public static class EconomicsReferenceMarketInstaller
{
    public static readonly Guid MarketId = Guid.Parse("a1fa0215-ec01-4000-8000-0000000000a1");
    public const string CountryCode = "PH";
    public const string CityName = "Tangub City";
    public const string MarketCode = "PH-TANGUB-CITY";
    public const string CurrencyCode = "PHP";

    public enum Outcome { Inserted, AlreadyPresentVerified, CommittedReadbackUnavailable }

    private sealed record Row(Guid Id, string CountryCode, string? CityName, string? MetroName, string MarketCode, string CurrencyCode, bool IsActive);

    private static readonly Row Expected = new(MarketId, CountryCode, CityName, null, MarketCode, CurrencyCode, true);

    public static async Task<Outcome> ApplyOnceAsync(string connectionString, CancellationToken ct = default)
    {
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await Exec(connection, tx, "SET LOCAL lock_timeout = '5s'", ct);
            await Exec(connection, tx, "SELECT pg_advisory_xact_lock(hashtextextended('bliss:economics-reference-market', 0))", ct);
            await RequireTableShapeAsync(connection, tx, ct);
            var existing = await MatchingRowsAsync(connection, tx, ct);
            if (existing.Count > 0)
            {
                // The same code or id already exists: verify it is exactly this market, never modify it.
                if (existing.Count == 1 && existing[0] == Expected)
                {
                    await tx.RollbackAsync(ct);
                    return Outcome.AlreadyPresentVerified;
                }
                throw new InvalidOperationException("A conflicting market already uses this code or id; nothing was changed.");
            }
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO "GeographicMarkets" ("Id","CountryCode","CityName","MetroName","MarketCode","CurrencyCode","IsActive","CreatedAt")
                VALUES (@id,@country,@city,NULL,@code,@currency,TRUE,now())
                """, connection, tx))
            {
                insert.Parameters.AddWithValue("id", MarketId);
                insert.Parameters.AddWithValue("country", CountryCode);
                insert.Parameters.AddWithValue("city", CityName);
                insert.Parameters.AddWithValue("code", MarketCode);
                insert.Parameters.AddWithValue("currency", CurrencyCode);
                if (await insert.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Reference market insert failed.");
            }
            var inserted = await MatchingRowsAsync(connection, tx, ct);
            if (inserted.Count != 1 || inserted[0] != Expected) throw new InvalidOperationException("Reference market not verified before commit.");
            await tx.CommitAsync(ct);
        }
        try
        {
            await using var readback = new NpgsqlConnection(connectionString);
            await readback.OpenAsync(ct);
            var rows = await MatchingRowsAsync(readback, null, ct);
            return rows.Count == 1 && rows[0] == Expected ? Outcome.Inserted : Outcome.CommittedReadbackUnavailable;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            return Outcome.CommittedReadbackUnavailable;
        }
    }

    // The existing GeographicMarkets columns this installer writes, with their types and the unique code index.
    private static async Task RequireTableShapeAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT
              (SELECT count(*) FROM information_schema.columns c
                WHERE c.table_schema = current_schema() AND c.table_name = 'GeographicMarkets'
                  AND (c.column_name, c.data_type) IN (('Id','uuid'),('CountryCode','character varying'),('CityName','character varying'),
                    ('MetroName','character varying'),('MarketCode','character varying'),('CurrencyCode','character varying'),
                    ('IsActive','boolean'),('CreatedAt','timestamp with time zone'))),
              (SELECT count(*) FROM pg_indexes i
                WHERE i.schemaname = current_schema() AND i.tablename = 'GeographicMarkets'
                  AND i.indexdef LIKE 'CREATE UNIQUE INDEX %' AND i.indexdef LIKE '%("MarketCode")%')
            """, connection, tx);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.GetInt64(0) != 8 || reader.GetInt64(1) != 1)
            throw new InvalidOperationException("GeographicMarkets does not have the expected shape.");
    }

    private static async Task<List<Row>> MatchingRowsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT "Id","CountryCode","CityName","MetroName","MarketCode","CurrencyCode","IsActive"
            FROM "GeographicMarkets" WHERE "MarketCode" = @code OR "Id" = @id ORDER BY "Id"
            """, connection, tx);
        command.Parameters.AddWithValue("code", MarketCode);
        command.Parameters.AddWithValue("id", MarketId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Row>();
        while (await reader.ReadAsync(ct))
            rows.Add(new Row(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetBoolean(6)));
        return rows;
    }

    private static async Task Exec(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync(ct);
    }
}
