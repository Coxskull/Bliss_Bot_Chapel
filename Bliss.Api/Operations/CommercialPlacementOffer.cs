using System.Text.Json;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Matched campaign placement: a held sponsored/hybrid proposal draft becomes an advertiser-facing offer, and the
// advertiser's own exact acceptance becomes the order state. Both are append-only WeddingPlannerAuditEvents with
// stable ids. Nothing here creates a payment link, collects or authorizes payment, reserves inventory, contacts a
// creator or delivers anything; acceptance is recorded only while the draft's whole basis is still current.
public static class CommercialPlacementOffer
{
    public const string OfferAction = "COMMERCIAL_PLACEMENT_OFFER";
    public const string AcceptAction = "COMMERCIAL_PLACEMENT_ACCEPTED";
    public const string Schema = "alpha.commercial-placement-offer/v1";
    public const string EnabledKey = "Runtime:CommercialPlacementOffers:Enabled";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Advertiser-visible terms: no creator identity, internal evidence hashes or reviewer labels.
    public sealed record Terms(string Schema, Guid ProposalId, string ProposalSha256, string Model, string Scope, string Market,
        string Language, string Currency, decimal FixedAdvertisingFee, decimal? AffiliatePercentage, int Placements,
        string Payment, string Inventory);

    public static bool Enabled(Microsoft.Extensions.Configuration.IConfiguration config) => config.GetValue<bool>(EnabledKey);
    public static Guid OfferId(Guid proposalId) => StarterArtworkDelivery.StableId(OfferAction, proposalId.ToString("N"));
    public static Guid AcceptanceId(Guid offerId) => StarterArtworkDelivery.StableId(AcceptAction, offerId.ToString("N"));

    public static Terms For(Guid proposalId, string proposalDetail, CommercialProposalDraft.Draft draft) =>
        new(Schema, proposalId, ControlledAiService.Hash(proposalDetail), draft.Model, draft.Scope, draft.Basis.Market, draft.Basis.Language,
            draft.Basis.Currency, draft.Basis.FixedAdvertisingFee, draft.Basis.AffiliatePercentage, 1,
            "NOT_COLLECTED_BY_THIS_OFFER", "NOT_RESERVED");

    public static string? Canonical(Terms? t)
    {
        if (t is null || t.Schema != Schema || t.ProposalId == Guid.Empty || !CreatorCompensationProposal.ValidDocumentHash(t.ProposalSha256)
            || t.Model is not ("SPONSORED_PARTNERSHIP" or "HYBRID_PARTNERSHIP") || t.Scope is not { Length: > 0 and <= 500 }
            || string.IsNullOrWhiteSpace(t.Scope) || t.Scope.Any(char.IsControl)
            || t.Market is not { Length: 2 } || t.Market.Any(c => c is < 'A' or > 'Z')
            || t.Currency is not { Length: 3 } || t.Currency.Any(c => c is < 'A' or > 'Z')
            || string.IsNullOrWhiteSpace(t.Language) || t.Language.Length > 64 || t.FixedAdvertisingFee <= 0 || t.Placements != 1
            || t.Payment != "NOT_COLLECTED_BY_THIS_OFFER" || t.Inventory != "NOT_RESERVED") return null;
        if (t.Model == "HYBRID_PARTNERSHIP" ? t.AffiliatePercentage is not (> 0 and <= 100) : t.AffiliatePercentage.HasValue) return null;
        var detail = JsonSerializer.Serialize(t, Json);
        return detail.Length <= 2000 ? detail : null;
    }

    public static Terms? Parse(string? detail)
    {
        if (detail is not { Length: > 0 and <= 2000 }) return null;
        try { var t = JsonSerializer.Deserialize<Terms>(detail, Json); return Canonical(t) == detail ? t : null; }
        catch (JsonException) { return null; }
    }

    public static bool IsOffer(WeddingPlannerAuditEvent row, string detail) =>
        row.Action == OfferAction && row.ActorType == "OPERATOR" && row.Outcome == "OFFERED"
        && !string.IsNullOrWhiteSpace(row.ActorLabel) && row.WorkspaceId is not null && row.Detail == detail;

    // The proposal draft is still the current approved basis: verified active match whose newest evaluation and
    // review are the recorded ones, the recorded quote version is current and its newest approval is the recorded
    // one, and the quoted slot is still available and owned by the matched creator. Same rules as the draft POST.
    public static async Task<bool> BasisCurrent(BlissDbContext db, Guid advertiserId, CommercialProposalDraft.Draft draft, CancellationToken ct)
    {
        var b = draft.Basis;
        var match = await db.BlissMatches.AsNoTracking().Where(m => m.Id == b.MatchId && m.CreatorId == b.CreatorId
                && m.AdvertiserOpportunityId == b.OpportunityId && m.Status == "APPROVED" && m.RuleVersion.IsActive
                && m.Creator.AuthorityStatus == "VERIFIED" && m.AdvertiserOpportunity.AuthorityStatus == "VERIFIED"
                && m.AdvertiserOpportunity.Status == "ACTIVE" && m.AdvertiserOpportunity.AdvertiserProgram.Status == "ACTIVE"
                && m.AdvertiserOpportunity.AdvertiserProgram.AdvertiserId == advertiserId)
            .Select(m => new { m.RuleVersionId, m.AdvertiserOpportunity.MarketCountryCode }).SingleOrDefaultAsync(ct);
        if (match is null || match.MarketCountryCode != b.Market) return false;
        var evaluation = await db.MatchEvaluationRuns.AsNoTracking().Where(x => x.BlissMatchId == b.MatchId)
            .OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        var review = await db.MatchReviewDecisions.AsNoTracking().Where(x => x.BlissMatchId == b.MatchId)
            .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        if (evaluation is null || evaluation.Id != b.EvaluationId || evaluation.Status != "COMPLETED" || evaluation.CompletedAt is null
            || evaluation.RuleVersionId != match.RuleVersionId || evaluation.CreatorId != b.CreatorId
            || review is null || review.Id != b.ReviewId || review.Status != "COMPLETED" || review.CreatorId != b.CreatorId
            || review.MatchEvaluationRunId != evaluation.Id || review.Decision != "APPROVE" || review.ResultingMatchStatus != "APPROVED"
            || review.CompletedAt < evaluation.CompletedAt) return false;
        var quote = await db.Quotes.AsNoTracking().Where(q => q.Id == b.QuoteId && q.AdvertiserOpportunityId == b.OpportunityId && q.Status == "APPROVED")
            .Select(q => new { q.CurrentVersionNumber, q.CurrencyCode }).SingleOrDefaultAsync(ct);
        var version = quote is null ? null : await db.QuoteVersions.AsNoTracking()
            .Where(v => v.Id == b.QuoteVersionId && v.QuoteId == b.QuoteId && v.VersionNumber == quote.CurrentVersionNumber)
            .Select(v => new { v.TotalAmount, v.CurrencyCode, Lines = v.LineItems.Count }).SingleOrDefaultAsync(ct);
        var approval = await db.QuoteApprovalDecisions.AsNoTracking().Where(x => x.QuoteId == b.QuoteId)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        if (quote is null || version is null || version.Lines != 1 || version.TotalAmount != b.FixedAdvertisingFee
            || version.CurrencyCode != b.Currency || quote.CurrencyCode != b.Currency
            || approval is null || approval.Id != b.QuoteApprovalId || approval.QuoteVersionId != b.QuoteVersionId || approval.Decision != "APPROVED") return false;
        var line = await db.QuoteLineItems.AsNoTracking().Where(l => l.Id == b.QuoteLineId && l.QuoteVersionId == b.QuoteVersionId)
            .Select(l => new { l.Quantity, l.UnitAmount, l.LineAmount, l.CurrencyCode, l.RateRecommendation.CreatorId, l.RateRecommendation.BlissMatchId,
                l.RateRecommendation.AdInventorySlotId, l.RateRecommendation.ContentItemId, RateCurrency = l.RateRecommendation.CurrencyCode })
            .SingleOrDefaultAsync(ct);
        if (line is null || line.Quantity != 1 || line.LineAmount != b.FixedAdvertisingFee || line.UnitAmount != line.LineAmount
            || line.CurrencyCode != b.Currency || line.RateCurrency != b.Currency || line.CreatorId != b.CreatorId
            || line.BlissMatchId != b.MatchId || line.AdInventorySlotId != b.InventorySlotId) return false;
        if (!await db.AdInventorySlots.AsNoTracking().AnyAsync(x => x.Id == b.InventorySlotId && x.IsAvailable
            && x.ContentItem.CreatorId == b.CreatorId && (!line.ContentItemId.HasValue || x.ContentItemId == line.ContentItemId), ct)) return false;
        return await db.WeddingPlannerWorkspaces.AsNoTracking().AnyAsync(x => x.Id == b.WorkspaceId && x.AdvertiserId == advertiserId
            && x.IsPrimary && x.Status == "ACTIVE", ct);
    }

    // Order state derived only from the two append-only records plus the current basis check.
    public static string State(bool accepted, bool basisCurrent) =>
        accepted ? "ACCEPTED_AWAITING_PAYMENT_ARRANGEMENT" : basisCurrent ? "OFFERED" : "NO_LONGER_AVAILABLE";
}
