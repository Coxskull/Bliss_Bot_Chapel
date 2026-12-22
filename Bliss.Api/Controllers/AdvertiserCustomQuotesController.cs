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

// Issue #891 stage 4: the registered advertiser (active business membership) reads its own custom-quote offers and
// accepts exactly one current, unexpired, untampered offer. Default-off (Runtime:CustomQuoteAcceptance:Enabled); also
// requires the server binding key and the stage 2 schema. Acceptance is agreement only: no payment instruction,
// payment, charge or delivery exists until stage 5. The request carries no amount, currency, identity or timestamp.
[ApiController]
[Authorize]
[Route("api/advertisers/my-custom-quotes")]
public sealed class AdvertiserCustomQuotesController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config) : ControllerBase
{
    public sealed record AcceptRequest(Guid OfferId, string? OfferDigest, string? TermsSha256, Guid IdempotencyKey, bool AcceptedExactTerms);
    public sealed record CheckoutRequest(Guid OfferId);
    public sealed record AcceptDeliveryRequest(Guid OfferId, string? ArtifactSha256, Guid IdempotencyKey, bool AcceptedDelivery);

    private static bool Hex64(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private async Task<Guid?> Customer(string subject, CancellationToken ct)
    {
        var advertiserId = await AdvertiserCampaignDraftsController.ActiveBusinessFor(db, auth, User).SingleOrDefaultAsync(ct);
        return advertiserId != Guid.Empty && await StarterServiceOffer.ActiveMember(db, advertiserId, subject, ct) ? advertiserId : null;
    }

    // The customer is shown the immutable terms document exactly as stored and bound (scope, line descriptions,
    // services, tax and total in their own currency, validity), never a generic summary.
    private static object View(CustomQuoteOfferStore.StoredOffer o, string state, int currentVersion, DateTimeOffset? acceptedAt,
        string termsJson, string termsSha256) => new
    {
        offerId = o.Id, quoteId = o.QuoteId, offerVersion = o.VersionNumber, currentVersion, orderReference = o.OrderReference,
        amountMinor = o.AmountMinor, currency = o.CurrencyCode, amountFormatted = Iso4217.Format(o.AmountMinor, o.CurrencyCode),
        issuedAt = o.IssuedAt, expiresAt = o.ExpiresAt, offerDigest = o.BindingDigest, state, acceptedAt,
        terms = System.Text.Json.JsonDocument.Parse(termsJson).RootElement.Clone(), termsSha256
    };

    // The existing item shape (offer fields at item level) plus the additive fulfillment and capabilities objects.
    private static Dictionary<string, object?> MergeItem(object offer, object fulfillment, object capabilities)
    {
        var item = System.Text.Json.JsonSerializer.SerializeToElement(offer, JsonWeb).EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal);
        item["fulfillment"] = fulfillment;
        item["capabilities"] = capabilities;
        return item;
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonWeb = new(System.Text.Json.JsonSerializerDefaults.Web);

    [HttpGet]
    public async Task<IActionResult> Mine([FromServices] ICustomQuoteCheckoutProvider provider, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var subject = User.FindFirst("sub")?.Value;
        var key = CustomQuoteDesk.BindingKey(config);
        if (!CustomQuoteAcceptance.Enabled(config) || key is null || string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        try
        {
            if (await Customer(subject, ct) is not Guid advertiserId) return StatusCode(403);
            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(ct);
            if (!await CustomQuoteOfferStore.SchemaPresentAsync(connection, ct)) return Ok(new { items = Array.Empty<object>(), paymentInitiated = false });
            var items = await CustomQuoteAcceptance.ListAsync(connection, advertiserId, key, DateTimeOffset.UtcNow, ct);
            // Stage 6: each offer carries its derived fulfillment stage and the actions this advertiser may take now.
            // Customer-safe: no provider identifiers, attempt numbers, observation codes or staff reasons.
            var evidence = await CustomQuoteFulfillmentReader.LoadAsync(connection, null, items.Select(i => i.Offer.Id).ToList(), ct);
            var checkoutEnabled = CustomQuoteCheckout.Enabled(config) && provider.Configured;
            var views = items.Select(i =>
            {
                var e = evidence[i.Offer.Id];
                var stage = CustomQuoteFulfillment.Derive(new(i.State, e.PaymentsAvailable, e.Attempts, e.Observations, e.Production));
                var can = CustomQuoteFulfillment.ForAdvertiser(stage, acceptanceEnabled: true, checkoutEnabled && e.PaymentsAvailable);
                return new
                {
                    offer = View(i.Offer, i.State, i.CurrentVersion, i.AcceptedAt, i.TermsJson, i.TermsSha256),
                    fulfillment = new
                    {
                        stage = stage.Code, nextStep = stage.NextStep, nextActor = stage.NextActor,
                        // Digest of the delivered advertisement, so the customer accepts exactly what was delivered.
                        deliveredArtifactSha256 = stage.Code == "DELIVERED"
                            ? e.Production?.LastOrDefault(x => x.Event == CustomQuoteProductionLifecycle.Delivered)?.ArtifactSha256 : null
                    },
                    capabilities = new
                    {
                        acceptOffer = can.AcceptOffer, startCheckout = can.StartCheckout, resumeCheckout = can.ResumeCheckout,
                        acceptDelivery = stage.Code == "DELIVERED" && CustomQuoteProductionStore.Enabled(config)
                    },
                    paymentStarted = e.Attempts.Count > 0
                };
            }).ToList();
            return Ok(new
            {
                // offer fields stay at item level for existing clients; fulfillment and capabilities are additive.
                items = views.Select(v => MergeItem(v.offer, v.fulfillment, v.capabilities)),
                paymentInitiated = views.Any(v => v.paymentStarted),
                paymentInstructions = checkoutEnabled && evidence.Values.Any(x => x.PaymentsAvailable) ? "AVAILABLE" : "NOT_AVAILABLE"
            });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    [HttpPost("accept")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Accept([FromBody] AcceptRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var subject = User.FindFirst("sub")?.Value;
        var key = CustomQuoteDesk.BindingKey(config);
        if (!CustomQuoteAcceptance.Enabled(config) || key is null || string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        if (request.OfferId == Guid.Empty || request.IdempotencyKey == Guid.Empty || !request.AcceptedExactTerms
            || !Hex64(request.OfferDigest) || !Hex64(request.TermsSha256))
            return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            if (await Customer(subject, ct) is not Guid advertiserId) return StatusCode(403);
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            if (!await CustomQuoteOfferStore.SchemaPresentAsync(connection, ct)) return NotFound();
            var result = await CustomQuoteAcceptance.AcceptAsync(connection, (NpgsqlTransaction)tx.GetDbTransaction(), request.OfferId,
                advertiserId, subject, request.OfferDigest, request.TermsSha256, request.IdempotencyKey.ToString("D"), key, ct);
            return result.Outcome switch
            {
                "ACCEPTED" or "REPLAYED" => Ok(new
                {
                    offer = View(result.Offer!, "ACCEPTED", result.Offer!.VersionNumber, result.AcceptedAt, result.TermsJson!, result.TermsSha256!),
                    replay = result.Outcome == "REPLAYED",
                    paymentInitiated = false, paymentInstructions = "NOT_AVAILABLE"
                }),
                "NOT_FOUND" => NotFound(),
                "ISSUER_CANNOT_ACCEPT" => StatusCode(403),
                _ => Conflict(new { error = result.Outcome, accepted = false, paymentInitiated = false })
            };
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    // Issue #891 stage 5: checkout for the advertiser's own ACCEPTED offer. Default-off (Runtime:CustomQuotePayments:Enabled)
    // and inert without the owner-provisioned provider key; requires live merchant identity before any provider request.
    // The amount, currency and expiry come only from the stored offer; the response carries only the provider's URL.
    [HttpPost("checkout")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(256)]
    public async Task<IActionResult> Checkout([FromBody] CheckoutRequest request, [FromServices] CustomQuoteCheckoutService checkout,
        [FromServices] ICustomQuoteCheckoutProvider provider, [FromServices] StarterLivePaymentReadback stripe, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var subject = User.FindFirst("sub")?.Value;
        var key = CustomQuoteDesk.BindingKey(config);
        if (!CustomQuoteAcceptance.Enabled(config) || !CustomQuoteCheckout.Enabled(config) || key is null || string.IsNullOrWhiteSpace(subject)
            || subject.Length > 128) return StatusCode(403);
        if (request.OfferId == Guid.Empty) return BadRequest();
        if (!provider.Configured) return StatusCode(503, new { error = "PAYMENT_PROVIDER_NOT_CONFIGURED", paymentInitiated = false });
        try
        {
            if (await Customer(subject, ct) is not Guid advertiserId) return StatusCode(403);
            var result = await checkout.StartAsync(db.Database.GetConnectionString()!, request.OfferId, advertiserId, subject, key,
                async token => (await stripe.ReadMerchantAsync(token)).MerchantVerified == true,
                config[CustomQuoteCheckout.ReturnBaseUrlKey] ?? Bliss.Domain.Commercial.CustomQuotePayment.DefaultReturnBaseUrl, ct);
            return result.Outcome switch
            {
                "CHECKOUT_READY" or "OPEN_SESSION_REUSED" => Ok(new { checkoutUrl = result.Url, attempt = result.Attempt, reused = result.Outcome == "OPEN_SESSION_REUSED" }),
                "NOT_FOUND" => NotFound(),
                "PROVIDER_OUTCOME_UNKNOWN" or "MERCHANT_NOT_VERIFIED" or "PROVIDER_NOT_CONFIGURED" or "RETURN_ORIGIN_NOT_AUTHORIZED" => StatusCode(503, new { error = result.Outcome, paymentInitiated = false }),
                _ => Conflict(new { error = result.Outcome, paymentInitiated = false })
            };
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    // Issue #891 stage 7: the customer accepts the delivered advertisement (the exact delivered artifact digest). Default-off
    // with the production switch. Records acceptance evidence only; no payment, charge or refund happens here.
    [HttpPost("accept-delivery")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(512)]
    public async Task<IActionResult> AcceptDelivery([FromBody] AcceptDeliveryRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var subject = User.FindFirst("sub")?.Value;
        // Same fail-closed policy as list and accept: without the server binding key no custom-quote customer action runs.
        if (!CustomQuoteAcceptance.Enabled(config) || !CustomQuoteProductionStore.Enabled(config) || CustomQuoteDesk.BindingKey(config) is null
            || string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        if (request.OfferId == Guid.Empty || request.IdempotencyKey == Guid.Empty || !request.AcceptedDelivery || !Hex64(request.ArtifactSha256))
            return BadRequest();
        try
        {
            if (await Customer(subject, ct) is not Guid advertiserId) return StatusCode(403);
            await using (var connection = new NpgsqlConnection(db.Database.GetConnectionString()))
            {
                await connection.OpenAsync(ct);
                if (!await CustomQuoteFulfillmentReader.ProductionSchemaPresentAsync(connection, null, ct)) return NotFound();
            }
            var result = await CustomQuoteProductionStore.CustomerAcceptDeliveryAsync(db.Database.GetConnectionString()!, request.OfferId, advertiserId,
                subject, request.ArtifactSha256!, request.IdempotencyKey.ToString("D"), ct);
            return result.Ok ? Ok(new { accepted = true, replay = result.Replay })
                : result.Outcome == "PRODUCTION_ORDER_NOT_FOUND" ? NotFound() : Conflict(new { error = result.Outcome, accepted = false });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }
}
