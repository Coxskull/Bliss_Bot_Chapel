using System.Data;
using Bliss.Domain.Commercial;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Bliss.Api.Operations;

// Issue #891 stage 7: opens a custom-quote production order and records its production lifecycle. The database triggers
// (migration 20261212030000_CustomQuoteProduction) are the authority: an order opens only on exactly one verified
// MATCHED settlement with no held or contradicting payment evidence and the offer's stored terms digest; events follow
// the lifecycle in order. Replays by (staff subject, idempotency key) return the original result; a conflicting reuse
// of a key is refused. Default-off (Runtime:CustomQuoteProductionLifecycle:Enabled). Nothing here manufactures, delivers,
// charges or contacts anyone.
public static class CustomQuoteProductionStore
{
    public const string EnabledKey = "Runtime:CustomQuoteProductionLifecycle:Enabled";
    public static bool Enabled(IConfiguration config) => config.GetValue<bool>(EnabledKey);

    public sealed record Result(string Outcome, Guid? Id, bool Replay)
    {
        public bool Ok => Outcome is "OPENED" or "RECORDED";
    }

    private static string? DatabaseRefusal(PostgresException e) =>
        e.SqlState == "P0001" && e.MessageText.StartsWith("PRODUCTION_", StringComparison.Ordinal) ? e.MessageText : null;

    public static async Task<Result> OpenAsync(string connectionString, Guid offerId, string subject, string idempotencyKey, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var replay = new NpgsqlCommand("""
            SELECT id, offer_id FROM commercial.custom_quote_production_orders WHERE opened_by_subject = @s AND idempotency_key = @k
            """, c, tx) { CommandTimeout = 10 })
        {
            replay.Parameters.AddWithValue("s", subject);
            replay.Parameters.AddWithValue("k", idempotencyKey);
            await using var r = await replay.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                return r.GetGuid(1) == offerId ? new("OPENED", r.GetGuid(0), true) : new("IDEMPOTENCY_CONFLICT", null, false);
        }
        await using (var existing = new NpgsqlCommand("SELECT id FROM commercial.custom_quote_production_orders WHERE offer_id = @o", c, tx) { CommandTimeout = 10 })
        {
            existing.Parameters.AddWithValue("o", offerId);
            if (await existing.ExecuteScalarAsync(ct) is Guid id) return new("PRODUCTION_ORDER_EXISTS", id, false);
        }
        Guid? settlement = null;
        string? terms = null;
        await using (var read = new NpgsqlCommand("""
            SELECT (SELECT r.id FROM commercial.custom_quote_receipt_outcomes r WHERE r.offer_id = o.id AND r.outcome = 'MATCHED' LIMIT 1),
                   (SELECT x->>'termsSha256' FROM jsonb_array_elements(o.cost_evidence) x WHERE x->>'kind' = 'CUSTOMER_TERMS' LIMIT 1)
            FROM commercial.custom_quote_offers o WHERE o.id = @o
            """, c, tx) { CommandTimeout = 10 })
        {
            read.Parameters.AddWithValue("o", offerId);
            await using var r = await read.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return new("PRODUCTION_OFFER_NOT_FOUND", null, false);
            settlement = r.IsDBNull(0) ? null : r.GetGuid(0);
            terms = r.IsDBNull(1) ? null : r.GetString(1);
        }
        if (settlement is null) return new("PRODUCTION_SETTLEMENT_NOT_MATCHED", null, false);
        if (terms is null) return new("PRODUCTION_TERMS_MISMATCH", null, false);
        var orderId = Guid.NewGuid();
        try
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO commercial.custom_quote_production_orders(id, offer_id, settlement_outcome_id, terms_sha256, opened_by_subject, idempotency_key)
                VALUES (@id, @o, @s, @t, @by, @k)
                """, c, tx) { CommandTimeout = 10 };
            insert.Parameters.AddWithValue("id", orderId);
            insert.Parameters.AddWithValue("o", offerId);
            insert.Parameters.AddWithValue("s", settlement.Value);
            insert.Parameters.AddWithValue("t", terms);
            insert.Parameters.AddWithValue("by", subject);
            insert.Parameters.AddWithValue("k", idempotencyKey);
            await insert.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return new("OPENED", orderId, false);
        }
        catch (PostgresException e) when (DatabaseRefusal(e) is { } code) { return new(code, null, false); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return new("PRODUCTION_ORDER_CONCURRENT", null, false); }
    }

    public static async Task<Result> RecordAsync(string connectionString, Guid orderId, string productionEvent, string? artifactSha256,
        string? reference, string subject, string idempotencyKey, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var replay = new NpgsqlCommand("""
            SELECT id, order_id, event, artifact_sha256, reference FROM commercial.custom_quote_production_events
            WHERE recorded_by_subject = @s AND idempotency_key = @k
            """, c, tx) { CommandTimeout = 10 })
        {
            replay.Parameters.AddWithValue("s", subject);
            replay.Parameters.AddWithValue("k", idempotencyKey);
            await using var r = await replay.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                var same = r.GetGuid(1) == orderId && r.GetString(2) == productionEvent
                    && (r.IsDBNull(3) ? null : r.GetString(3).Trim()) == artifactSha256 && (r.IsDBNull(4) ? null : r.GetString(4)) == reference;
                return same ? new("RECORDED", r.GetGuid(0), true) : new("IDEMPOTENCY_CONFLICT", null, false);
            }
        }
        var eventId = Guid.NewGuid();
        try
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO commercial.custom_quote_production_events(id, order_id, sequence, event, artifact_sha256, reference, recorded_by_subject, idempotency_key)
                SELECT @id, @order, coalesce(max(sequence), 0) + 1, @event, @artifact, @reference, @by, @k
                FROM commercial.custom_quote_production_events WHERE order_id = @order
                """, c, tx) { CommandTimeout = 10 };
            insert.Parameters.AddWithValue("id", eventId);
            insert.Parameters.AddWithValue("order", orderId);
            insert.Parameters.AddWithValue("event", productionEvent);
            insert.Parameters.AddWithValue("artifact", (object?)artifactSha256 ?? DBNull.Value);
            insert.Parameters.AddWithValue("reference", (object?)reference ?? DBNull.Value);
            insert.Parameters.AddWithValue("by", subject);
            insert.Parameters.AddWithValue("k", idempotencyKey);
            await insert.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return new("RECORDED", eventId, false);
        }
        catch (PostgresException e) when (DatabaseRefusal(e) is { } code) { return new(code, null, false); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return new("PRODUCTION_EVENT_CONCURRENT", null, false); }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation)
        {
            return new(e.SqlState == PostgresErrorCodes.ForeignKeyViolation ? "PRODUCTION_ORDER_NOT_FOUND" : "PRODUCTION_EVENT_INVALID", null, false);
        }
    }
    // The customer's own acceptance of the delivered advertisement: only for an order of an offer belonging to this
    // advertiser, only when the latest progress stage is DELIVERED, and only for the exact delivered artifact digest the
    // customer was shown (recorded in the event reference). Staff can never record this event.
    public static async Task<Result> CustomerAcceptDeliveryAsync(string connectionString, Guid offerId, Guid advertiserId, string subject,
        string artifactSha256, string idempotencyKey, CancellationToken ct)
    {
        Guid orderId;
        await using (var c = new NpgsqlConnection(connectionString))
        {
            await c.OpenAsync(ct);
            await using var read = new NpgsqlCommand("""
                SELECT p.id,
                       (SELECT e.artifact_sha256 FROM commercial.custom_quote_production_events e
                        WHERE e.order_id = p.id AND e.event = 'DELIVERED' ORDER BY e.sequence DESC LIMIT 1)
                FROM commercial.custom_quote_production_orders p JOIN commercial.custom_quote_offers o ON o.id = p.offer_id
                WHERE p.offer_id = @offer AND o.advertiser_id = @advertiser
                """, c) { CommandTimeout = 10 };
            read.Parameters.AddWithValue("offer", offerId);
            read.Parameters.AddWithValue("advertiser", advertiserId);
            await using var r = await read.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return new("PRODUCTION_ORDER_NOT_FOUND", null, false);
            orderId = r.GetGuid(0);
            var delivered = r.IsDBNull(1) ? null : r.GetString(1).Trim();
            if (delivered is null) return new("PRODUCTION_NOT_DELIVERED", null, false);
            if (!string.Equals(delivered, artifactSha256, StringComparison.Ordinal)) return new("DELIVERY_ARTIFACT_MISMATCH", null, false);
        }
        return await RecordAsync(connectionString, orderId, CustomQuoteProductionLifecycle.CustomerAccepted, null, "delivered:" + artifactSha256,
            subject, idempotencyKey, ct);
    }
}
