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
public sealed class CommercialOrdersReadbackController(BlissDbContext db, IHostEnvironment host) : ControllerBase
{
    public const string Schema = "alpha.bliss-commercial-orders-readback/v1";
    private const int MaxOffers = 500;

    // Null = unprovable (never zero). Paid/fulfilled are proven by signed live Stripe receipts.
    // Created/accepted are exact only when every offer is proven paid or carries an operator
    // provenance attestation (StarterOfferProvenance); attested test/fixture offers are excluded.
    public sealed record Counts(int? Created, int? Accepted, int Paid, int Fulfilled, int? ExcludedTestOrFixture = null);

    // Per validated distinct offer version: accepted (CurrentAccepted), paid (canonical reconciliation linked to the
    // signed live exact-link receipt), fulfilled (canonical final approval of the latest acknowledged package).
    public sealed record OfferState(bool Accepted, bool Paid, bool Fulfilled, string? Provenance = null);

    public static Counts Aggregate(IReadOnlyCollection<OfferState> offers)
    {
        // A signed live payment is real money: never excluded, whatever was attested.
        bool PaidOrder(OfferState x) => x.Accepted && x.Paid;
        bool TestOnly(OfferState x) => !PaidOrder(x) && x.Provenance == StarterOfferProvenance.Test;
        var paid = offers.Count(PaidOrder);
        var fulfilled = offers.Count(x => PaidOrder(x) && x.Fulfilled);
        var counted = offers.Where(x => !TestOnly(x)).ToArray();
        var allProven = offers.All(x => PaidOrder(x) || x.Provenance is StarterOfferProvenance.Live or StarterOfferProvenance.Test);
        return new(allProven ? counted.Length : null, allProven ? counted.Count(x => x.Accepted) : null, paid, fulfilled,
            allProven ? offers.Count(TestOnly) : null);
    }

    // Pure projection, kept separate for tests.
    public static object Project(Counts? counts, DateTimeOffset generatedUtc, bool live = true) => new Dictionary<string, object?>
    {
        ["schema"] = Schema,
        ["generated_utc"] = generatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'"),
        ["environment"] = live ? "live" : "test",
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
            // Starter-only scope, fixed 14900 USD cents. Paid is historical reconciled, not net or available cash.
            ["contracted"] = counts?.Accepted is int accepted ? 14900L * accepted : null,
            ["paid"] = counts is null ? null : 14900L * counts.Paid,
            ["refunded"] = null
        },
        // Exact only when every offer is paid or operator-attested (auditable complete exclusion).
        ["excluded_test_or_fixture_orders"] = counts?.ExcludedTestOrFixture,
        ["authority"] = new Dictionary<string, bool> { ["payment"] = false, ["outreach"] = false, ["fulfillment"] = false }
    };

    public sealed record CustomerOrder(Guid AdvertiserId, OfferState State);

    private async Task<CustomerOrder> Evaluate(Guid offerId, StarterServiceOffer.Terms terms, CancellationToken ct)
    {
        var offer = await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.Id == offerId)
            .Select(x => new { x.AdvertiserId, x.WorkspaceId }).SingleAsync(ct);
        var provenance = offer.WorkspaceId is Guid workspace
            ? await StarterOfferProvenance.Recorded(db, new(offerId, terms.CampaignId, offer.AdvertiserId, workspace), ct) : null;
        var state = await EvaluatePayment(offerId, terms, ct);
        return new(offer.AdvertiserId, state with { Provenance = provenance });
    }

    internal async Task<OfferState> EvaluatePayment(Guid offerId, StarterServiceOffer.Terms terms, CancellationToken ct)
    {
        var accepted = await StarterServiceOffer.CurrentAccepted(db, terms.CampaignId, offerId, ct);
        if (accepted is null) return new(false, false, false);
        var progress = await StarterServiceOffer.OrderProgressReference(db, accepted, terms.CampaignId, ct);
        if (progress.Milestone != "RECONCILIATION_RECORDED" || progress.ReconciliationId is not Guid reconciliationId
            || await StarterArtworkDelivery.Reconciliation(db, accepted.AdvertiserId, accepted.WorkspaceId, terms.CampaignId, reconciliationId, ct) is null)
            return new(true, false, false);
        var original = await StarterPackageEvidence.Recorded(db, terms, accepted, reconciliationId, ct);
        if (original is null) return new(true, true, false);
        var revision = await StarterPackageEvidence.RecordedRevision(db, accepted, original, ct);
        var revised = revision is null ? null : await StarterPackageEvidence.RecordedRevised(db, terms, accepted, reconciliationId, original, ct);
        if (revision is not null && revised is null) return new(true, true, false);
        var current = revised ?? original;
        var receipt = await StarterPackageEvidence.RecordedReceipt(db, accepted, current, ct);
        var approval = receipt is null ? null : await StarterOrderCompletion.RecordedApproval(db, accepted, current, receipt, ct);
        return new(true, true, approval is not null);
    }

    [HttpGet(GeminiEngineeringWorkload.CommercialOrdersRoute)]
    public async Task<IActionResult> Readback(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!GeminiEngineeringWorkload.IsCommercialOrdersVerified(HttpContext)) return Unauthorized();
        return Ok(await ReadAsync(ct));
    }

    // Same aggregate for in-process callers (Mission Control composition); never a second ledger.
    public static async Task<System.Text.Json.Nodes.JsonNode> ReadAsync(BlissDbContext db, IHostEnvironment host, CancellationToken ct) =>
        System.Text.Json.JsonSerializer.SerializeToNode(await new CommercialOrdersReadbackController(db, host).ReadAsync(ct))!;

    // Staff-only customer value view: no identifiers or new billing authority.
    // Observed historical gross receipts are not predicted CLV, profit or recurring subscriptions.
    public static object ProjectCustomerValue(IReadOnlyCollection<CustomerOrder>? orders, DateTimeOffset generatedUtc, bool live)
    {
        var paid = orders?.Where(x => x.State.Accepted && x.State.Paid).GroupBy(x => x.AdvertiserId)
            .Select(g => g.Count()).ToArray();
        // Dictionary so the always-null fields survive the production WhenWritingNull policy
        // (the staff renderer requires every key); key names are unchanged.
        return new Dictionary<string, object?>
        {
            ["schema"] = "alpha.bliss-customer-value/v1",
            ["generated_utc"] = generatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'"),
            ["environment"] = live ? "live" : "test",
            ["ledger_status"] = paid is null ? "UNAVAILABLE" : "CONNECTED",
            ["paying_advertisers"] = paid?.Length,
            ["repeat_paying_advertisers"] = paid?.Count(n => n > 1),
            ["historical_paid_orders"] = paid?.Sum(),
            ["historical_gross_usd_cents"] = paid is null ? (long?)null : 14900L * paid.Sum(),
            ["mean_historical_gross_per_paying_advertiser_usd_cents"] = paid is { Length: > 0 } ? (decimal?)(14900m * paid.Sum() / paid.Length) : null,
            ["predicted_lifetime_value_usd_cents"] = null,
            ["recurring_revenue_usd_cents"] = null,
            ["net_revenue_usd_cents"] = null,
            ["authority"] = new Dictionary<string, bool> { ["payment"] = false, ["outreach"] = false, ["fulfillment"] = false }
        };
    }

    public static async Task<object> ReadCustomerValueAsync(BlissDbContext db, IHostEnvironment host, CancellationToken ct)
    {
        var (orders, invalid) = await new CommercialOrdersReadbackController(db, host).ReadSnapshotAsync(ct);
        return ProjectCustomerValue(invalid ? null : orders, DateTimeOffset.UtcNow, host.IsProduction());
    }

    private async Task<object> ReadAsync(CancellationToken ct)
    {
        var (orders, invalid) = await ReadSnapshotAsync(ct);
        var counts = orders is null ? null : Aggregate(orders.Select(x => x.State).ToArray());
        if (counts is not null && invalid) counts = counts with { Created = null, Accepted = null, ExcludedTestOrFixture = null };
        return Project(counts, DateTimeOffset.UtcNow, host.IsProduction());
    }

    private async Task<(List<CustomerOrder>? Orders, bool Invalid)> ReadSnapshotAsync(CancellationToken ct)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            var rows = await db.WeddingPlannerAuditEvents.AsNoTracking()
                .Where(x => x.Action == StarterServiceOffer.OfferAction && x.Outcome == "OFFERED" && x.ActorType == "OPERATOR")
                .OrderBy(x => x.Id).Select(x => new { x.Id, x.Detail }).Take(MaxOffers + 1).ToListAsync(ct);
            if (rows.Count > MaxOffers) return (null, true);
            var states = new List<CustomerOrder>();
            var invalid = false;
            foreach (var row in rows)
            {
                var terms = StarterServiceOffer.Parse(row.Detail);
                if (terms is null || row.Id != StarterServiceOffer.OfferId(terms.CampaignId, terms.CampaignDigest)
                    || terms.AmountCents != 14900 || terms.Currency != "usd") { invalid = true; continue; }
                states.Add(await Evaluate(row.Id, terms, ct));
            }
            await tx.CommitAsync(ct);
            return (states, invalid);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or Npgsql.NpgsqlException)
        { return (null, true); }
    }
}
