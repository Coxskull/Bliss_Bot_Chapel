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
    [InlineData(true, true, "ACCEPTED_AWAITING_PAYMENT_ARRANGEMENT")]
    [InlineData(true, false, "ACCEPTED_AWAITING_PAYMENT_ARRANGEMENT")]
    [InlineData(false, true, "OFFERED")]
    [InlineData(false, false, "NO_LONGER_AVAILABLE")]
    public void Order_state_is_derived_from_acceptance_and_current_basis(bool accepted, bool current, string state) =>
        Assert.Equal(state, CommercialPlacementOffer.State(accepted, current));

    [Fact]
    public void Gate_allows_exact_staff_and_customer_routes_only()
    {
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offer")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offer"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/offer"), staffCreativePreparationEnabled: true));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/offers"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offers"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/offers")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/advertisers/my-placement-offers")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/advertisers/my-placement-offers")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/advertiser-placement-offers.js")));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/advertisers/my-placement-offers/accept")));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("DELETE", new PathString("/api/advertisers/my-placement-offers")));
    }
}
