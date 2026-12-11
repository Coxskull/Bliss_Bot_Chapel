using Bliss.Domain.Commercial;
using Npgsql;

namespace Bliss.Api.Operations;

// Issue #891 stage 6: reads the recorded evidence behind CustomQuoteFulfillment.Derive for a bounded set of offers.
// Read-only. When the stage 5 payment schema is absent (it is not applied in production until authorized), payment
// attempts are reported as unavailable and only the stage 2 settlement observations are read.
public static class CustomQuoteFulfillmentReader
{
    public const int MaximumOffers = 50;

    /// <param name="ProductionOrderId">Stage 7: the offer's production order, when one exists.</param>
    /// <param name="Production">Its recorded lifecycle in sequence order (null when no order exists).</param>
    public sealed record OfferPaymentEvidence(bool PaymentsAvailable, IReadOnlyList<CustomQuoteFulfillment.Attempt> Attempts,
        IReadOnlyList<string> Observations, Guid? ProductionOrderId = null, IReadOnlyList<CustomQuoteProductionLifecycle.Recorded>? Production = null);

    public static async Task<bool> ProductionSchemaPresentAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT to_regclass('commercial.custom_quote_production_orders') IS NOT NULL
               AND to_regclass('commercial.custom_quote_production_events') IS NOT NULL
            """, connection, tx) { CommandTimeout = 10 };
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public static async Task<bool> PaymentsSchemaPresentAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT to_regclass('commercial.custom_quote_payment_instructions') IS NOT NULL
               AND to_regclass('commercial.custom_quote_payment_bindings') IS NOT NULL
               AND to_regclass('commercial.custom_quote_payment_events') IS NOT NULL
            """, connection, tx) { CommandTimeout = 10 };
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public static async Task<IReadOnlyDictionary<Guid, OfferPaymentEvidence>> LoadAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        IReadOnlyCollection<Guid> offerIds, CancellationToken ct)
    {
        if (offerIds.Count > MaximumOffers) throw new ArgumentOutOfRangeException(nameof(offerIds), "Bounded fulfillment read.");
        var ids = offerIds.Distinct().ToArray();
        var observations = ids.ToDictionary(id => id, _ => new List<string>());
        var attempts = ids.ToDictionary(id => id, _ => new SortedDictionary<int, (bool Bound, HashSet<AttemptEvent> Events)>());
        if (ids.Length == 0) return new Dictionary<Guid, OfferPaymentEvidence>();

        // Reconciling a settled order again re-observes the same payment as DUPLICATE. That re-observation (same provider
        // payment reference as the MATCHED settlement) is reported as DUPLICATE_SAME_PAYMENT, which is informational; a
        // DUPLICATE with any other reference is a second payment and stays DUPLICATE, which needs a staff decision.
        var rows = new List<(Guid Offer, string Outcome, string? Reference)>();
        await using (var read = new NpgsqlCommand("""
            SELECT offer_id, outcome, provider_payment_reference FROM commercial.custom_quote_receipt_outcomes
            WHERE offer_id = ANY(@ids) ORDER BY observed_at, id
            """, connection, tx) { CommandTimeout = 10 })
        {
            read.Parameters.AddWithValue("ids", ids);
            await using var r = await read.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        }
        foreach (var row in rows)
        {
            var settledSame = row.Outcome == "DUPLICATE" && row.Reference is { Length: > 0 }
                && rows.Any(m => m.Offer == row.Offer && m.Outcome == "MATCHED" && m.Reference == row.Reference);
            observations[row.Offer].Add(settledSame ? CustomQuoteFulfillment.DuplicateSamePayment : row.Outcome);
        }

        var payments = await PaymentsSchemaPresentAsync(connection, tx, ct);
        if (payments)
        {
            await using var read = new NpgsqlCommand("""
                SELECT i.offer_id, i.attempt, b.instruction_id IS NOT NULL, e.event
                FROM commercial.custom_quote_payment_instructions i
                LEFT JOIN commercial.custom_quote_payment_bindings b ON b.instruction_id = i.id
                LEFT JOIN commercial.custom_quote_payment_events e ON e.instruction_id = i.id
                WHERE i.offer_id = ANY(@ids)
                ORDER BY i.offer_id, i.attempt
                """, connection, tx) { CommandTimeout = 10 };
            read.Parameters.AddWithValue("ids", ids);
            await using var r = await read.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var perOffer = attempts[r.GetGuid(0)];
                var number = r.GetInt32(1);
                if (!perOffer.TryGetValue(number, out var attempt)) perOffer[number] = attempt = (r.GetBoolean(2), []);
                if (!r.IsDBNull(3))
                    // An event code this build does not know is contradictory evidence: surfaced as review, never ignored.
                    attempt.Events.Add(AttemptEvents.Parse(r.GetString(3)) ?? AttemptEvent.HeldForReconciliation);
            }
        }

        var orders = new Dictionary<Guid, (Guid Order, List<CustomQuoteProductionLifecycle.Recorded> Events)>();
        if (payments && await ProductionSchemaPresentAsync(connection, tx, ct))
        {
            await using var read = new NpgsqlCommand("""
                SELECT o.offer_id, o.id, e.event, e.artifact_sha256
                FROM commercial.custom_quote_production_orders o
                LEFT JOIN commercial.custom_quote_production_events e ON e.order_id = o.id
                WHERE o.offer_id = ANY(@ids)
                ORDER BY o.offer_id, e.sequence
                """, connection, tx) { CommandTimeout = 10 };
            read.Parameters.AddWithValue("ids", ids);
            await using var r = await read.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!orders.TryGetValue(r.GetGuid(0), out var order)) orders[r.GetGuid(0)] = order = (r.GetGuid(1), []);
                if (!r.IsDBNull(2)) order.Events.Add(new(r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3).Trim()));
            }
        }

        return ids.ToDictionary(id => id, id => new OfferPaymentEvidence(payments,
            attempts[id].Select(a => new CustomQuoteFulfillment.Attempt(a.Key, a.Value.Bound, a.Value.Events)).ToList(), observations[id],
            orders.TryGetValue(id, out var o) ? o.Order : null, orders.TryGetValue(id, out var p) ? p.Events : null));
    }

    public sealed record StaffOrder(CustomQuoteOfferStore.StoredOffer Offer, int CurrentVersion, DateTimeOffset? AcceptedAt, string State);

    // Staff desk: the newest offer version of each quote, newest first, bounded. Offer identity and amounts only; no
    // customer contact data or terms text (staff read terms through the issuance flow).
    public static async Task<IReadOnlyList<StaffOrder>> StaffOrdersAsync(NpgsqlConnection connection, DateTimeOffset now, int limit, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT " + string.Join(",", CustomQuoteOfferStore.OfferColumns.Split(',').Select(c => "o." + c)) + """
            , a.accepted_at
            FROM commercial.custom_quote_offers o LEFT JOIN commercial.custom_quote_acceptances a ON a.offer_id = o.id
            WHERE o.version_number = (SELECT max(x.version_number) FROM commercial.custom_quote_offers x WHERE x.quote_id = o.quote_id)
            ORDER BY o.issued_at DESC, o.id DESC LIMIT @limit
            """, connection) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, MaximumOffers));
        var orders = new List<StaffOrder>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var offer = CustomQuoteOfferStore.ReadOffer(r);
            DateTimeOffset? acceptedAt = r.IsDBNull(12) ? null : new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(12), DateTimeKind.Utc));
            orders.Add(new(offer, offer.VersionNumber, acceptedAt,
                CustomQuoteAcceptance.State(acceptedAt is not null, offer.VersionNumber, offer.VersionNumber, offer.ExpiresAt, now)));
        }
        return orders;
    }
}
