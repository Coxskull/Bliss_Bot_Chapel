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
    public sealed record AcceptRequest(Guid OfferId, string? OfferDigest, Guid IdempotencyKey, bool AcceptedExactTerms);

    private async Task<Guid?> Customer(string subject, CancellationToken ct)
    {
        var advertiserId = await AdvertiserCampaignDraftsController.ActiveBusinessFor(db, auth, User).SingleOrDefaultAsync(ct);
        return advertiserId != Guid.Empty && await StarterServiceOffer.ActiveMember(db, advertiserId, subject, ct) ? advertiserId : null;
    }

    private static object View(CustomQuoteOfferStore.StoredOffer o, string state, int currentVersion, DateTimeOffset? acceptedAt) => new
    {
        offerId = o.Id, quoteId = o.QuoteId, offerVersion = o.VersionNumber, currentVersion, orderReference = o.OrderReference,
        amountMinor = o.AmountMinor, currency = o.CurrencyCode, amountFormatted = Iso4217.Format(o.AmountMinor, o.CurrencyCode),
        issuedAt = o.IssuedAt, expiresAt = o.ExpiresAt, offerDigest = o.BindingDigest, state, acceptedAt,
        scope = StaffCustomQuoteDeskController.Scope
    };

    [HttpGet]
    public async Task<IActionResult> Mine(CancellationToken ct)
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
            return Ok(new
            {
                items = items.Select(i => View(i.Offer, i.State, i.CurrentVersion, i.AcceptedAt)),
                paymentInitiated = false, paymentInstructions = "NOT_AVAILABLE"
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
            || request.OfferDigest is not { Length: 64 } || !request.OfferDigest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            if (await Customer(subject, ct) is not Guid advertiserId) return StatusCode(403);
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            if (!await CustomQuoteOfferStore.SchemaPresentAsync(connection, ct)) return NotFound();
            var result = await CustomQuoteAcceptance.AcceptAsync(connection, (NpgsqlTransaction)tx.GetDbTransaction(), request.OfferId,
                advertiserId, subject, request.OfferDigest, request.IdempotencyKey.ToString("D"), key, ct);
            return result.Outcome switch
            {
                "ACCEPTED" or "REPLAYED" => Ok(new
                {
                    offer = View(result.Offer!, "ACCEPTED", result.Offer!.VersionNumber, result.AcceptedAt), replay = result.Outcome == "REPLAYED",
                    paymentInitiated = false, paymentInstructions = "NOT_AVAILABLE"
                }),
                "NOT_FOUND" => NotFound(),
                "ISSUER_CANNOT_ACCEPT" => StatusCode(403),
                _ => Conflict(new { error = result.Outcome, accepted = false, paymentInitiated = false })
            };
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }
}
