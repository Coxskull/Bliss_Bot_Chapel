using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

public sealed class CommercialPlacementOfferTests
{
    private static CommercialProposalDraft.Draft Draft(string model = "SPONSORED_PARTNERSHIP", decimal? pct = null) =>
        new(model, new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "PH", "en", "USD", 149m, pct, pct is null ? null : new string('b', 64)),
            "One mid-roll placement in Manila", new string('a', 64));

    [Fact]
    public void Terms_are_canonical_bounded_and_carry_no_creator_or_evidence_identity()
    {
        var draft = Draft(); var detail = CommercialProposalDraft.Canonical(draft)!; var proposal = CommercialProposalDraft.Id(detail);
        var terms = CommercialPlacementOffer.For(proposal, detail, draft);
        var canonical = CommercialPlacementOffer.Canonical(terms);
        Assert.NotNull(canonical);
        Assert.Equal(terms, CommercialPlacementOffer.Parse(canonical));
        Assert.Null(CommercialPlacementOffer.Parse(canonical + " "));
        Assert.DoesNotContain(draft.Basis.CreatorId.ToString(), canonical, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(draft.EvidenceSha256, canonical, StringComparison.Ordinal);
        Assert.Contains("NOT_COLLECTED_BY_THIS_OFFER", canonical, StringComparison.Ordinal);
        Assert.Null(CommercialPlacementOffer.Canonical(terms with { Payment = "COLLECTED" }));
        Assert.Null(CommercialPlacementOffer.Canonical(terms with { Inventory = "RESERVED" }));
        Assert.Null(CommercialPlacementOffer.Canonical(terms with { AffiliatePercentage = 5m }));
        Assert.Null(CommercialPlacementOffer.Canonical(terms with { FixedAdvertisingFee = 0 }));
        Assert.Null(CommercialPlacementOffer.Canonical(terms with { Placements = 2 }));
        var hybrid = Draft("HYBRID_PARTNERSHIP", 8m); var hybridDetail = CommercialProposalDraft.Canonical(hybrid)!;
        Assert.NotNull(CommercialPlacementOffer.Canonical(CommercialPlacementOffer.For(CommercialProposalDraft.Id(hybridDetail), hybridDetail, hybrid)));
        Assert.Equal(CommercialPlacementOffer.OfferId(proposal), CommercialPlacementOffer.OfferId(proposal));
        Assert.NotEqual(CommercialPlacementOffer.OfferId(proposal), CommercialPlacementOffer.AcceptanceId(CommercialPlacementOffer.OfferId(proposal)));
    }

    [Theory]
    [InlineData(true, true, true, "ACCEPTED_HELD")]
    [InlineData(true, false, true, "ACCEPTED_HELD")]
    [InlineData(true, true, false, "ACCEPTED_UNRESERVED")]
    [InlineData(true, false, false, "ACCEPTED_UNRESERVED")]
    [InlineData(false, true, false, "OFFERED")]
    [InlineData(false, false, false, "NO_LONGER_AVAILABLE")]
    public void Order_state_is_derived_from_acceptance_hold_and_current_basis(bool accepted, bool current, bool held, string state) =>
        Assert.Equal(state, CommercialPlacementOffer.State(accepted, current, held));

    [Fact]
    public void Hold_records_are_deterministic_and_strict()
    {
        var slot = Guid.NewGuid(); var offer = Guid.NewGuid(); var now = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(CommercialPlacementOffer.HoldId(slot, 0), CommercialPlacementOffer.HoldId(slot, 0));
        Assert.NotEqual(CommercialPlacementOffer.HoldId(slot, 0), CommercialPlacementOffer.HoldId(slot, 1));
        var hold = new CommercialPlacementOffer.Hold(CommercialPlacementOffer.HoldSchema, offer, slot, 0, now, now + CommercialPlacementOffer.HoldDuration);
        Bliss.Domain.Entities.WeddingPlannerAuditEvent Row(CommercialPlacementOffer.Hold h, Guid? id = null, string? request = null) => new()
        {
            Id = id ?? CommercialPlacementOffer.HoldId(h.SlotId, h.Generation), Action = CommercialPlacementOffer.HoldAction, Outcome = "HELD",
            RequestId = request ?? h.SlotId.ToString("N"), Detail = CommercialPlacementOffer.HoldDetail(h)
        };
        Assert.Equal(hold, CommercialPlacementOffer.ParseHold(Row(hold)));
        Assert.Null(CommercialPlacementOffer.ParseHold(Row(hold, id: CommercialPlacementOffer.HoldId(slot, 1))));
        Assert.Null(CommercialPlacementOffer.ParseHold(Row(hold, request: Guid.NewGuid().ToString("N"))));
        Assert.Null(CommercialPlacementOffer.ParseHold(Row(hold with { ExpiresAtUtc = now })));
        Assert.Null(CommercialPlacementOffer.ParseHold(Row(hold with { Schema = "x" })));
        var row = Row(hold); row.Detail += " ";
        Assert.Null(CommercialPlacementOffer.ParseHold(row));
    }

    [Fact]
    public void Gate_allows_exact_staff_and_customer_routes_only()
    {
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offer")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offer"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/offer"), staffCreativePreparationEnabled: true));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/offers"), staffCreativePreparationEnabled: true));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offer/hold"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offer/hold")));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/offer/hold"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offers"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/offers")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/advertisers/my-placement-offers")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/advertisers/my-placement-offers")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/advertiser-placement-offers.js")));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/advertisers/my-placement-offers/accept")));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("DELETE", new PathString("/api/advertisers/my-placement-offers")));
    }

    [Fact]
    public void Placement_quote_desk_gate_is_exact_staff_post_only()
    {
        foreach (var path in new[] { "/api/internal/commercial-placement-quote", "/api/internal/commercial-placement-quote/rate", "/api/internal/commercial-placement-quote/review" })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        }
    }
}
