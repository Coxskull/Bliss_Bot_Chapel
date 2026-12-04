using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

// Aggregate-only Commercial Desk order feed (alpha.bliss-commercial-orders-readback/v1).
// Bliss stays the only order and payment ledger: counts come from the existing
// validated WeddingPlannerAuditEvents records. No customer, order, campaign or
// payment identifier leaves Bliss. Unknown stays null, never zero.
[ApiController]
[AllowAnonymous]
public sealed class CommercialOrdersReadbackController(BlissDbContext db) : ControllerBase
{
    public const string Schema = "alpha.bliss-commercial-orders-readback/v1";
    private const int MaxOffers = 1000;

    public sealed record Counts(int Created, int Accepted, int Paid, int Fulfilled);

    // Pure projection, kept separate for tests.
    public static object Project(Counts? counts, DateTimeOffset generatedUtc) => new Dictionary<string, object?>
    {
        ["schema"] = Schema,
        ["generated_utc"] = generatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'"),
        ["environment"] = "live",
        ["ledger_status"] = counts is null ? "UNAVAILABLE" : "CONNECTED",
        ["orders"] = new Dictionary<string, int?>
        {
            ["created"] = counts?.Created, ["accepted"] = counts?.Accepted, ["paid"] = counts?.Paid,
            ["fulfilled"] = counts?.Fulfilled,
            // No stored refund state: refunds/disputes are checked live with Stripe at reconciliation and release.
            ["refunded"] = null
        },
        ["amounts_usd_cents"] = new Dictionary<string, long?>
        {
            // Starter is fixed at 14900 USD cents per validated accepted / reconciled offer.
            ["contracted"] = counts is null ? null : 14900L * counts.Accepted,
            ["paid"] = counts is null ? null : 14900L * counts.Paid,
            ["refunded"] = null
        },
        // Offers carry no test flag; sandbox Stripe events are never stored. Unknown, not zero.
        ["excluded_test_or_fixture_orders"] = null,
        ["authority"] = new Dictionary<string, bool> { ["payment"] = false, ["outreach"] = false, ["fulfillment"] = false }
    };

    [HttpGet(GeminiEngineeringWorkload.CommercialOrdersRoute)]
    public async Task<IActionResult> Readback(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!GeminiEngineeringWorkload.IsCommercialOrdersVerified(HttpContext)) return Unauthorized();
        Counts? counts;
        try
        {
            var offers = await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x => x.Action == StarterServiceOffer.OfferAction && x.Outcome == "OFFERED" && x.ActorType == "OPERATOR")
                .OrderBy(x => x.OccurredAt).Select(x => new { x.Id, x.Detail }).Take(MaxOffers + 1).ToListAsync(ct);
            if (offers.Count > MaxOffers) counts = null; // Bounded: report unknown rather than a truncated count.
            else
            {
                var accepted = 0;
                foreach (var offer in offers)
                {
                    var terms = StarterServiceOffer.Parse(offer.Detail);
                    if (terms is not null && await StarterServiceOffer.CurrentAccepted(db, terms.CampaignId, offer.Id, ct) is not null)
                        accepted++;
                }
                var paid = await db.WeddingPlannerAuditEvents.AsNoTracking().CountAsync(x =>
                    x.Action == AdvertiserOperatorReviewController.StarterReconciliationAction && x.Outcome == "RECONCILED"
                    && x.ActorType == "OPERATOR" && x.Detail != null && x.Detail.StartsWith("quote:"), ct);
                var fulfilled = await db.WeddingPlannerAuditEvents.AsNoTracking().CountAsync(x =>
                    x.Action == StarterOrderCompletion.ApprovalAction && x.Outcome == "APPROVED" && x.ActorType == "ADVERTISER", ct);
                counts = new Counts(offers.Count, accepted, paid, fulfilled);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or Npgsql.NpgsqlException)
        { counts = null; }
        return Ok(Project(counts, DateTimeOffset.UtcNow));
    }
}
