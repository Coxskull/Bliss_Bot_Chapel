using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.Entities;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

public sealed class CommercialReconsiderationTests
{
    private static readonly RuleVersion Rule = new()
    {
        Id = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), Version = "v-test", IsActive = true,
        DocumentJson = """{"minAudienceSize":1000,"requireOpportunityMarketCountry":true,"requireLanguageOverlap":true,"prohibitedCategories":["tobacco"]}"""
    };
    private static AdvertiserOpportunity Opp(int n, string country = "PH", string? language = "en", string? category = null) =>
        new() { Id = Guid.Parse($"00000000-0000-4000-8000-0000000000{n:00}"), Name = "o" + n, Status = "ACTIVE", MarketCountryCode = country, Language = language, Category = category };
    private static Creator Creator(int n, string? country = "PH", string? language = "en", int? audience = 5000) =>
        new() { Id = Guid.Parse($"10000000-0000-4000-8000-0000000000{n:00}"), Name = "c" + n, CountryCode = country, PrimaryLanguage = language, AudienceSize = audience };

    [Fact]
    public void Retained_demand_is_reconsidered_with_the_active_rule_without_inventing_unknowns()
    {
        var demand = new[] { Opp(1), Opp(2, country: "CO", language: "es"), Opp(3, category: "tobacco") };
        var supply = new[] { Creator(1), Creator(2, audience: null), Creator(3, country: "CO", language: "es") };
        var existing = new HashSet<(Guid, Guid)> { (demand[0].Id, supply[0].Id) };
        var r = CommercialReconsideration.Reconsider(demand, supply, existing, Rule);

        Assert.Equal(CommercialReconsideration.Schema, r.Schema);
        Assert.Equal((3, 3, 8, 1), (r.DemandConsidered, r.SupplyConsidered, r.PairsEvaluated, r.AlreadyPaired));
        Assert.False(r.MatchFormed); Assert.False(r.ContactAuthorized); Assert.False(r.QuoteAuthorized);
        // Already-paired PH/PH is skipped; prohibited category never appears.
        Assert.DoesNotContain(r.Candidates, c => c.OpportunityId == demand[0].Id && c.CreatorId == supply[0].Id);
        Assert.DoesNotContain(r.Candidates, c => c.OpportunityId == demand[2].Id);
        // CO/es demand with the CO/es creator is a newly qualifying APPROVED pair and ranks first.
        Assert.Equal((demand[1].Id, supply[2].Id, "APPROVED"), (r.Candidates[0].OpportunityId, r.Candidates[0].CreatorId, r.Candidates[0].MatchStatus));
        // Unknown audience stays REVIEW_REQUIRED with a reason; it is never scored as a pass.
        var unknown = r.Candidates.Single(c => c.OpportunityId == demand[0].Id && c.CreatorId == supply[1].Id);
        Assert.Equal("REVIEW_REQUIRED", unknown.MatchStatus);
        Assert.NotEmpty(unknown.ReviewReasons);
        Assert.All(r.Candidates, c => { Assert.Equal(Rule.Id, c.RuleVersionId); Assert.Matches("^[0-9a-f]{64}$", c.EvidenceSha256); });
        Assert.Equal(r.Candidates.Count, r.Candidates.Select(c => c.EvidenceSha256).Distinct().Count());
        // Deterministic: same inputs, same answer.
        Assert.Equal(r.Candidates.Select(c => c.EvidenceSha256), CommercialReconsideration.Reconsider(demand, supply, existing, Rule).Candidates.Select(c => c.EvidenceSha256));
    }

    [Fact]
    public void Bounds_and_missing_rule_documents_fail_closed()
    {
        Assert.Throws<InvalidOperationException>(() => CommercialReconsideration.Reconsider(
            Enumerable.Range(1, CommercialReconsideration.MaxDemand + 1).Select(i => Opp(i % 99)).ToArray(), [], new HashSet<(Guid, Guid)>(), Rule));
        Assert.Throws<InvalidOperationException>(() => CommercialReconsideration.Reconsider([], [], new HashSet<(Guid, Guid)>(), new RuleVersion { DocumentJson = null }));
        var empty = CommercialReconsideration.Reconsider([], [], new HashSet<(Guid, Guid)>(), Rule);
        Assert.Empty(empty.Candidates);
    }

    [Fact]
    public void Reconsideration_route_is_exact_staff_get_only() => ExactStaffGet("/api/internal/commercial-opportunities/reconsideration");

    [Fact]
    public void Offer_provenance_route_is_exact_staff_post_only()
    {
        const string path = "/api/internal/creative-preparation/starter-offer-provenance";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        var b = new StarterOfferProvenance.Binding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        WeddingPlannerAuditEvent Row(string outcome, string basis, Guid? workspace = null) => new()
        {
            Id = StarterOfferProvenance.Id(b.OfferId), AdvertiserId = b.AdvertiserId, WorkspaceId = workspace ?? b.WorkspaceId,
            Action = StarterOfferProvenance.Action, ActorType = "OPERATOR", ActorLabel = "op", Outcome = outcome,
            Detail = StarterOfferProvenance.Detail(b, basis, new string('a', 64))
        };
        Assert.Equal(StarterOfferProvenance.Live, StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Live, StarterOfferProvenance.CustomerBasis)));
        Assert.Equal(StarterOfferProvenance.Test, StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Test, StarterOfferProvenance.OwnerBasis)));
        Assert.Equal(StarterOfferProvenance.Test, StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Test, StarterOfferProvenance.TestSubjectBasis)));
        // Wrong basis for the outcome, other workspace, or another offer never reads as attested.
        Assert.Null(StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Live, StarterOfferProvenance.OwnerBasis)));
        Assert.Null(StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Test, StarterOfferProvenance.CustomerBasis)));
        Assert.Null(StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Live, StarterOfferProvenance.CustomerBasis, Guid.NewGuid())));
        Assert.Null(StarterOfferProvenance.Read(b with { OfferId = Guid.NewGuid() }, Row(StarterOfferProvenance.Live, StarterOfferProvenance.CustomerBasis)));
        Assert.Null(StarterOfferProvenance.Read(b with { CampaignId = Guid.NewGuid() }, Row(StarterOfferProvenance.Live, StarterOfferProvenance.CustomerBasis)));
    }

    [Fact]
    public void Order_ledger_route_is_exact_staff_get_only() => ExactStaffGet("/api/internal/commercial-opportunities/orders");

    private static void ExactStaffGet(string path)
    {
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path + "/x"), staffCreativePreparationEnabled: true));
    }
}
