using System.Data;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Controllers;

// AGM-015 T02: staff review and explicit linking of a customer's own budget statement (typically stated on its draft) to a
// separate, already VERIFIED commercial opportunity of the same advertiser (see CustomerBudgetLinks). Staff only. Nothing
// is promoted or created: drafts stay DRAFT/UNVERIFIED and no quote, order, payment or benchmark status changes.
[ApiController]
[Authorize]
[Route("api/internal/customer-budget-links")]
public sealed class StaffCustomerBudgetLinksController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config) : ControllerBase
{
    // Existing approved staff, or (Runtime:CommercialReview:StaffAccessEnabled) the issuer-assigned staff roles: any staff
    // role may review; only operator or admin may link or unlink.
    private bool Existing() => auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);
    private bool Allowed() => Existing() || CommercialReviewAccess.Enabled(config, auth) && CommercialReviewAccess.CanRead(User, auth);
    private bool AllowedToDecide() => Existing() || CommercialReviewAccess.Enabled(config, auth) && CommercialReviewAccess.CanDecide(User, auth);
    private bool Postgres() => db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL";

    // The advertiser's recent statements and its VERIFIED, ACTIVE opportunities with their latest link decision and its
    // re-validated state. The review GET is read-only.
    [HttpGet]
    public async Task<IActionResult> Review([FromQuery] Guid advertiserId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        if (advertiserId == Guid.Empty) return BadRequest(new { error = "ADVERTISER_REQUIRED" });
        if (!Postgres()) return StatusCode(503, new { error = "BUDGET_STATEMENTS_UNAVAILABLE" });
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            if (!await CustomerBudgetStatements.SchemaPresentAsync(connection, ct))
                return StatusCode(503, new { error = "BUDGET_STATEMENTS_UNAVAILABLE" });
            var statements = await CustomerBudgetStatements.ForAdvertiserAsync(connection, null, advertiserId, 20, ct);
            var targets = await db.AdvertiserOpportunities.AsNoTracking()
                .Where(o => o.AdvertiserProgram.AdvertiserId == advertiserId && o.AuthorityStatus == "VERIFIED" && o.Status == "ACTIVE")
                .OrderBy(o => o.Name).ThenBy(o => o.Id).Take(50)
                .Select(o => new { o.Id, o.Name, o.MarketCountryCode }).ToListAsync(ct);
            var opportunities = new List<object>();
            foreach (var t in targets)
            {
                var latest = await CustomerBudgetLinks.LatestAsync(db, advertiserId, t.Id, ct);
                var detail = CustomerBudgetLinks.Parse(latest);
                var evaluation = await CustomerBudgetLinks.EvaluateAsync(db, advertiserId, t.Id, ct);
                opportunities.Add(new
                {
                    opportunityId = t.Id, name = t.Name, marketCountry = t.MarketCountryCode,
                    // CURRENT, NONE, or REVIEW_REQUIRED_* (re-validated now: pin, consent, target, newer statement).
                    linkState = evaluation.State,
                    link = latest is null || detail is null ? null : new
                    {
                        linkId = latest.Id, outcome = latest.Outcome, statementId = detail.StatementId, decidedAt = latest.OccurredAt
                    }
                });
            }
            return Ok(new
            {
                statements = statements.Select(s => new
                {
                    statementId = s.Id, sourceOpportunityId = s.OpportunityId, campaignId = s.CampaignId, marketCountry = s.MarketCountryCode,
                    amountMinor = s.AmountMinor, currency = s.CurrencyCode, currencyExponent = s.CurrencyExponent, statedAt = s.StatedAt
                }),
                opportunities,
                // Quotes on the advertiser's verified opportunities (ids only), so staff can open the read-only desk preview.
                quotes = await db.Quotes.AsNoTracking()
                    .Where(q => q.AdvertiserOpportunity != null && q.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId == advertiserId
                        && q.AdvertiserOpportunity.AuthorityStatus == "VERIFIED")
                    .OrderByDescending(q => q.UpdatedAt).ThenBy(q => q.Id).Take(20)
                    .Select(q => new { quoteId = q.Id, opportunityId = q.AdvertiserOpportunityId, q.Status, q.CurrencyCode, q.CurrentVersionNumber })
                    .ToListAsync(ct),
                quoteIssuance = "UNCHANGED", authorityPromotion = "NONE"
            });
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public Task<IActionResult> Link([FromBody] CustomerBudgetLinks.LinkRequest request, CancellationToken ct) =>
        Decide(subject => CustomerBudgetLinks.LinkAsync(db, subject, request, DateTime.UtcNow, ct), ct);

    [HttpPost("unlink")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public Task<IActionResult> Unlink([FromBody] CustomerBudgetLinks.UnlinkRequest request, CancellationToken ct) =>
        Decide(subject => CustomerBudgetLinks.UnlinkAsync(db, subject, request, DateTime.UtcNow, ct), ct);

    private async Task<IActionResult> Decide(Func<string, Task<CustomerBudgetLinks.Result>> decide, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var subject = User.FindFirst("sub")?.Value;
        if (!AllowedToDecide() || string.IsNullOrWhiteSpace(subject)) return StatusCode(403);
        if (!Postgres()) return StatusCode(503, new { error = "BUDGET_STATEMENTS_UNAVAILABLE" });
        // One serializable transaction: the checks, the current-link read and the append happen in one snapshot.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            if (!await CustomerBudgetStatements.SchemaPresentAsync((NpgsqlConnection)db.Database.GetDbConnection(), ct))
                return StatusCode(503, new { error = "BUDGET_STATEMENTS_UNAVAILABLE" });
            var result = await decide(subject);
            if (result.Status is 200 or 201) await tx.CommitAsync(ct);
            return result.Status switch
            {
                201 or 200 => StatusCode(result.Status, new
                {
                    linkId = result.LinkId, replay = result.Replay, outcome = result.Recorded?.Outcome,
                    targetOpportunityId = result.Recorded?.TargetOpportunityId, statementId = result.Recorded?.StatementId,
                    quoteIssuance = "UNCHANGED", authorityPromotion = "NONE"
                }),
                403 => StatusCode(403),
                _ => StatusCode(result.Status, new { error = result.Error })
            };
        }
        catch (Exception e) when (e is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation }
            || e is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation } })
        {
            return Conflict(new { error = "CONCURRENT_DECISION_RETRY" });
        }
    }
}
