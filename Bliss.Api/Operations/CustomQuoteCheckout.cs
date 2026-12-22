using System.Data;
using System.Text.Json;
using Bliss.Domain.Commercial;
using Npgsql;

namespace Bliss.Api.Operations;

// Issue #891 stage 5: individualized checkout for one ACCEPTED custom-quote offer, and reconciliation of provider
// state into the append-only evidence (schema commercial, migration 20261211120000_CustomQuotePayments). Default-off
// (Runtime:CustomQuotePayments:Enabled). The instruction (complete provider request snapshot, deterministic attempt
// key) is persisted BEFORE any provider request; the Checkout Session identity is persisted BEFORE any link is
// returned; settlement is recorded only from a provider read (never a webhook payload or a return URL), and the
// database refuses MATCHED without that pre-recorded session and a verified PaymentIntent linkage.

public enum CheckoutCreationStatus { Created, Rejected, Unknown }

// Rejected = the provider definitively refused and created nothing; Unknown = no definitive answer (timeout, 5xx).
public sealed record CheckoutCreation(CheckoutCreationStatus Status, string? SessionId, string? Url, string? Detail);

// ReversalHold: null only when the provider's charge evidence shows no refund (full or partial) and no dispute; otherwise
// REFUNDED, PARTIALLY_REFUNDED, DISPUTED or REVERSAL_EVIDENCE_MISSING. A paid session with a reversal hold is never
// linked or settled: it is held for staff (no automatic refund or correction).
// AmountSubtotal, PaymentIntentAmountReceived and PaymentIntentCurrency are the provider's independent money readback
// (session subtotal; money actually received on the PaymentIntent and its currency). A paid session is matched only when
// all three are present and equal the session total and currency; anything missing or contradictory is held.
// LineItems is the provider's own record of what was sold (Checkout Session line_items, expanded on read): null when the
// list is absent or incomplete. A paid session is matched only when it holds exactly the one line the persisted request
// asked for: same quantity, same unit amount, same currency, and line and session totals equal to quantity x unit amount.
// A different quantity is held even when the aggregate amount happens to agree.
public sealed record CheckoutLineItem(long? Quantity, long? UnitAmount, long? AmountSubtotal, long? AmountTotal, string? Currency);

public sealed record CheckoutSessionState(bool Found, string? Status, string? PaymentStatus, string? PaymentIntentId,
    long AmountTotal, string? Currency, bool LiveMode, string? ClientReferenceId, IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyDictionary<string, string> PaymentIntentMetadata, string? PaymentIntentStatus, DateTimeOffset? PaidAt, string? Url,
    string? ReversalHold = null, long? AmountSubtotal = null, long? PaymentIntentAmountReceived = null, string? PaymentIntentCurrency = null,
    IReadOnlyList<CheckoutLineItem>? LineItems = null)
{
    // Null when the provider's line items are exactly the persisted request's single line; otherwise why they are not.
    // The quantity is compared before any amount, so a wrong quantity is refused even if the totals agree.
    public string? LineItemHold(string requestSnapshot)
    {
        long quantity, unitAmount;
        string? currency;
        try
        {
            using var json = JsonDocument.Parse(requestSnapshot);
            var root = json.RootElement;
            quantity = root.GetProperty("quantity").GetInt64();
            unitAmount = root.GetProperty("unit_amount").GetInt64();
            currency = root.GetProperty("currency").GetString();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return "REQUEST_SNAPSHOT_UNREADABLE";
        }
        if (quantity <= 0 || unitAmount <= 0 || string.IsNullOrEmpty(currency)) return "REQUEST_SNAPSHOT_UNREADABLE";
        long expected;
        try { expected = checked(quantity * unitAmount); }
        catch (OverflowException) { return "REQUEST_SNAPSHOT_UNREADABLE"; }
        if (LineItems is null) return "LINE_ITEMS_MISSING";
        if (LineItems.Count != 1) return "LINE_ITEM_COUNT_MISMATCH";
        var line = LineItems[0];
        if (line.Quantity != quantity) return "LINE_ITEM_QUANTITY_MISMATCH";
        if (line.UnitAmount != unitAmount) return "LINE_ITEM_UNIT_AMOUNT_MISMATCH";
        if (string.IsNullOrEmpty(line.Currency) || !string.Equals(line.Currency, currency, StringComparison.OrdinalIgnoreCase))
            return "LINE_ITEM_CURRENCY_MISMATCH";
        if (line.AmountSubtotal != expected || line.AmountTotal != expected) return "LINE_ITEM_AMOUNT_MISMATCH";
        if (AmountTotal != expected || !string.Equals(Currency, currency, StringComparison.OrdinalIgnoreCase)) return "LINE_ITEM_SESSION_TOTAL_MISMATCH";
        return null;
    }

    // Null when the independent readback agrees with the session total; otherwise why the money cannot be confirmed.
    public string? MoneyHold()
    {
        if (AmountTotal <= 0 || string.IsNullOrEmpty(Currency)) return "SESSION_AMOUNT_MISSING";
        if (AmountSubtotal is not long subtotal) return "SUBTOTAL_MISSING";
        if (subtotal != AmountTotal) return "SUBTOTAL_MISMATCH";
        if (PaymentIntentAmountReceived is not long received) return "RECEIVED_AMOUNT_MISSING";
        if (received != AmountTotal) return "RECEIVED_AMOUNT_MISMATCH";
        if (string.IsNullOrEmpty(PaymentIntentCurrency)) return "RECEIVED_CURRENCY_MISSING";
        if (!string.Equals(PaymentIntentCurrency, Currency, StringComparison.OrdinalIgnoreCase)) return "RECEIVED_CURRENCY_MISMATCH";
        return null;
    }
}

public interface ICustomQuoteCheckoutProvider
{
    string Provider { get; }
    bool Configured { get; }
    Task<CheckoutCreation> CreateSessionAsync(string requestSnapshot, CancellationToken ct);
    Task<CheckoutSessionState> ReadSessionAsync(string sessionId, CancellationToken ct);
}

public static class CustomQuoteCheckout
{
    public const string EnabledKey = "Runtime:CustomQuotePayments:Enabled";
    public const string ReturnBaseUrlKey = "Runtime:CustomQuotePayments:ReturnBaseUrl";
    public static bool Enabled(IConfiguration config) => config.GetValue<bool>(EnabledKey);

    public sealed record Instruction(Guid Id, int Attempt, DateTimeOffset PreparedAt, DateTimeOffset SessionExpiresAt, string Snapshot,
        string? SessionId, IReadOnlySet<AttemptEvent> Events);

    public sealed record OfferContext(CustomQuoteOfferStore.StoredOffer Offer, QuoteOffer Bound, DateTimeOffset? AcceptedAt, int CurrentVersion);

    public sealed record CheckoutResult(string Outcome, string? Url = null, int? Attempt = null, Guid? InstructionId = null);

    public sealed record ReconcileResult(string Outcome, IReadOnlyList<string> Recorded);

    public static async Task LockQuoteAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid quoteId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT commercial.lock_quote(@q)", c, tx);
        command.Parameters.AddWithValue("q", quoteId);
        await command.ExecuteNonQueryAsync(ct);
    }

    // The offer (optionally within one advertiser's scope), its verified terms-bound binding, acceptance time and current version.
    public static async Task<(OfferContext? Context, string? Refusal)> LoadOfferAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid offerId,
        Guid? advertiserId, byte[] key, CancellationToken ct)
    {
        CustomQuoteOfferStore.StoredOffer? offer;
        await using (var read = new NpgsqlCommand("SELECT " + CustomQuoteOfferStore.OfferColumns
            + " FROM commercial.custom_quote_offers WHERE id = @id AND (@adv::uuid IS NULL OR advertiser_id = @adv)", c, tx))
        {
            read.Parameters.AddWithValue("id", offerId);
            read.Parameters.Add(new NpgsqlParameter("adv", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)advertiserId ?? DBNull.Value });
            await using var r = await read.ExecuteReaderAsync(ct);
            offer = await r.ReadAsync(ct) ? CustomQuoteOfferStore.ReadOffer(r) : null;
        }
        if (offer is null) return (null, "NOT_FOUND");
        if (await CustomQuoteOfferStore.ReadTermsAsync(c, tx, offer.Id, ct) is not { } terms) return (null, "STORED_OFFER_INTEGRITY_FAILED");
        var bound = CustomQuoteOfferStore.ToQuoteOffer(offer, terms.Sha256);
        if (!QuoteBinding.Matches(bound, key, offer.BindingDigest)) return (null, "STORED_OFFER_INTEGRITY_FAILED");
        DateTimeOffset? acceptedAt;
        int current;
        await using (var q = new NpgsqlCommand("""
            SELECT (SELECT accepted_at FROM commercial.custom_quote_acceptances WHERE offer_id = @id),
                   (SELECT max(version_number) FROM commercial.custom_quote_offers WHERE quote_id = @q)
            """, c, tx))
        {
            q.Parameters.AddWithValue("id", offer.Id);
            q.Parameters.AddWithValue("q", offer.QuoteId);
            await using var r = await q.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            acceptedAt = r.IsDBNull(0) ? null : new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc));
            current = r.GetInt32(1);
        }
        return (new OfferContext(offer, bound, acceptedAt, current), null);
    }

    public static async Task<IReadOnlyList<Instruction>> LoadInstructionsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid offerId, CancellationToken ct)
    {
        var rows = new List<(Guid Id, int Attempt, DateTimeOffset Prepared, DateTimeOffset Expires, string Snapshot, string? Session)>();
        await using (var read = new NpgsqlCommand("""
            SELECT i.id, i.attempt, i.prepared_at, i.session_expires_at, i.request_snapshot, b.checkout_session_id
            FROM commercial.custom_quote_payment_instructions i LEFT JOIN commercial.custom_quote_payment_bindings b ON b.instruction_id = i.id
            WHERE i.offer_id = @id ORDER BY i.attempt
            """, c, tx))
        {
            read.Parameters.AddWithValue("id", offerId);
            await using var r = await read.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows.Add((r.GetGuid(0), r.GetInt32(1), Utc(r.GetDateTime(2)), Utc(r.GetDateTime(3)), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        }
        var events = new Dictionary<Guid, HashSet<AttemptEvent>>();
        await using (var read = new NpgsqlCommand("""
            SELECT e.instruction_id, e.event FROM commercial.custom_quote_payment_events e
            JOIN commercial.custom_quote_payment_instructions i ON i.id = e.instruction_id WHERE i.offer_id = @id
            """, c, tx))
        {
            read.Parameters.AddWithValue("id", offerId);
            await using var r = await read.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (AttemptEvents.Parse(r.GetString(1)) is not { } e) continue;
                var instruction = r.GetGuid(0);
                if (!events.TryGetValue(instruction, out var known)) events[instruction] = known = [];
                known.Add(e);
            }
        }
        return rows.Select(x => new Instruction(x.Id, x.Attempt, x.Prepared, x.Expires, x.Snapshot, x.Session,
            events.TryGetValue(x.Id, out var set) ? set : new HashSet<AttemptEvent>())).ToList();
    }

    private static DateTimeOffset Utc(DateTime t) => new(DateTime.SpecifyKind(t, DateTimeKind.Utc));

    // Records a lifecycle event inside a savepoint. A pending or linked payment that the database classifies as LATE
    // (closed or superseded attempt) is not lost: it is recorded as HELD_FOR_RECONCILIATION for staff instead, and the
    // method returns false so the caller does not treat it as a linkage.
    public static async Task<bool> RecordEventOrHoldAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid instructionId, string provider,
        string providerEventId, AttemptEvent e, string? paymentIntentId, DateTimeOffset observedAt, CancellationToken ct)
    {
        await tx.SaveAsync("alpha_event", ct);
        try
        {
            await InsertEventAsync(c, tx, instructionId, provider, providerEventId, e, paymentIntentId, observedAt, ct);
            await tx.ReleaseAsync("alpha_event", ct);
            return true;
        }
        catch (PostgresException ex) when (ex.MessageText == "PAYMENT_EVENT_LATE_HOLD_REQUIRED")
        {
            await tx.RollbackAsync("alpha_event", ct);
            await InsertEventAsync(c, tx, instructionId, provider, providerEventId + ":held", AttemptEvent.HeldForReconciliation, null, observedAt, ct);
            return false;
        }
    }

    public static async Task InsertEventAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid instructionId, string provider, string providerEventId,
        AttemptEvent e, string? paymentIntentId, DateTimeOffset observedAt, CancellationToken ct)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO commercial.custom_quote_payment_events(id,instruction_id,provider,provider_event_id,event,payment_intent_id,observed_at)
            VALUES(gen_random_uuid(),@i,@p,@e,@kind,@pi,@at) ON CONFLICT (provider, provider_event_id) DO NOTHING
            """, c, tx);
        insert.Parameters.AddWithValue("i", instructionId);
        insert.Parameters.AddWithValue("p", provider);
        insert.Parameters.AddWithValue("e", providerEventId);
        insert.Parameters.AddWithValue("kind", AttemptEvents.Code(e));
        insert.Parameters.Add(new NpgsqlParameter("pi", NpgsqlTypes.NpgsqlDbType.Varchar) { Value = (object?)paymentIntentId ?? DBNull.Value });
        insert.Parameters.AddWithValue("at", observedAt.UtcDateTime);
        await insert.ExecuteNonQueryAsync(ct);
    }

}

// Per-offer send lease: a session-level PostgreSQL advisory lock held from the attempt decision through the provider call
// and the binding or outcome record, on its own connection. Without it, request B could decide to retry an attempt that
// request A is about to record as never sent (or as rejected), send it, create a payable session and then find the attempt
// closed, leaving an unbound payable session while a new attempt is allocated. Non-blocking: a concurrent request for the
// same offer gets CHECKOUT_IN_PROGRESS. Released explicitly, and by the server if the connection or process dies; it
// serializes across API replicas because the lock lives in the database.
public sealed class CustomQuoteOfferLease : IAsyncDisposable
{
    public const string Namespace = "alpha.custom-quote-checkout";
    private readonly NpgsqlConnection connection;
    private readonly Guid offerId;
    private CustomQuoteOfferLease(NpgsqlConnection connection, Guid offerId) { this.connection = connection; this.offerId = offerId; }

    public static async Task<CustomQuoteOfferLease?> TryAcquireAsync(string connectionString, Guid offerId, CancellationToken ct)
    {
        var c = new NpgsqlConnection(connectionString);
        try
        {
            await c.OpenAsync(ct);
            await using var take = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtext(@ns), hashtext(@offer))", c) { CommandTimeout = 10 };
            take.Parameters.AddWithValue("ns", Namespace);
            take.Parameters.AddWithValue("offer", offerId.ToString("D"));
            if ((bool)(await take.ExecuteScalarAsync(ct))!) return new CustomQuoteOfferLease(c, offerId);
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }
        await c.DisposeAsync();
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@ns), hashtext(@offer))", connection) { CommandTimeout = 10 };
            release.Parameters.AddWithValue("ns", Namespace);
            release.Parameters.AddWithValue("offer", offerId.ToString("D"));
            await release.ExecuteScalarAsync();
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            // The server releases a session lock when the connection closes; disposal below closes it.
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }
}

// Orchestration with an injected provider. Nothing here runs unless the caller has checked the default-off switch,
// the provider configuration and the advertiser's ownership.
public sealed class CustomQuoteCheckoutService(ICustomQuoteCheckoutProvider provider)
{
    // Starts (or safely resumes) checkout for an accepted offer of this advertiser.
    public async Task<CustomQuoteCheckout.CheckoutResult> StartAsync(string connectionString, Guid offerId, Guid advertiserId, string subject,
        byte[] key, Func<CancellationToken, Task<bool>> merchantVerified, string returnBaseUrl, CancellationToken ct)
    {
        if (!provider.Configured) return new("PROVIDER_NOT_CONFIGURED");
        // Refuse a misconfigured return origin before any attempt is allocated.
        if (CustomQuotePayment.AuthorizedReturnOrigin(returnBaseUrl) is null) return new("RETURN_ORIGIN_NOT_AUTHORIZED");
        await using var lease = await CustomQuoteOfferLease.TryAcquireAsync(connectionString, offerId, ct);
        if (lease is null) return new("CHECKOUT_IN_PROGRESS");
        return await StartLeasedAsync(connectionString, offerId, advertiserId, subject, key, merchantVerified, returnBaseUrl, ct);
    }

    private async Task<CustomQuoteCheckout.CheckoutResult> StartLeasedAsync(string connectionString, Guid offerId, Guid advertiserId, string subject,
        byte[] key, Func<CancellationToken, Task<bool>> merchantVerified, string returnBaseUrl, CancellationToken ct)
    {
        CustomQuoteCheckout.Instruction instruction;
        bool createdNow;
        await using (var c = new NpgsqlConnection(connectionString))
        {
            await c.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var (context, refusal) = await CustomQuoteCheckout.LoadOfferAsync(c, tx, offerId, advertiserId, key, ct);
            if (context is null) return new(refusal!);
            await CustomQuoteCheckout.LockQuoteAsync(c, tx, context.Offer.QuoteId, ct);
            var attempts = await CustomQuoteCheckout.LoadInstructionsAsync(c, tx, offerId, ct);
            var now = DateTimeOffset.UtcNow;
            var decision = CustomQuotePayment.NextAttempt(attempts.Select(a => new AttemptHistory(a.Attempt, a.PreparedAt, a.SessionId is not null, a.Events)).ToList(), now);
            switch (decision.Action)
            {
                case AttemptAction.Refuse:
                    return new(decision.RefusalCode!, Attempt: decision.Attempt);
                case AttemptAction.ReuseOpenSession:
                {
                    var open = attempts.Single(a => a.Attempt == decision.Attempt);
                    var state = await provider.ReadSessionAsync(open.SessionId!, ct);
                    return state.Found && state.Status == "open" && state.Url is not null
                        ? new("OPEN_SESSION_REUSED", state.Url, open.Attempt, open.Id)
                        : new("RECONCILE_REQUIRED", null, open.Attempt, open.Id);
                }
                case AttemptAction.RetrySameAttempt:
                    instruction = attempts.Single(a => a.Attempt == decision.Attempt);
                    createdNow = false;
                    break;
                default:
                {
                    var plan = CustomQuotePayment.Plan(context.Bound, offerId, context.Offer.BindingDigest, context.AcceptedAt, context.CurrentVersion,
                        now, decision.Attempt, provider.Provider);
                    if (plan.Status != PaymentPlanStatus.Ready) return new(plan.RefusalCode!, Attempt: decision.Attempt);
                    if (!CustomQuotePayment.WindowStillValid(plan.ProviderSessionExpiresAt, now)) return new("SESSION_WINDOW_TOO_SHORT", Attempt: decision.Attempt);
                    var snapshot = CustomQuotePayment.RequestSnapshot(plan, returnBaseUrl);
                    var id = Guid.NewGuid();
                    await using (var insert = new NpgsqlCommand("""
                        INSERT INTO commercial.custom_quote_payment_instructions(id,offer_id,attempt,provider,provider_idempotency_key,provider_amount,
                         provider_currency,session_expires_at,request_snapshot,request_sha256,prepared_by)
                        VALUES(@id,@offer,@n,@p,@key,@amt,@cur,@exp,@snap,@sha,@by) RETURNING prepared_at
                        """, c, tx))
                    {
                        insert.Parameters.AddWithValue("id", id);
                        insert.Parameters.AddWithValue("offer", offerId);
                        insert.Parameters.AddWithValue("n", plan.Attempt);
                        insert.Parameters.AddWithValue("p", plan.Provider);
                        insert.Parameters.AddWithValue("key", plan.ProviderIdempotencyKey);
                        insert.Parameters.AddWithValue("amt", plan.ProviderAmount);
                        insert.Parameters.AddWithValue("cur", plan.ProviderCurrency);
                        insert.Parameters.AddWithValue("exp", plan.ProviderSessionExpiresAt.UtcDateTime);
                        insert.Parameters.AddWithValue("snap", snapshot);
                        insert.Parameters.AddWithValue("sha", CustomQuotePayment.Sha256(snapshot));
                        insert.Parameters.AddWithValue("by", subject);
                        try
                        {
                            var prepared = (DateTime)(await insert.ExecuteScalarAsync(ct))!;
                            instruction = new(id, plan.Attempt, new DateTimeOffset(DateTime.SpecifyKind(prepared, DateTimeKind.Utc)),
                                plan.ProviderSessionExpiresAt, snapshot, null, new HashSet<AttemptEvent>());
                        }
                        catch (PostgresException e) when (e.MessageText.StartsWith("PAYMENT_INSTRUCTION_", StringComparison.Ordinal))
                        {
                            return new(e.MessageText, Attempt: plan.Attempt);
                        }
                    }
                    createdNow = true;
                    break;
                }
            }
            await tx.CommitAsync(ct);
        }

        // Immediately before the provider request: the remaining window and live merchant identity.
        if (!CustomQuotePayment.WindowStillValid(instruction.SessionExpiresAt, DateTimeOffset.UtcNow) || !await merchantVerified(ct))
        {
            // Never sent in this request: for an attempt created now, record the confirmed non-creation so a later
            // request may allocate the next attempt. A retried attempt's outcome stays unknown (no event).
            if (createdNow) await RecordAsync(connectionString, instruction.Id, "alpha:not-sent:" + instruction.Id.ToString("N"),
                AttemptEvent.CreationFailedConfirmed, null, ct);
            return new(CustomQuotePayment.WindowStillValid(instruction.SessionExpiresAt, DateTimeOffset.UtcNow) ? "MERCHANT_NOT_VERIFIED" : "SESSION_WINDOW_TOO_SHORT",
                Attempt: instruction.Attempt, InstructionId: instruction.Id);
        }

        // The persisted snapshot is sent byte-for-byte; a retry of the same attempt re-sends the same request and key.
        var creation = await provider.CreateSessionAsync(instruction.Snapshot, ct);
        switch (creation.Status)
        {
            case CheckoutCreationStatus.Created when !string.IsNullOrWhiteSpace(creation.SessionId) && !string.IsNullOrWhiteSpace(creation.Url):
                await using (var c = new NpgsqlConnection(connectionString))
                {
                    await c.OpenAsync(ct);
                    await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                    try
                    {
                        await using var bind = new NpgsqlCommand("""
                            INSERT INTO commercial.custom_quote_payment_bindings(instruction_id,provider,checkout_session_id) VALUES(@i,@p,@s)
                            ON CONFLICT (instruction_id) DO NOTHING
                            """, c, tx);
                        bind.Parameters.AddWithValue("i", instruction.Id);
                        bind.Parameters.AddWithValue("p", provider.Provider);
                        bind.Parameters.AddWithValue("s", creation.SessionId!);
                        await bind.ExecuteNonQueryAsync(ct);
                        await using var check = new NpgsqlCommand(
                            "SELECT checkout_session_id FROM commercial.custom_quote_payment_bindings WHERE instruction_id = @i", c, tx);
                        check.Parameters.AddWithValue("i", instruction.Id);
                        var bound = (string?)await check.ExecuteScalarAsync(ct);
                        if (bound != creation.SessionId) return new("BINDING_CONFLICT", Attempt: instruction.Attempt, InstructionId: instruction.Id);
                        await tx.CommitAsync(ct);
                    }
                    catch (PostgresException e) when (e.MessageText.StartsWith("PAYMENT_BINDING_", StringComparison.Ordinal)
                        || e.SqlState == PostgresErrorCodes.UniqueViolation)
                    {
                        return new("BINDING_CONFLICT", Attempt: instruction.Attempt, InstructionId: instruction.Id);
                    }
                }
                return new("CHECKOUT_READY", creation.Url, instruction.Attempt, instruction.Id);
            case CheckoutCreationStatus.Rejected:
                await RecordAsync(connectionString, instruction.Id, "alpha:create-rejected:" + instruction.Id.ToString("N"),
                    AttemptEvent.CreationFailedConfirmed, null, ct);
                return new("PROVIDER_REJECTED", Attempt: instruction.Attempt, InstructionId: instruction.Id);
            default:
                // Unknown: nothing is recorded; the next request retries the SAME attempt (same snapshot and key) while
                // the provider still honours the key, then holds for reconciliation.
                return new("PROVIDER_OUTCOME_UNKNOWN", Attempt: instruction.Attempt, InstructionId: instruction.Id);
        }
    }

    private async Task RecordAsync(string connectionString, Guid instructionId, string eventId, AttemptEvent e, string? paymentIntentId, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await CustomQuoteCheckout.InsertEventAsync(c, tx, instructionId, provider.Provider, eventId, e, paymentIntentId, DateTimeOffset.UtcNow, ct);
        await tx.CommitAsync(ct);
    }

    // Reconciles every bound, non-terminal attempt of one offer from a provider READ. A paid session is linked only when
    // the provider's own records name this offer (client reference and both metadata sets carry the offer id and the
    // server binding digest); the matcher then records exactly one append-only observation per provider state.
    public async Task<CustomQuoteCheckout.ReconcileResult> ReconcileAsync(string connectionString, Guid offerId, byte[] key, bool requireLiveMode,
        CancellationToken ct)
    {
        // Same lease as checkout: reconciliation never observes or records against an attempt mid-send.
        await using var lease = await CustomQuoteOfferLease.TryAcquireAsync(connectionString, offerId, ct);
        if (lease is null) return new("CHECKOUT_IN_PROGRESS", []);
        return await ReconcileLeasedAsync(connectionString, offerId, key, requireLiveMode, ct);
    }

    private async Task<CustomQuoteCheckout.ReconcileResult> ReconcileLeasedAsync(string connectionString, Guid offerId, byte[] key, bool requireLiveMode,
        CancellationToken ct)
    {
        IReadOnlyList<CustomQuoteCheckout.Instruction> attempts;
        CustomQuoteCheckout.OfferContext context;
        await using (var c = new NpgsqlConnection(connectionString))
        {
            await c.OpenAsync(ct);
            var (loaded, refusal) = await CustomQuoteCheckout.LoadOfferAsync(c, null, offerId, null, key, ct);
            if (loaded is null) return new(refusal!, []);
            context = loaded;
            attempts = await CustomQuoteCheckout.LoadInstructionsAsync(c, null, offerId, ct);
        }
        var states = new List<(CustomQuoteCheckout.Instruction Attempt, CheckoutSessionState State)>();
        // Closed attempts are read too, so a late provider payment on them is surfaced as a hold, never ignored.
        foreach (var a in attempts.Where(a => a.SessionId is not null && !a.Events.Contains(AttemptEvent.HeldForReconciliation)))
            states.Add((a, await provider.ReadSessionAsync(a.SessionId!, ct)));

        var recorded = new List<string>();
        await using (var c = new NpgsqlConnection(connectionString))
        {
            await c.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await CustomQuoteCheckout.LockQuoteAsync(c, tx, context.Offer.QuoteId, ct);
            foreach (var (a, s) in states)
            {
                if (!s.Found) continue;
                var session = a.SessionId!;
                var digest = context.Offer.BindingDigest;
                var offerText = offerId.ToString("D");
                var namesThisOffer = s.ClientReferenceId == offerText
                    && s.Metadata.GetValueOrDefault("alpha_offer_id") == offerText && s.Metadata.GetValueOrDefault("alpha_binding_digest") == digest
                    && s.PaymentIntentMetadata.GetValueOrDefault("alpha_offer_id") == offerText
                    && s.PaymentIntentMetadata.GetValueOrDefault("alpha_binding_digest") == digest;
                if (s.PaymentStatus == "paid" && s.PaymentIntentId is { Length: > 0 } pi && s.PaymentIntentStatus == "succeeded")
                {
                    // Refunded, partially refunded, disputed or unknown reversal state: held before any link or settlement,
                    // and also after one (a reversal on a settled order puts it back under staff review).
                    if (s.ReversalHold is { } reversal)
                    {
                        await CustomQuoteCheckout.InsertEventAsync(c, tx, a.Id, provider.Provider, "alpha:held:" + session + ":reversal:" + reversal,
                            AttemptEvent.HeldForReconciliation, null, DateTimeOffset.UtcNow, ct);
                        recorded.Add("HELD_FOR_RECONCILIATION");
                        continue;
                    }
                    if (!namesThisOffer)
                    {
                        await CustomQuoteCheckout.InsertEventAsync(c, tx, a.Id, provider.Provider, "alpha:held:" + session + ":identity",
                            AttemptEvent.HeldForReconciliation, null, DateTimeOffset.UtcNow, ct);
                        recorded.Add("HELD_FOR_RECONCILIATION");
                        continue;
                    }
                    // Independent money readback: the session subtotal and the PaymentIntent's received amount and currency must
                    // equal the session total before anything is linked or matched. Missing or contradictory money is held.
                    if (s.MoneyHold() is { } money)
                    {
                        await CustomQuoteCheckout.InsertEventAsync(c, tx, a.Id, provider.Provider, "alpha:held:" + session + ":money:" + money,
                            AttemptEvent.HeldForReconciliation, null, DateTimeOffset.UtcNow, ct);
                        recorded.Add("HELD_FOR_RECONCILIATION");
                        continue;
                    }
                    // Line-item readback against the persisted request: exactly one line with the requested quantity, unit amount
                    // and currency. A different quantity (or split, discount or extra line) is held even when the total agrees.
                    if (s.LineItemHold(a.Snapshot) is { } line)
                    {
                        await CustomQuoteCheckout.InsertEventAsync(c, tx, a.Id, provider.Provider, "alpha:held:" + session + ":line:" + line,
                            AttemptEvent.HeldForReconciliation, null, DateTimeOffset.UtcNow, ct);
                        recorded.Add("HELD_FOR_RECONCILIATION");
                        continue;
                    }
                    if (!a.Events.Contains(AttemptEvent.PaymentLinked)
                        && !await CustomQuoteCheckout.RecordEventOrHoldAsync(c, tx, a.Id, provider.Provider, "alpha:linked:" + session + ":" + pi,
                            AttemptEvent.PaymentLinked, pi, DateTimeOffset.UtcNow, ct))
                    {
                        recorded.Add("HELD_FOR_RECONCILIATION");   // late payment on a closed or superseded attempt: staff decide
                        continue;
                    }
                    var currency = (s.Currency ?? string.Empty).ToUpperInvariant();
                    var iso = StripeCurrencyRules.TryIsoAmount(s.AmountTotal, currency, out var isoMinor) ? isoMinor : -1;
                    var receipt = new ProviderReceipt(session, "paid", s.LiveMode, iso, currency,
                        s.Metadata.GetValueOrDefault("alpha_quote_id"),
                        int.TryParse(s.Metadata.GetValueOrDefault("alpha_quote_version"), out var v) ? v : null,
                        s.Metadata.GetValueOrDefault("alpha_binding_digest"), pi, s.PaidAt);
                    bool alreadyPaid;
                    await using (var paid = new NpgsqlCommand(
                        "SELECT EXISTS(SELECT 1 FROM commercial.custom_quote_receipt_outcomes WHERE offer_id = @o AND outcome = 'MATCHED')", c, tx))
                    {
                        paid.Parameters.AddWithValue("o", offerId);
                        alreadyPaid = (bool)(await paid.ExecuteScalarAsync(ct))!;
                    }
                    var outcome = QuoteReceiptMatcher.Match(context.Bound, key, context.AcceptedAt, pi, receipt, new HashSet<string>(), alreadyPaid, requireLiveMode);
                    var stored = CustomQuotePayment.ObservationOutcome(outcome);
                    if (stored is null) continue;
                    await using var observe = new NpgsqlCommand("""
                        INSERT INTO commercial.custom_quote_receipt_outcomes(id,offer_id,provider,provider_event_id,receipt_id,outcome,provider_payment_reference,
                         amount_minor,currency_code,provider_paid_at,live_mode,observed_at)
                        VALUES(gen_random_uuid(),@o,@p,@e,@s,@out,@pi,@amt,@cur,@paid,@live,clock_timestamp())
                        ON CONFLICT (provider, provider_event_id) DO NOTHING
                        """, c, tx);
                    observe.Parameters.AddWithValue("o", offerId);
                    observe.Parameters.AddWithValue("p", provider.Provider);
                    observe.Parameters.AddWithValue("e", "alpha:observed:" + session + ":" + pi + ":" + stored);
                    observe.Parameters.AddWithValue("s", session);
                    observe.Parameters.AddWithValue("out", stored);
                    observe.Parameters.AddWithValue("pi", pi);
                    observe.Parameters.AddWithValue("amt", iso);
                    observe.Parameters.AddWithValue("cur", currency.Length == 3 ? currency : "XXX");
                    observe.Parameters.Add(new NpgsqlParameter("paid", NpgsqlTypes.NpgsqlDbType.TimestampTz)
                        { Value = s.PaidAt is { } t ? (object)t.UtcDateTime : DBNull.Value });
                    observe.Parameters.AddWithValue("live", s.LiveMode);
                    await observe.ExecuteNonQueryAsync(ct);
                    recorded.Add(stored);
                }
                else if (s.Status == "expired" && s.PaymentStatus != "paid" && !a.Events.Contains(AttemptEvent.PaymentPending)
                    && !a.Events.Contains(AttemptEvent.SessionExpiredUnpaid))
                {
                    await CustomQuoteCheckout.InsertEventAsync(c, tx, a.Id, provider.Provider, "alpha:expired:" + session,
                        AttemptEvent.SessionExpiredUnpaid, null, DateTimeOffset.UtcNow, ct);
                    recorded.Add("SESSION_EXPIRED_UNPAID");
                }
                else if (s.Status == "complete" && s.PaymentStatus == "unpaid" && !a.Events.Contains(AttemptEvent.PaymentPending))
                {
                    recorded.Add(await CustomQuoteCheckout.RecordEventOrHoldAsync(c, tx, a.Id, provider.Provider, "alpha:pending:" + session,
                        AttemptEvent.PaymentPending, null, DateTimeOffset.UtcNow, ct) ? "PAYMENT_PENDING" : "HELD_FOR_RECONCILIATION");
                }
            }
            await tx.CommitAsync(ct);
        }
        return new("RECONCILED", recorded);
    }
}
