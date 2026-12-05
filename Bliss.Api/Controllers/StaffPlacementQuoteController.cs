using System.Data;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

// Single-placement Economics desk for one current approved match: generate the evidence-backed rate (existing
// RateRecommendationService, which fails closed without a matching benchmark), author a one-line DRAFT quote at
// the recommended target (existing QuoteService), and have a different reviewer approve or reject it. An approved
// quote is exactly what GET /api/internal/commercial-opportunities offers for the existing proposal draft and the
// #795 advertiser offer. No price is typed by hand, nothing is reserved, offered, sent or paid.
// Default-off: Runtime:PlacementQuotes:Enabled.
[ApiController]
[Authorize]
[Route("api/internal/commercial-placement-quote")]
public sealed class StaffPlacementQuoteController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config,
    RateRecommendationService rates, QuoteService quotes) : ControllerBase
{
    public const string EnabledKey = "Runtime:PlacementQuotes:Enabled";
    public const string Source = "BLISS_PLACEMENT_DESK";
    public sealed record RateRequest(Guid MatchId, Guid InventorySlotId, Guid GeographicMarketId, string PricingModelCode);
    public sealed record QuoteRequest(Guid MatchId, Guid RecommendationId, Guid WorkspaceId, string PlanEvidenceSha256, bool PlanReviewed);
    public sealed record ReviewRequest(Guid QuoteId, Guid QuoteVersionId, Guid WorkspaceId, string Decision, string Rationale, bool TermsReviewed);

    private bool Allowed() => config.GetValue<bool>(EnabledKey) && auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);

    // Same current-approval rule as the commercial-proposal POST: verified active match whose newest evaluation is
    // approved by the newest completed review, under the active rule.
    private async Task<BlissMatch?> CurrentApprovedMatch(Guid matchId, CancellationToken ct)
    {
        var m = await db.BlissMatches.AsNoTracking().Include(x => x.Creator).Include(x => x.RuleVersion)
            .Include(x => x.AdvertiserOpportunity).ThenInclude(x => x.AdvertiserProgram).SingleOrDefaultAsync(x => x.Id == matchId, ct);
        if (m is null || m.Status != "APPROVED" || !m.RuleVersion.IsActive || m.Creator.AuthorityStatus != "VERIFIED"
            || m.AdvertiserOpportunity.AuthorityStatus != "VERIFIED" || m.AdvertiserOpportunity.Status != "ACTIVE"
            || m.AdvertiserOpportunity.AdvertiserProgram.Status != "ACTIVE") return null;
        var evaluation = await db.MatchEvaluationRuns.AsNoTracking().Where(x => x.BlissMatchId == m.Id)
            .OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        var review = await db.MatchReviewDecisions.AsNoTracking().Where(x => x.BlissMatchId == m.Id)
            .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        return evaluation is null || evaluation.Status != "COMPLETED" || evaluation.CompletedAt is null || evaluation.RuleVersionId != m.RuleVersionId
            || evaluation.CreatorId != m.CreatorId || review is null || review.Status != "COMPLETED" || review.CreatorId != m.CreatorId
            || review.MatchEvaluationRunId != evaluation.Id || review.Decision != "APPROVE" || review.ResultingMatchStatus != "APPROVED"
            || review.CompletedAt < evaluation.CompletedAt ? null : m;
    }

    private async Task<bool> PrimaryWorkspace(Guid advertiserId, Guid workspaceId, CancellationToken ct)
    {
        var ws = await db.WeddingPlannerWorkspaces.AsNoTracking().Where(x => x.AdvertiserId == advertiserId && x.Status == "ACTIVE" && x.IsPrimary)
            .Select(x => x.Id).Take(2).ToArrayAsync(ct);
        return ws.Length == 1 && ws[0] == workspaceId;
    }

    [HttpPost("rate")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Rate([FromBody] RateRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        if (request.MatchId == Guid.Empty || request.InventorySlotId == Guid.Empty || request.GeographicMarketId == Guid.Empty
            || request.PricingModelCode is not { Length: > 0 and <= 64 } || request.PricingModelCode.Any(char.IsControl)) return BadRequest();
        var m = await CurrentApprovedMatch(request.MatchId, ct);
        if (m is null) return Conflict(new { error = "Current approved match required." });
        if (!await db.AdInventorySlots.AsNoTracking().AnyAsync(x => x.Id == request.InventorySlotId && x.IsAvailable && x.ContentItem.CreatorId == m.CreatorId, ct))
            return Conflict(new { error = "Available inventory of the matched creator required." });
        if (!await db.GeographicMarkets.AsNoTracking().AnyAsync(x => x.Id == request.GeographicMarketId && x.IsActive
                && x.CountryCode == m.AdvertiserOpportunity.MarketCountryCode, ct))
            return Conflict(new { error = "Active market in the opportunity's country required." });
        // One recommendation per match, slot, market, model and UTC day: same-day repeats replay, a new day re-prices.
        var key = "rate:" + ControlledAiService.Hash(string.Join(":", m.Id.ToString("N"), request.InventorySlotId.ToString("N"),
            request.GeographicMarketId.ToString("N"), request.PricingModelCode, DateTime.UtcNow.ToString("yyyy-MM-dd")));
        try
        {
            var r = await rates.GenerateAsync(new GenerateRateRecommendationCommand(m.CreatorId, request.InventorySlotId, request.GeographicMarketId,
                request.PricingModelCode, null, m.AdvertiserOpportunityId, m.Id, m.AdvertiserOpportunity.Category, null, Source, key), ct);
            var x = r.Recommendation;
            return Ok(new { recommendationId = x.Id, currency = x.CurrencyCode, low = x.RangeLow, target = x.RangeTarget, high = x.RangeHigh,
                confidence = x.ConfidenceLevel, benchmarkAsOf = x.BenchmarkAsOf, factors = x.Factors.OrderBy(f => f.SortOrder).Select(f => new { f.FactorCode, f.AdjustmentMultiplier, f.Rationale }),
                replay = r.IsReplay, quoted = false, inventoryReserved = false });
        }
        catch (InvalidOperationException e) when (!CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent request; reload." }); }
    }

    [HttpPost]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Create([FromBody] QuoteRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value; if (string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        if (request.MatchId == Guid.Empty || request.RecommendationId == Guid.Empty || request.WorkspaceId == Guid.Empty || !request.PlanReviewed
            || !CreatorCompensationProposal.ValidDocumentHash(request.PlanEvidenceSha256)) return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var m = await CurrentApprovedMatch(request.MatchId, ct);
            if (m is null || !await PrimaryWorkspace(m.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId, request.WorkspaceId, ct))
                return Conflict(new { error = "Current approved match and its advertiser's primary workspace required." });
            var r = await db.RateRecommendations.AsNoTracking().Include(x => x.GeographicMarket).SingleOrDefaultAsync(x => x.Id == request.RecommendationId, ct);
            if (r is null || r.BlissMatchId != m.Id || r.CreatorId != m.CreatorId || r.AdvertiserOpportunityId != m.AdvertiserOpportunityId
                || r.AdInventorySlotId is not Guid slot || r.RangeTarget <= 0 || decimal.Round(r.RangeTarget, 2) != r.RangeTarget
                || !r.GeographicMarket.IsActive || r.GeographicMarket.CountryCode != m.AdvertiserOpportunity.MarketCountryCode
                || r.CurrencyCode is not { Length: 3 } || r.CurrencyCode.Any(c => c is < 'A' or > 'Z'))
                return Conflict(new { error = "Recommendation must belong to this match, creator, opportunity and market." });
            if (!await db.AdInventorySlots.AsNoTracking().AnyAsync(x => x.Id == slot && x.IsAvailable && x.ContentItem.CreatorId == m.CreatorId
                    && (!r.ContentItemId.HasValue || x.ContentItemId == r.ContentItemId), ct)) return Conflict(new { error = "Quoted inventory is unavailable." });
            var key = ControlledAiService.Hash(string.Join(":", m.Id.ToString("D"), r.Id.ToString("D"), request.WorkspaceId.ToString("D"), request.PlanEvidenceSha256));
            // The quote amount is the recommended target, never a hand-typed number.
            var result = await quotes.CreateAsync(new CreateQuoteCommand(m.AdvertiserOpportunityId, subject,
                "Reviewed single-placement plan SHA-256: " + request.PlanEvidenceSha256,
                [new QuoteLineCommand(r.Id, "Creator placement", 1m, r.RangeTarget)], Source, key), ct);
            var q = result.Quote; var v = q.Versions.SingleOrDefault(x => x.Id == result.NewQuoteVersionId);
            if (q.AdvertiserOpportunityId != m.AdvertiserOpportunityId || v is null || v.LineItems.Count != 1 || v.TotalAmount != r.RangeTarget
                || v.CurrencyCode != r.CurrencyCode) return Conflict();
            await tx.CommitAsync(ct);
            return Ok(new { quoteId = q.Id, quoteVersionId = v.Id, status = q.Status, amount = v.TotalAmount, currency = v.CurrencyCode,
                replay = result.IsReplay, approvalGranted = false, inventoryReserved = false, paymentAuthorized = false });
        }
        catch (InvalidOperationException e) when (!CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent request; reload." }); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    [HttpPost("review")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Review([FromBody] ReviewRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed() || !BlissAuthorization.CanReviewWorkspace(User, auth, request.WorkspaceId)) return StatusCode(403);
        var subject = User.FindFirst("sub")?.Value; if (string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        if (request.QuoteId == Guid.Empty || request.QuoteVersionId == Guid.Empty || !request.TermsReviewed
            || request.Decision is not ("APPROVED" or "REJECTED") || request.Rationale is not { Length: >= 10 and <= 1000 }
            || request.Rationale.Any(char.IsControl)) return BadRequest();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var q = await db.Quotes.AsNoTracking().Include(x => x.Versions).ThenInclude(v => v.LineItems).ThenInclude(l => l.RateRecommendation)
                .Include(x => x.AdvertiserOpportunity).ThenInclude(o => o!.AdvertiserProgram).SingleOrDefaultAsync(x => x.Id == request.QuoteId, ct);
            var v = q?.Versions.SingleOrDefault(x => x.VersionNumber == q.CurrentVersionNumber);
            if (q is null || v is null || q.SourceSystem != Source || v.SourceSystem != Source || v.Id != request.QuoteVersionId || v.LineItems.Count != 1
                || q.AdvertiserOpportunity is null || !await PrimaryWorkspace(q.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId, request.WorkspaceId, ct)) return Conflict();
            // Separation of duties: the author of the quote version cannot approve it.
            if (string.Equals(v.CreatedBy, subject, StringComparison.Ordinal) || string.Equals(q.RequestedBy, subject, StringComparison.Ordinal))
                return StatusCode(403, new { error = "A different reviewer must decide this quote." });
            if (request.Decision == "APPROVED")
            {
                var line = v.LineItems.Single();
                if (line.RateRecommendation.BlissMatchId is not Guid matchId || await CurrentApprovedMatch(matchId, ct) is null)
                    return Conflict(new { error = "Quoted match is no longer a current approved match." });
            }
            var key = ControlledAiService.Hash(q.Id.ToString("D") + ":" + v.Id.ToString("D") + ":" + request.Decision + ":" + request.Rationale.Trim());
            var result = await quotes.DecideApprovalAsync(new DecideQuoteApprovalCommand(q.Id, v.Id, request.Decision, subject, request.Rationale.Trim(),
                "BLISS_PLACEMENT_REVIEW", key), ct);
            var decision = await db.QuoteApprovalDecisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == result.ActionId, ct);
            if (decision is null || decision.QuoteId != q.Id || decision.QuoteVersionId != v.Id || decision.Decision != request.Decision
                || result.Quote.Status != request.Decision) return Conflict();
            await tx.CommitAsync(ct);
            return Ok(new { quoteId = q.Id, quoteVersionId = v.Id, decisionId = decision.Id, status = decision.Decision, amount = v.TotalAmount,
                currency = v.CurrencyCode, replay = result.IsReplay, inventoryReserved = false, paymentAuthorized = false, offered = false });
        }
        catch (InvalidOperationException e) when (!CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent request; reload." }); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }
}
