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
    // Source system of the placement desk's own independent approval decision (author != reviewer is enforced there).
    public const string ReviewSource = "BLISS_PLACEMENT_REVIEW";
    // Explicit freshness policy: a quote may be drafted or approved only from a recommendation priced within the
    // last 7 days on a benchmark effective within the last 180 days. ENGINEERING DEFAULT (fail-closed staleness guard),
    // not an owner-approved commercial pricing policy; the owner may set different windows.
    public const string FreshnessPolicyStatus = "ENGINEERING_DEFAULT_NOT_OWNER_APPROVED";
    public static readonly TimeSpan MaxRecommendationAge = TimeSpan.FromDays(7), MaxBenchmarkAge = TimeSpan.FromDays(180);
    public static bool Fresh(RateRecommendation r, DateTime now) =>
        r.CreatedAt <= now && now - r.CreatedAt <= MaxRecommendationAge && r.BenchmarkAsOf is DateTime b && b <= now && now - b <= MaxBenchmarkAge;

    // The plan hash is computed from the canonical recommendation, never accepted as an arbitrary caller value:
    // the reviewer confirms exactly this match, slot, market, currency, target, benchmark date and pricing rule.
    public static string PlanSha256(Guid matchId, RateRecommendation r) => ControlledAiService.Hash(System.Text.Json.JsonSerializer.Serialize(new
    {
        schema = "alpha.placement-quote-plan/v1", matchId, recommendationId = r.Id, slotId = r.AdInventorySlotId, marketId = r.GeographicMarketId,
        currency = r.CurrencyCode, target = r.RangeTarget.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
        // Microsecond precision: identical whether the recommendation is read back from PostgreSQL or still in memory.
        benchmarkAsOf = r.BenchmarkAsOf?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", System.Globalization.CultureInfo.InvariantCulture),
        pricingRuleVersionId = r.PricingRuleVersionId,
        pricedAt = r.CreatedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", System.Globalization.CultureInfo.InvariantCulture)
    }));

    // The reviewed plan digest is stored on the quote version; approval recomputes it from the current recommendation.
    public static string PlanNote(string planSha256) => "Reviewed single-placement plan SHA-256: " + planSha256;

    // AGM-015 T02: optional explicit local CPM scope (two stored 30s/60s anchors, channel, calibration). All four or none;
    // with them the line is priced from local evidence on the nonlinear duration curve and measured impressions.
    public sealed record RateRequest(Guid MatchId, Guid InventorySlotId, Guid GeographicMarketId, string PricingModelCode,
        Guid? LocalCpmAnchor30ObservationId = null, Guid? LocalCpmAnchor60ObservationId = null,
        string? LocalCpmMediaChannel = null, string? LocalCpmCalibrationVersion = null);

    public static LocalCpmReference? LocalCpm(RateRequest r, out bool invalid)
    {
        var given = new object?[] { r.LocalCpmAnchor30ObservationId, r.LocalCpmAnchor60ObservationId, r.LocalCpmMediaChannel, r.LocalCpmCalibrationVersion }
            .Count(x => x is not null);
        invalid = given is not (0 or 4)
            || given == 4 && (r.LocalCpmAnchor30ObservationId == Guid.Empty || r.LocalCpmAnchor60ObservationId == Guid.Empty
                || r.LocalCpmMediaChannel is not { Length: > 0 and <= 64 } || r.LocalCpmMediaChannel.Any(char.IsControl)
                || r.LocalCpmCalibrationVersion is not { Length: > 0 and <= 64 } || r.LocalCpmCalibrationVersion.Any(char.IsControl));
        return given == 4 && !invalid ? new LocalCpmReference(r.LocalCpmAnchor30ObservationId!.Value, r.LocalCpmAnchor60ObservationId!.Value,
            r.LocalCpmMediaChannel!, r.LocalCpmCalibrationVersion!) : null;
    }
    public sealed record QuoteRequest(Guid MatchId, Guid RecommendationId, Guid WorkspaceId, string PlanEvidenceSha256, bool PlanReviewed);
    public sealed record ReviewRequest(Guid QuoteId, Guid QuoteVersionId, Guid WorkspaceId, string Decision, string Rationale, bool TermsReviewed);

    private bool Allowed() => config.GetValue<bool>(EnabledKey) && auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);

    // Same current-approval rule as the commercial-proposal POST: verified active match whose newest evaluation is
    // approved by the newest completed review, under the active rule.
    private Task<BlissMatch?> CurrentApprovedMatch(Guid matchId, CancellationToken ct) => CurrentApprovedMatchAsync(db, matchId, ct);

    // Shared with the custom-quote Commercial Desk (issue #891), which re-checks the same eligibility at issuance.
    public static async Task<BlissMatch?> CurrentApprovedMatchAsync(BlissDbContext db, Guid matchId, CancellationToken ct)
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
        var localCpm = LocalCpm(request, out var localCpmInvalid);
        if (localCpmInvalid) return BadRequest(new { error = "LOCAL_CPM_SCOPE_REQUIRED" });
        try
        {
            // Prechecks and generation in one serializable transaction: a stale or failed result is never committed.
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var now = DateTime.UtcNow;
            var m = await CurrentApprovedMatch(request.MatchId, ct);
            if (m is null) return Conflict(new { error = "Current approved match required." });
            if (!await CommercialPlacementOffer.SlotEffectivelyAvailable(db, request.InventorySlotId, m.CreatorId, null, now, ct))
                return Conflict(new { error = "Effectively available inventory of the matched creator required (not held, ledger readable)." });
            if (!await db.GeographicMarkets.AsNoTracking().AnyAsync(x => x.Id == request.GeographicMarketId && x.IsActive
                    && x.CountryCode == m.AdvertiserOpportunity.MarketCountryCode, ct))
                return Conflict(new { error = "Active market in the opportunity's country required." });
            // One recommendation per match, slot, market, model and UTC day: same-day repeats replay, a new day re-prices.
            var key = "rate:" + ControlledAiService.Hash(string.Join(":", m.Id.ToString("N"), request.InventorySlotId.ToString("N"),
                request.GeographicMarketId.ToString("N"), request.PricingModelCode, DateTime.UtcNow.ToString("yyyy-MM-dd"))
                + (localCpm is null ? "" : ":" + string.Join(":", localCpm.Anchor30ObservationId.ToString("N"),
                    localCpm.Anchor60ObservationId.ToString("N"), localCpm.MediaChannel, localCpm.CalibrationVersion)));
            var r = await rates.GenerateAsync(new GenerateRateRecommendationCommand(m.CreatorId, request.InventorySlotId, request.GeographicMarketId,
                request.PricingModelCode, null, m.AdvertiserOpportunityId, m.Id, m.AdvertiserOpportunity.Category, null, Source, key, localCpm), ct);
            var x = r.Recommendation;
            if (x.BlissMatchId != m.Id || x.AdInventorySlotId != request.InventorySlotId || x.GeographicMarketId != request.GeographicMarketId) return Conflict();
            now = DateTime.UtcNow; // after pricing: a just-created recommendation is never "from the future"
            if (!Fresh(x, now)) return Conflict(new { error = "Benchmark or recommendation outside the freshness policy; nothing priced.",
                benchmarkAsOf = x.BenchmarkAsOf, maxBenchmarkAgeDays = MaxBenchmarkAge.TotalDays, maxRecommendationAgeDays = MaxRecommendationAge.TotalDays });
            await tx.CommitAsync(ct);
            return Ok(new { recommendationId = x.Id, currency = x.CurrencyCode, low = x.RangeLow, target = x.RangeTarget, high = x.RangeHigh,
                confidence = x.ConfidenceLevel, benchmarkAsOf = x.BenchmarkAsOf, benchmarkAgeDays = x.BenchmarkAsOf is DateTime b ? Math.Floor((now - b).TotalDays) : (double?)null,
                pricedAt = x.CreatedAt, planSha256 = PlanSha256(m.Id, x),
                freshnessPolicy = new { maxRecommendationAgeDays = MaxRecommendationAge.TotalDays, maxBenchmarkAgeDays = MaxBenchmarkAge.TotalDays, status = FreshnessPolicyStatus },
                factors = x.Factors.OrderBy(f => f.SortOrder).Select(f => new { f.FactorCode, f.AdjustmentMultiplier, f.Rationale }),
                // A replay is today's existing recommendation, priced at pricedAt, not a fresh pricing run.
                replay = r.IsReplay, freshlyPriced = !r.IsReplay, quoted = false, inventoryReserved = false });
        }
        catch (InvalidOperationException e) when (!CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent request; reload." }); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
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
            var now = DateTime.UtcNow;
            var r = await db.RateRecommendations.AsNoTracking().Include(x => x.GeographicMarket).SingleOrDefaultAsync(x => x.Id == request.RecommendationId, ct);
            if (r is null || r.BlissMatchId != m.Id || r.CreatorId != m.CreatorId || r.AdvertiserOpportunityId != m.AdvertiserOpportunityId
                || r.AdInventorySlotId is not Guid slot || r.RangeTarget <= 0 || decimal.Round(r.RangeTarget, 2) != r.RangeTarget
                || !r.GeographicMarket.IsActive || r.GeographicMarket.CountryCode != m.AdvertiserOpportunity.MarketCountryCode
                || r.CurrencyCode is not { Length: 3 } || r.CurrencyCode.Any(c => c is < 'A' or > 'Z'))
                return Conflict(new { error = "Recommendation must belong to this match, creator, opportunity and market." });
            if (r.SourceSystem != Source || !Fresh(r, now)) return Conflict(new { error = "Recommendation outside the freshness policy; price again." });
            if (PlanSha256(m.Id, r) != request.PlanEvidenceSha256) return Conflict(new { error = "Plan evidence does not match the current recommendation." });
            if (!await CommercialPlacementOffer.SlotEffectivelyAvailable(db, slot, m.CreatorId, r.ContentItemId, now, ct))
                return Conflict(new { error = "Quoted inventory is unavailable or held." });
            var key = ControlledAiService.Hash(string.Join(":", m.Id.ToString("D"), r.Id.ToString("D"), request.WorkspaceId.ToString("D"), request.PlanEvidenceSha256));
            // The quote amount is the recommended target, never a hand-typed number.
            var result = await quotes.CreateAsync(new CreateQuoteCommand(m.AdvertiserOpportunityId, subject,
                PlanNote(request.PlanEvidenceSha256),
                [new QuoteLineCommand(r.Id, "Creator placement", 1m, r.RangeTarget)], Source, key), ct);
            var q = result.Quote; var v = q.Versions.SingleOrDefault(x => x.Id == result.NewQuoteVersionId);
            if (q.AdvertiserOpportunityId != m.AdvertiserOpportunityId || v is null || v.LineItems.Count != 1 || v.TotalAmount != r.RangeTarget
                || v.CurrencyCode != r.CurrencyCode || v.LineItems.Single().RateRecommendationId != r.Id) return Conflict();
            // A replay never substitutes the author: the same plan by another staff member is refused.
            if (result.IsReplay && (q.RequestedBy != subject || v.CreatedBy != subject)) return Conflict(new { error = "This plan was drafted by another author." });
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
            // One decision per quote version: anything other than the identical decision/reviewer/rationale is refused.
            var existing = await db.QuoteApprovalDecisions.AsNoTracking().Where(x => x.QuoteId == q.Id && x.QuoteVersionId == v.Id)
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
            if (existing is not null && (existing.Decision != request.Decision || existing.ReviewerLabel != subject || existing.Rationale != request.Rationale.Trim()))
                return Conflict(new { error = "A different review was recorded for this quote." });
            if (request.Decision == "APPROVED")
            {
                var now = DateTime.UtcNow;
                var line = v.LineItems.Single(); var rate = line.RateRecommendation;
                var m = rate.BlissMatchId is Guid matchId ? await CurrentApprovedMatch(matchId, ct) : null;
                var market = await db.GeographicMarkets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == rate.GeographicMarketId, ct);
                if (m is null || rate.CreatorId != m.CreatorId || rate.AdvertiserOpportunityId != q.AdvertiserOpportunityId)
                    return Conflict(new { error = "Quoted match is no longer a current approved match." });
                if (market is null || !market.IsActive || market.CountryCode != m.AdvertiserOpportunity.MarketCountryCode)
                    return Conflict(new { error = "Quoted market is no longer active for this opportunity." });
                if (!Fresh(rate, now)) return Conflict(new { error = "Quoted recommendation is outside the freshness policy; re-price before approval." });
                // The digest the author reviewed must still equal the digest of the current recommendation evidence
                // (match, slot, market, currency, target, benchmark date, pricing rule, priced-at), not only amount/currency.
                if (rate.SourceSystem != Source || v.RevisionReason != PlanNote(PlanSha256(m.Id, rate)))
                    return Conflict(new { error = "Reviewed plan evidence no longer matches the current recommendation; re-price and redraft." });
                if (rate.AdInventorySlotId is not Guid slot || !await CommercialPlacementOffer.SlotEffectivelyAvailable(db, slot, m.CreatorId, rate.ContentItemId, now, ct))
                    return Conflict(new { error = "Quoted inventory is unavailable, held, or its hold ledger is unreadable." });
                if (line.Quantity != 1 || line.UnitAmount != rate.RangeTarget || line.LineAmount != rate.RangeTarget || v.TotalAmount != rate.RangeTarget
                    || v.CurrencyCode != rate.CurrencyCode) return Conflict(new { error = "Quoted amount no longer equals the recommendation." });
            }
            var key = ControlledAiService.Hash(q.Id.ToString("D") + ":" + v.Id.ToString("D") + ":" + request.Decision + ":" + request.Rationale.Trim());
            var result = await quotes.DecideApprovalAsync(new DecideQuoteApprovalCommand(q.Id, v.Id, request.Decision, subject, request.Rationale.Trim(),
                ReviewSource, key), ct);
            var decision = await db.QuoteApprovalDecisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == result.ActionId, ct);
            if (decision is null || decision.QuoteId != q.Id || decision.QuoteVersionId != v.Id || decision.Decision != request.Decision
                || result.Quote.Status != request.Decision) return Conflict();
            // A replay is valid only for the identical reviewer and rationale.
            if (decision.ReviewerLabel != subject || decision.Rationale != request.Rationale.Trim()) return Conflict(new { error = "A different review was recorded for this quote." });
            await tx.CommitAsync(ct);
            return Ok(new { quoteId = q.Id, quoteVersionId = v.Id, decisionId = decision.Id, status = decision.Decision, amount = v.TotalAmount,
                currency = v.CurrencyCode, replay = result.IsReplay, inventoryReserved = false, paymentAuthorized = false, offered = false });
        }
        catch (InvalidOperationException e) when (!CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = e.Message }); }
        catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { return Conflict(new { error = "Concurrent request; reload." }); }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }
}
