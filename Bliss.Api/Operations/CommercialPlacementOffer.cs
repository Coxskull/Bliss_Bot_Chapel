using System.Text.Json;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Matched campaign placement: a held sponsored/hybrid proposal draft becomes an advertiser-facing offer, and the
// advertiser's own exact acceptance becomes the order state. Both are append-only WeddingPlannerAuditEvents with
// stable ids. Nothing here creates a payment link, collects or authorizes payment, mutates inventory, contacts a
// creator or delivers anything; acceptance is recorded only while the draft's whole basis is still current.
public static class CommercialPlacementOffer
{
    public const string OfferAction = "COMMERCIAL_PLACEMENT_OFFER";
    public const string AcceptAction = "COMMERCIAL_PLACEMENT_ACCEPTED";
    public const string Schema = "alpha.commercial-placement-offer/v1";
    public const string EnabledKey = "Runtime:CommercialPlacementOffers:Enabled";
    public const string HoldAction = "COMMERCIAL_PLACEMENT_HOLD";
    public const string HoldSchema = "alpha.commercial-placement-hold/v1";
    // A hold is a ledger record, not an inventory mutation: AdInventorySlot.IsAvailable is never changed here.
    public static readonly TimeSpan HoldDuration = TimeSpan.FromHours(72);
    public const int MaxHoldGenerations = 50;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Advertiser-visible terms: no creator identity, internal evidence hashes or reviewer labels.
    public sealed record Terms(string Schema, Guid ProposalId, string ProposalSha256, string Model, string Scope, string Market,
        string Language, string Currency, decimal FixedAdvertisingFee, decimal? AffiliatePercentage, int Placements,
        string Payment, string Inventory);

    // Serializable contention (40001), a unique-key race (23505) or a write conflict, possibly wrapped by EF's
    // transient-failure retry wrapper: the loser of a concurrent offer/accept/hold gets 409 and nothing is written.
    public static bool Contention(Exception e)
    {
        for (var x = (Exception?)e; x is not null; x = x.InnerException)
            if (x is Npgsql.PostgresException { SqlState: "40001" or "23505" or "40P01" } || x is Microsoft.EntityFrameworkCore.DbUpdateException) return true;
        return false;
    }

    public static bool Enabled(Microsoft.Extensions.Configuration.IConfiguration config) => config.GetValue<bool>(EnabledKey);
    public static Guid OfferId(Guid proposalId) => StarterArtworkDelivery.StableId(OfferAction, proposalId.ToString("N"));
    public static Guid AcceptanceId(Guid offerId) => StarterArtworkDelivery.StableId(AcceptAction, offerId.ToString("N"));
    // One id per (slot, generation): two concurrent holds on the same slot collide on the primary key, so exactly
    // one wins deterministically; the other transaction fails and nothing is held twice.
    public static Guid HoldId(Guid slotId, int generation) => StarterArtworkDelivery.StableId(HoldAction, slotId.ToString("N") + ":" + generation);

    public sealed record Hold(string Schema, Guid OfferId, Guid SlotId, int Generation, DateTime HeldAtUtc, DateTime ExpiresAtUtc);
    public static string HoldDetail(Hold h) => JsonSerializer.Serialize(h, Json);
    public static Hold? ParseHold(WeddingPlannerAuditEvent row)
    {
        if (row.Action != HoldAction || row.Outcome != "HELD" || row.Detail is not { Length: > 0 and <= 1000 }) return null;
        try
        {
            var h = JsonSerializer.Deserialize<Hold>(row.Detail, Json);
            return h is not null && h.Schema == HoldSchema && h.OfferId != Guid.Empty && h.SlotId != Guid.Empty
                && h.Generation is >= 0 and < MaxHoldGenerations && row.Id == HoldId(h.SlotId, h.Generation)
                && row.RequestId == h.SlotId.ToString("N") && h.ExpiresAtUtc > h.HeldAtUtc && HoldDetail(h) == row.Detail ? h : null;
        }
        catch (JsonException) { return null; }
    }

    // Slot hold ledger: generations so far and the newest hold if still active at `now`.
    public static async Task<(int Generations, Hold? Active)> SlotHold(BlissDbContext db, Guid slotId, DateTime now, CancellationToken ct)
    {
        var key = slotId.ToString("N");
        var rows = await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.Action == HoldAction && x.RequestId == key)
            .Take(MaxHoldGenerations + 1).ToListAsync(ct);
        var holds = rows.Select(ParseHold).ToArray();
        // Any unreadable hold record, a generation gap or duplicate, or more records than the cap makes the slot's
        // state unknown: treat it as held (fail closed). Valid ledgers are exactly generations 0..n-1.
        if (rows.Count > MaxHoldGenerations || holds.Any(h => h is null || h.SlotId != slotId)
            || !holds.Select(h => h!.Generation).OrderBy(g => g).SequenceEqual(Enumerable.Range(0, holds.Length)))
            return (rows.Count, Unknown(slotId, now));
        var newest = holds.OrderByDescending(h => h!.Generation).FirstOrDefault();
        return (rows.Count, newest is not null && newest.ExpiresAtUtc > now ? newest : null);
    }

    public static Hold Unknown(Guid slotId, DateTime now) => new(HoldSchema, Guid.Empty, slotId, -1, now, DateTime.MaxValue);
    // Effective availability shared by pricing, quoting, approval, offers and acceptance: the slot's own flag plus
    // the hold ledger. A slot actively held for another offer, or with an unknown ledger, is not available.
    public static async Task<bool> SlotEffectivelyAvailable(BlissDbContext db, Guid slotId, Guid creatorId, Guid? contentItemId, DateTime now,
        CancellationToken ct, Guid? forOffer = null)
    {
        if (!await db.AdInventorySlots.AsNoTracking().AnyAsync(x => x.Id == slotId && x.IsAvailable && x.ContentItem.CreatorId == creatorId
                && (!contentItemId.HasValue || x.ContentItemId == contentItemId), ct)) return false;
        var (_, active) = await SlotHold(db, slotId, now, ct);
        return active is null || (forOffer.HasValue && active.OfferId == forOffer.Value);
    }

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
    public static async Task<bool> BasisCurrent(BlissDbContext db, Guid advertiserId, CommercialProposalDraft.Draft draft, CancellationToken ct,
        Guid? offerId = null, DateTime? now = null)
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
        // A slot actively held for a different offer is not available to this one.
        var (_, active) = await SlotHold(db, b.InventorySlotId, now ?? DateTime.UtcNow, ct);
        if (active is not null && active.OfferId != offerId) return false;
        return await db.WeddingPlannerWorkspaces.AsNoTracking().AnyAsync(x => x.Id == b.WorkspaceId && x.AdvertiserId == advertiserId
            && x.IsPrimary && x.Status == "ACTIVE", ct);
    }

    // Order state derived only from the append-only records plus the current basis check. Accepted-but-unreserved
    // is explicit: acceptance alone never claims the slot; only an active hold for this offer does.
    public static string State(bool accepted, bool basisCurrent, bool heldForThisOffer = false) =>
        accepted ? (heldForThisOffer ? "ACCEPTED_HELD" : "ACCEPTED_UNRESERVED") : basisCurrent ? "OFFERED" : "NO_LONGER_AVAILABLE";

    // Places the next-generation hold for an accepted offer inside the caller's serializable transaction.
    // Returns the hold, or null when the slot is already actively held (by anyone) or the generation cap is reached.
    public static async Task<Hold?> PlaceHold(BlissDbContext db, WeddingPlannerAuditEvent offer, Guid slotId, string actor, DateTime now, CancellationToken ct)
    {
        var (generations, active) = await SlotHold(db, slotId, now, ct);
        if (active is not null || generations >= MaxHoldGenerations) return null;
        var hold = new Hold(HoldSchema, offer.Id, slotId, generations, now, now + HoldDuration);
        db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = HoldId(slotId, generations), AdvertiserId = offer.AdvertiserId,
            WorkspaceId = offer.WorkspaceId, Action = HoldAction, ActorType = "SYSTEM", ActorLabel = actor, Outcome = "HELD",
            RequestId = slotId.ToString("N"), Detail = HoldDetail(hold), OccurredAt = now });
        return hold;
    }
}
