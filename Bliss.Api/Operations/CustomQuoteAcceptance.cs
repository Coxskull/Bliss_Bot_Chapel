using System.Data;
using Bliss.Domain.Commercial;
using Npgsql;

namespace Bliss.Api.Operations;

// Issue #891 stage 4: the advertiser sees its own issued custom-quote offers (amount in their own currency, validity,
// state) and accepts exactly one current, unexpired, untampered offer. Default-off (Runtime:CustomQuoteAcceptance:Enabled).
// Acceptance records agreement only: no payment instruction, payment, charge or delivery exists until stage 5.
public static class CustomQuoteAcceptance
{
    public const string EnabledKey = "Runtime:CustomQuoteAcceptance:Enabled";
    public const int MaximumListed = 20;

    public static bool Enabled(IConfiguration config) => config.GetValue<bool>(EnabledKey);

    public static string State(bool accepted, int version, int currentVersion, DateTimeOffset expiresAt, DateTimeOffset now) =>
        accepted ? "ACCEPTED" : version != currentVersion ? "SUPERSEDED" : now >= expiresAt ? "EXPIRED" : "AWAITING_ACCEPTANCE";

    public sealed record CustomerOffer(CustomQuoteOfferStore.StoredOffer Offer, int CurrentVersion, DateTimeOffset? AcceptedAt, string State,
        string TermsJson, string TermsSha256);

    public sealed record AcceptResult(string Outcome, CustomQuoteOfferStore.StoredOffer? Offer, DateTimeOffset? AcceptedAt,
        string? TermsJson = null, string? TermsSha256 = null);

    // The advertiser's own offers, newest first and bounded, each with its immutable customer terms. An offer whose
    // stored terms do not hash to their digest, or whose binding (which covers that digest) does not verify under the
    // server key, is never shown (it could not be accepted either).
    public static async Task<IReadOnlyList<CustomerOffer>> ListAsync(NpgsqlConnection connection, Guid advertiserId, byte[] key,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT " + PrefixedColumns("o") + """
            , (SELECT max(x.version_number) FROM commercial.custom_quote_offers x WHERE x.quote_id = o.quote_id), a.accepted_at
            FROM commercial.custom_quote_offers o LEFT JOIN commercial.custom_quote_acceptances a ON a.offer_id = o.id
            WHERE o.advertiser_id = @adv ORDER BY o.issued_at DESC, o.id DESC LIMIT @limit
            """, connection);
        command.Parameters.AddWithValue("adv", advertiserId);
        command.Parameters.AddWithValue("limit", MaximumListed);
        var rows = new List<(CustomQuoteOfferStore.StoredOffer Offer, int Current, DateTimeOffset? AcceptedAt)>();
        await using (var r = await command.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                rows.Add((CustomQuoteOfferStore.ReadOffer(r), r.GetInt32(12),
                    r.IsDBNull(13) ? null : new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(13), DateTimeKind.Utc))));
        var items = new List<CustomerOffer>();
        foreach (var (offer, current, acceptedAt) in rows)
        {
            if (await CustomQuoteOfferStore.ReadTermsAsync(connection, null, offer.Id, ct) is not { } terms
                || !QuoteBinding.Matches(CustomQuoteOfferStore.ToQuoteOffer(offer, terms.Sha256), key, offer.BindingDigest)) continue;
            items.Add(new CustomerOffer(offer, current, acceptedAt, State(acceptedAt is not null, offer.VersionNumber, current, offer.ExpiresAt, now),
                terms.Document, terms.Sha256));
        }
        return items;
    }

    private static string PrefixedColumns(string alias) =>
        string.Join(",", CustomQuoteOfferStore.OfferColumns.Split(',').Select(c => alias + "." + c));

    // In the caller's READ COMMITTED transaction (committed here when an acceptance is written):
    // the offer is read only within the advertiser's own scope (a foreign offer is NOT_FOUND, never disclosed); the shared
    // quote lock serializes this with any issuance; the stored digest must verify under the server key; identity and the
    // presented digest are checked on every request including replays (QuoteAcceptance.Evaluate); the issuing staff
    // member cannot accept; the acceptance time is the database clock; database refusals are returned as codes.
    public static async Task<AcceptResult> AcceptAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid offerId, Guid advertiserId,
        string subject, string? presentedDigest, string? presentedTermsSha256, string idempotencyKey, byte[] key, CancellationToken ct)
    {
        CustomQuoteOfferStore.StoredOffer? offer;
        await using (var read = new NpgsqlCommand("SELECT " + CustomQuoteOfferStore.OfferColumns
            + " FROM commercial.custom_quote_offers WHERE id = @id AND advertiser_id = @adv", connection, tx))
        {
            read.Parameters.AddWithValue("id", offerId);
            read.Parameters.AddWithValue("adv", advertiserId);
            await using var r = await read.ExecuteReaderAsync(ct);
            offer = await r.ReadAsync(ct) ? CustomQuoteOfferStore.ReadOffer(r) : null;
        }
        if (offer is null) return new AcceptResult("NOT_FOUND", null, null);
        await using (var lockQuote = new NpgsqlCommand("SELECT commercial.lock_quote(@q)", connection, tx))
        {
            lockQuote.Parameters.AddWithValue("q", offer.QuoteId);
            await lockQuote.ExecuteNonQueryAsync(ct);
        }
        // The stored terms must hash to their digest and that digest is part of the binding: accepting the binding
        // digest accepts exactly these terms. The customer must also present the terms digest they were shown.
        if (await CustomQuoteOfferStore.ReadTermsAsync(connection, tx, offer.Id, ct) is not { } terms)
            return new AcceptResult("STORED_OFFER_INTEGRITY_FAILED", null, null);
        var domainOffer = CustomQuoteOfferStore.ToQuoteOffer(offer, terms.Sha256);
        if (!QuoteBinding.Matches(domainOffer, key, offer.BindingDigest)) return new AcceptResult("STORED_OFFER_INTEGRITY_FAILED", null, null);
        if (!string.Equals(presentedTermsSha256, terms.Sha256, StringComparison.Ordinal)) return new AcceptResult("TERMS_CHANGED_OR_TAMPERED", null, null);
        if (string.Equals(offer.IssuedBySubject, subject, StringComparison.Ordinal)) return new AcceptResult("ISSUER_CANNOT_ACCEPT", null, null);

        int currentVersion;
        await using (var current = new NpgsqlCommand("SELECT max(version_number) FROM commercial.custom_quote_offers WHERE quote_id = @q", connection, tx))
        {
            current.Parameters.AddWithValue("q", offer.QuoteId);
            currentVersion = Convert.ToInt32(await current.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        }
        (string Subject, string Key, string Digest, DateTimeOffset At)? existing = null;
        await using (var prior = new NpgsqlCommand(
            "SELECT accepted_by_subject, idempotency_key, presented_digest, accepted_at FROM commercial.custom_quote_acceptances WHERE offer_id = @id",
            connection, tx))
        {
            prior.Parameters.AddWithValue("id", offer.Id);
            await using var r = await prior.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                existing = (r.GetString(0), r.GetString(1), r.GetString(2).Trim(),
                    new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc)));
        }
        // A replay is the same person, key and digest; anything else against an accepted offer is AlreadyAccepted.
        var existingKey = existing is null ? null
            : existing.Value.Subject == subject && existing.Value.Digest == presentedDigest ? existing.Value.Key : "\u0000other";
        var outcome = QuoteAcceptance.Evaluate(domainOffer, key, currentVersion, advertiserId, presentedDigest, DateTimeOffset.UtcNow,
            idempotencyKey, existingKey);
        switch (outcome)
        {
            case AcceptanceOutcome.Replayed: return new AcceptResult("REPLAYED", offer, existing!.Value.At, terms.Document, terms.Sha256);
            case AcceptanceOutcome.Accepted: break;
            default: return new AcceptResult(outcome switch
            {
                AcceptanceOutcome.Tampered => "TERMS_CHANGED_OR_TAMPERED",
                AcceptanceOutcome.WrongCustomer => "NOT_FOUND",
                AcceptanceOutcome.AlreadyAccepted => "ALREADY_ACCEPTED",
                AcceptanceOutcome.NotCurrentVersion => "NOT_CURRENT_VERSION",
                AcceptanceOutcome.Expired => "EXPIRED",
                _ => "INVALID_REQUEST",
            }, null, null);
        }
        try
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO commercial.custom_quote_acceptances(offer_id,advertiser_id,accepted_by_subject,presented_digest,idempotency_key)
                VALUES(@id,@adv,@by,@dig,@key) RETURNING accepted_at
                """, connection, tx);
            insert.Parameters.AddWithValue("id", offer.Id);
            insert.Parameters.AddWithValue("adv", advertiserId);
            insert.Parameters.AddWithValue("by", subject);
            insert.Parameters.AddWithValue("dig", presentedDigest!);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            var at = (DateTime)(await insert.ExecuteScalarAsync(ct))!;
            await tx.CommitAsync(ct);
            return new AcceptResult("ACCEPTED", offer, new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)), terms.Document, terms.Sha256);
        }
        catch (PostgresException e) when (e.MessageText.StartsWith("QUOTE_", StringComparison.Ordinal))
        {
            return new AcceptResult(e.MessageText, null, null);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new AcceptResult("ALREADY_ACCEPTED", null, null);
        }
    }
}
