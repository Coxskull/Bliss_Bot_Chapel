using System.Data;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Bliss.Api.Controllers;

// Issue #891 stage 3: staff Commercial Desk composer (see CustomQuoteDesk). Default-off (Runtime:CustomQuoteDesk:Enabled);
// issuance needs Runtime:CustomQuoteDesk:IssuanceEnabled as well, the server binding key, the stage 2 schema, the exact
// preview the issuer reviewed, and an issuer other than the plan author. Issuing records an offer only: the customer is
// not shown it until stage 4, and no payment instruction exists until stage 5.
[ApiController]
[Authorize]
[Route("api/internal/custom-quote-desk")]
public sealed class StaffCustomQuoteDeskController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config) : ControllerBase
{
    public sealed record PreviewRequest(Guid QuoteId, int MarginBasisPoints, string? TaxJurisdiction, int TaxBasisPoints,
        string? TaxSourceReference, bool TaxVerified, int ValidDays);
    public sealed record IssueRequest(Guid QuoteId, int MarginBasisPoints, string? TaxJurisdiction, int TaxBasisPoints,
        string? TaxSourceReference, bool TaxVerified, int ValidDays, string? PreviewSha256, Guid IdempotencyKey, bool TermsReviewed);

    private bool Allowed() => CustomQuoteDesk.DeskEnabled(config) && auth.StaffCreativePreparationRequested
        && StaffCreativeReadinessController.IsStaff(User, auth);

    public static bool ValidInput(Guid quoteId, string? jurisdiction, string? source) =>
        quoteId != Guid.Empty && jurisdiction is { Length: > 0 and <= 40 } && !jurisdiction.Any(char.IsControl)
        && source is { Length: > 0 and <= 200 } && !source.Any(char.IsControl);

    private string? ConnectionString() => db.Database.GetConnectionString();

    [HttpPost("preview")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Preview([FromBody] PreviewRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        if (!ValidInput(request.QuoteId, request.TaxJurisdiction, request.TaxSourceReference)) return BadRequest();
        try
        {
            var now = DateTime.UtcNow;
            var snapshot = await CustomQuoteDesk.LoadAsync(db, request.QuoteId, now, ct);
            if (snapshot is null) return NotFound();
            await using var connection = new NpgsqlConnection(ConnectionString());
            await connection.OpenAsync(ct);
            var schema = await CustomQuoteOfferStore.SchemaPresentAsync(connection, ct);
            var version = schema ? await CustomQuoteOfferStore.NextVersionAsync(connection, null, request.QuoteId, ct) : 1;
            var input = new CustomQuoteDesk.DeskInput(request.MarginBasisPoints, request.TaxJurisdiction, request.TaxBasisPoints,
                request.TaxSourceReference, request.TaxVerified, request.ValidDays);
            var composition = CustomQuoteDesk.Compose(snapshot, input, version, new DateTimeOffset(now));
            var blockers = IssuanceBlockers(schema, snapshot);
            if (!CustomQuoteDesk.IssuanceEnabled(config)) blockers.Add("CUSTOM_QUOTE_ISSUANCE_DISABLED");
            if (CustomQuoteDesk.BindingKey(config) is null) blockers.Add("CUSTOM_QUOTE_BINDING_KEY_NOT_CONFIGURED");
            var c = composition.Computation;
            return Ok(new
            {
                quoteId = snapshot.QuoteId, offerVersion = version, status = composition.Missing.Count == 0 ? "READY" : "INFORMATION_REQUIRED",
                informationRequired = composition.Missing, issuanceBlockers = blockers,
                issuable = composition.Missing.Count == 0 && blockers.Count == 0,
                currency = snapshot.VersionCurrency, subtotalMinor = c?.SubtotalMinor, marginMinor = c?.MarginMinor, taxMinor = c?.TaxMinor,
                totalMinor = c?.TotalMinor,
                totalFormatted = c?.TotalMinor is long t && Iso4217.TryExponent(snapshot.VersionCurrency, out _) ? Iso4217.Format(t, snapshot.VersionCurrency) : null,
                previewSha256 = composition.PreviewSha256, scope = Scope, customerBudget = "NOT_EVALUATED",
                offered = false, shownToCustomer = false, paymentInitiated = false
            });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    [HttpPost("issue")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Issue([FromBody] IssueRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        if (!CustomQuoteDesk.IssuanceEnabled(config))
            return StatusCode(409, new { error = "CUSTOM_QUOTE_ISSUANCE_DISABLED", offered = false, paymentInitiated = false });
        var subject = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        if (!ValidInput(request.QuoteId, request.TaxJurisdiction, request.TaxSourceReference) || request.IdempotencyKey == Guid.Empty
            || !request.TermsReviewed || request.PreviewSha256 is not { Length: 64 }) return BadRequest();
        var key = CustomQuoteDesk.BindingKey(config);
        if (key is null) return StatusCode(503, new { error = "CUSTOM_QUOTE_BINDING_KEY_NOT_CONFIGURED", offered = false });
        try
        {
            var input = new CustomQuoteDesk.DeskInput(request.MarginBasisPoints, request.TaxJurisdiction, request.TaxBasisPoints,
                request.TaxSourceReference, request.TaxVerified, request.ValidDays);
            // One READ COMMITTED transaction for the whole issuance: the quote lock, the source-row lock, the re-read of
            // the approved source and its evidence, and the insert share this connection and transaction.
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
            if (!await CustomQuoteOfferStore.SchemaPresentAsync(connection, ct))
                return Conflict(new { error = "CUSTOM_QUOTE_ISSUANCE_BLOCKED", issuanceBlockers = new[] { "CUSTOM_QUOTE_SCHEMA_ABSENT" }, offered = false });
            var result = await CustomQuoteOfferStore.IssueAsync(connection, transaction, request.QuoteId, async version =>
            {
                if (!await CustomQuoteOfferStore.LockSourceQuoteAsync(connection, transaction, request.QuoteId, ct)) return null;
                var now = DateTime.UtcNow;
                var snapshot = await CustomQuoteDesk.LoadAsync(db, request.QuoteId, now, ct);
                return snapshot is null ? null : new CustomQuoteOfferStore.IssueSource(
                    CustomQuoteDesk.Compose(snapshot, input, version, new DateTimeOffset(now)), snapshot.ApprovalDecisionId ?? Guid.Empty,
                    snapshot.VersionAuthor);
            }, key, subject, request.IdempotencyKey.ToString("D"), request.PreviewSha256, CustomQuoteDesk.InputSha256(request.QuoteId, input), ct);
            if (result.Offer is not { } o)
                return result.RefusalCode == "QUOTE_NOT_FOUND" ? NotFound()
                    : Conflict(new { error = result.RefusalCode, offered = false, paymentInitiated = false });
            return Ok(new
            {
                offerId = o.Id, quoteId = o.QuoteId, offerVersion = o.VersionNumber, orderReference = o.OrderReference,
                amountMinor = o.AmountMinor, currency = o.CurrencyCode, amountFormatted = Iso4217.Format(o.AmountMinor, o.CurrencyCode),
                issuedAt = o.IssuedAt, expiresAt = o.ExpiresAt, replay = result.Replay, scope = Scope, customerBudget = "NOT_EVALUATED",
                shownToCustomer = false, paymentInitiated = false
            });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    // Explicit scope of this stage: one approved creator placement. It is not a complete creative production quote;
    // production, coordination and other cost kinds, and a currency-matched customer budget, need their own
    // server-owned evidence and arrive in a follow-up. No cost is invented.
    public const string Scope = "SINGLE_PLACEMENT_ONLY";

    public sealed record ReconcileRequest(Guid OfferId);

    // Issue #891 stage 5: reconciles one offer's payment attempts from a provider READ into the append-only evidence.
    // Settlement is never taken from a webhook payload or a customer return; the database refuses MATCHED without the
    // pre-recorded Checkout Session and a verified PaymentIntent linkage. Default-off with the payment switch.
    [HttpPost("reconcile")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(256)]
    public async Task<IActionResult> Reconcile([FromBody] ReconcileRequest request, [FromServices] CustomQuoteCheckoutService checkout,
        [FromServices] ICustomQuoteCheckoutProvider provider, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed() || !CustomQuoteCheckout.Enabled(config)) return StatusCode(403);
        var key = CustomQuoteDesk.BindingKey(config);
        if (request.OfferId == Guid.Empty) return BadRequest();
        if (key is null || !provider.Configured) return StatusCode(503, new { error = "PAYMENT_RECONCILIATION_NOT_CONFIGURED" });
        try
        {
            var result = await checkout.ReconcileAsync(db.Database.GetConnectionString()!, request.OfferId, key,
                config.GetValue("Runtime:CustomQuotePayments:RequireLiveMode", true), ct);
            return result.Outcome == "RECONCILED" ? Ok(new { recorded = result.Recorded }) : result.Outcome == "NOT_FOUND" ? NotFound()
                : Conflict(new { error = result.Outcome });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    // Issue #891 stage 7: opens the production order for an offer with exactly one verified MATCHED settlement and no held
    // or contradicting payment evidence (the database enforces both), and records its production lifecycle. Default-off
    // (Runtime:CustomQuoteProductionLifecycle:Enabled). Records production evidence only: nothing is manufactured, delivered,
    // charged or sent to anyone here.
    public sealed record ProductionOrderRequest(Guid OfferId, Guid IdempotencyKey);
    public sealed record ProductionEventRequest(string? Event, string? ArtifactSha256, string? Reference, Guid IdempotencyKey);

    [HttpPost("production-orders")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(256)]
    public async Task<IActionResult> OpenProductionOrder([FromBody] ProductionOrderRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed() || !CustomQuoteProductionStore.Enabled(config)) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        if (request.OfferId == Guid.Empty || request.IdempotencyKey == Guid.Empty) return BadRequest();
        try
        {
            if (!await ProductionSchemaPresentAsync(ct)) return Conflict(new { error = "PRODUCTION_SCHEMA_ABSENT" });
            var result = await CustomQuoteProductionStore.OpenAsync(ConnectionString()!, request.OfferId, subject, request.IdempotencyKey.ToString("D"), ct);
            return result.Ok ? Ok(new { orderId = result.Id, replay = result.Replay })
                : result.Outcome == "PRODUCTION_OFFER_NOT_FOUND" ? NotFound()
                : Conflict(new { error = result.Outcome, orderId = result.Outcome == "PRODUCTION_ORDER_EXISTS" ? result.Id : null });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    [HttpPost("production-orders/{orderId:guid}/events")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> RecordProductionEvent(Guid orderId, [FromBody] ProductionEventRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed() || !CustomQuoteProductionStore.Enabled(config)) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        var reference = request.Reference?.Trim();
        if (orderId == Guid.Empty || request.IdempotencyKey == Guid.Empty || request.Event is null
            || !CustomQuoteProductionLifecycle.Events.Contains(request.Event, StringComparer.Ordinal)
            || request.ArtifactSha256 is { } a && !(a.Length == 64 && a.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f'))
            || reference is { } r && (r.Length is 0 or > 200 || r.Any(char.IsControl)))
            return BadRequest();
        // The customer's acceptance of the delivery is the customer's own action (advertiser endpoint), never staff's.
        if (request.Event == CustomQuoteProductionLifecycle.CustomerAccepted) return StatusCode(403, new { error = "CUSTOMER_ACTION_ONLY" });
        try
        {
            if (!await ProductionSchemaPresentAsync(ct)) return Conflict(new { error = "PRODUCTION_SCHEMA_ABSENT" });
            var result = await CustomQuoteProductionStore.RecordAsync(ConnectionString()!, orderId, request.Event, request.ArtifactSha256, reference,
                subject, request.IdempotencyKey.ToString("D"), ct);
            return result.Ok ? Ok(new { eventId = result.Id, replay = result.Replay })
                : result.Outcome == "PRODUCTION_ORDER_NOT_FOUND" ? NotFound() : Conflict(new { error = result.Outcome });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    private async Task<bool> ProductionSchemaPresentAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(ConnectionString());
        await connection.OpenAsync(ct);
        return await CustomQuoteFulfillmentReader.ProductionSchemaPresentAsync(connection, null, ct);
    }

    // Issue #891 stage 6: role-safe staff readback of custom-quote orders: derived fulfillment stage, the actions staff
    // may take now (reconcile, start production only after one verified MATCHED settlement, resolve a review), and a
    // payment evidence summary (attempt and observation codes; no provider secrets, customer contact data or terms).
    [HttpGet("orders")]
    public async Task<IActionResult> Orders([FromServices] ICustomQuoteCheckoutProvider provider, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        try
        {
            await using var connection = new NpgsqlConnection(ConnectionString());
            await connection.OpenAsync(ct);
            if (!await CustomQuoteOfferStore.SchemaPresentAsync(connection, ct)) return Ok(new { items = Array.Empty<object>(), schema = "ABSENT" });
            var orders = await CustomQuoteFulfillmentReader.StaffOrdersAsync(connection, DateTimeOffset.UtcNow, CustomQuoteFulfillmentReader.MaximumOffers, ct);
            var evidence = await CustomQuoteFulfillmentReader.LoadAsync(connection, null, orders.Select(o => o.Offer.Id).ToList(), ct);
            var reconciliation = CustomQuoteCheckout.Enabled(config) && provider.Configured && CustomQuoteDesk.BindingKey(config) is not null;
            return Ok(new
            {
                items = orders.Select(o =>
                {
                    var e = evidence[o.Offer.Id];
                    var facts = new CustomQuoteFulfillment.Evidence(o.State, e.PaymentsAvailable, e.Attempts, e.Observations, e.Production);
                    var stage = CustomQuoteFulfillment.Derive(facts);
                    var can = CustomQuoteFulfillment.ForStaff(stage, facts, reconciliation);
                    return new
                    {
                        offerId = o.Offer.Id, quoteId = o.Offer.QuoteId, offerVersion = o.Offer.VersionNumber, orderReference = o.Offer.OrderReference,
                        advertiserId = o.Offer.AdvertiserId, amountMinor = o.Offer.AmountMinor, currency = o.Offer.CurrencyCode,
                        amountFormatted = Iso4217.Format(o.Offer.AmountMinor, o.Offer.CurrencyCode), issuedAt = o.Offer.IssuedAt,
                        expiresAt = o.Offer.ExpiresAt, acceptedAt = o.AcceptedAt, offerState = o.State,
                        fulfillment = new { stage = stage.Code, nextStep = stage.NextStep, nextActor = stage.NextActor, productionAuthorized = stage.ProductionAuthorized },
                        capabilities = new { reconcile = can.Reconcile, startProduction = can.StartProduction, resolvePaymentReview = can.ResolvePaymentReview,
                            recordProduction = can.RecordProduction },
                        production = e.ProductionOrderId is { } productionOrderId ? new
                        {
                            orderId = productionOrderId,
                            events = (e.Production ?? []).Select(x => new { @event = x.Event, artifactSha256 = x.ArtifactSha256 })
                        } : null,
                        payment = new
                        {
                            available = e.PaymentsAvailable,
                            attempts = e.Attempts.Select(a => new { attempt = a.Number, bound = a.Bound, events = a.Events.Select(AttemptEvents.Code).OrderBy(x => x) }),
                            observations = e.Observations
                        }
                    };
                }),
                schema = "PRESENT"
            });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    private static List<string> IssuanceBlockers(bool schemaPresent, CustomQuoteDesk.DeskSnapshot snapshot)
    {
        var blockers = new List<string>();
        if (!schemaPresent) blockers.Add("CUSTOM_QUOTE_SCHEMA_ABSENT");
        if (snapshot.ApprovalDecisionId is null) blockers.Add("APPROVAL_DECISION_REQUIRED");
        return blockers;
    }
}
