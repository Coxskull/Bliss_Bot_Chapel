using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;
namespace Bliss.Tests.Api;
public sealed class StarterServiceOfferTests
{
    [Fact]
    public void Offer_is_campaign_bound_and_fixed_price()
    {
        var id=Guid.NewGuid();var sha=new string('a',64);
        var terms=new StarterServiceOffer.Terms(id,sha,"Scope","Terms",14900,"usd");
        Assert.Equal(terms,StarterServiceOffer.Parse(StarterServiceOffer.Serialize(terms)));
        Assert.Null(StarterServiceOffer.Parse(StarterServiceOffer.Serialize(terms with {AmountCents=1})));
        Assert.NotEqual(StarterServiceOffer.OfferId(id,sha),StarterServiceOffer.OfferId(id,new string('b',64)));
    }
    [Fact]
    public void Current_package_scope_is_versioned_and_does_not_assert_completion()
    {
        var terms = new StarterServiceOffer.Terms(Guid.NewGuid(), new string('a',64),
            StarterServiceOffer.CurrentScope,"Terms",14900,"usd",StarterServiceOffer.CurrentPackageVersion);
        Assert.Equal(terms,StarterServiceOffer.Parse(StarterServiceOffer.Serialize(terms)));
        var pack=Assert.IsType<StarterServiceOffer.PackageReadback>(StarterServiceOffer.Package(terms));
        Assert.Equal(6,pack.Outputs.Length);
        Assert.Equal(6,pack.Outputs.Select(x=>x.Id).Distinct().Count());
        Assert.Equal(1,pack.IncludedRevisionRounds);
        Assert.Equal(1,pack.Languages);
        Assert.Equal("FULL_PACKAGE_COMPLETION_NOT_TRACKED",pack.CompletionStatus);
        Assert.Null(StarterServiceOffer.Parse(StarterServiceOffer.Serialize(terms with {Scope="Different scope"})));
        Assert.Null(StarterServiceOffer.Parse(StarterServiceOffer.Serialize(terms with {PackageVersion="unknown"})));
        var legacy=terms with {PackageVersion=null};
        Assert.DoesNotContain("packageVersion",StarterServiceOffer.Serialize(legacy));
        Assert.Equal(legacy,StarterServiceOffer.Parse(StarterServiceOffer.Serialize(legacy)));
        Assert.Null(StarterServiceOffer.Package(legacy));
    }
    [Fact]
    public void Staff_offer_is_exact_post_only()
    {
        const string path="/api/internal/creative-preparation/starter-offer";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(path),staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",new PathString(path),staffCreativePreparationEnabled:true));
    }
    [Fact]
    public void Order_progress_requires_exact_tenant_offer_and_campaign_evidence()
    {
        var accepted = new StarterServiceOffer.Accepted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var campaign = Guid.NewGuid();
        var action = Bliss.Api.Controllers.StaffCreativePreparationController.StarterCheckoutIssued;
        var instructions = new Bliss.Domain.Entities.WeddingPlannerAuditEvent
        {
            Id = StarterArtworkDelivery.StableId(action, accepted.VersionId.ToString("N")),
            AdvertiserId = accepted.AdvertiserId, WorkspaceId = accepted.WorkspaceId,
            ActorType = "OPERATOR", Action = action, Outcome = "ISSUED",
            Detail = $"{accepted.VersionId:N}:{campaign:N}:{StarterStripeReceipt.PaymentLinkId}"
        };
        var digest = new string('a',64);
        var reconciliation = new Bliss.Domain.Entities.WeddingPlannerAuditEvent
        {
            Id = new Guid(Convert.FromHexString(digest[..32])),
            AdvertiserId = accepted.AdvertiserId, WorkspaceId = accepted.WorkspaceId,
            ActorType = "OPERATOR", Action = Bliss.Api.Controllers.AdvertiserOperatorReviewController.StarterReconciliationAction,
            Outcome = "RECONCILED", RequestId = "evt_fixture",
            Detail = $"quote:{accepted.VersionId:N}:{campaign:N}:{digest}"
        };
        Assert.Equal("AWAITING_PAYMENT_INSTRUCTIONS", StarterServiceOffer.RecordedProgress(accepted,campaign,null,[]));
        Assert.Equal("PAYMENT_INSTRUCTIONS_RECORDED", StarterServiceOffer.RecordedProgress(accepted,campaign,instructions,[]));
        Assert.False(StarterServiceOffer.CanRecoverInstructions(accepted,campaign,instructions));
        instructions.ActorLabel="staff";
        Assert.True(StarterServiceOffer.CanRecoverInstructions(accepted,campaign,instructions));
        Assert.False(StarterServiceOffer.CanRecoverInstructions(accepted,Guid.NewGuid(),instructions));
        var originalDetail=instructions.Detail;
        instructions.Detail=originalDetail+":changed";
        Assert.False(StarterServiceOffer.CanRecoverInstructions(accepted,campaign,instructions));
        instructions.Detail=originalDetail;
        Assert.Equal("RECONCILIATION_RECORDED", StarterServiceOffer.RecordedProgress(accepted,campaign,instructions,[reconciliation]));
        Assert.Equal("REVIEW_REQUIRED", StarterServiceOffer.RecordedProgress(accepted,Guid.NewGuid(),instructions,[]));
        Assert.Equal("REVIEW_REQUIRED", StarterServiceOffer.RecordedProgress(accepted,campaign,instructions,[reconciliation,reconciliation]));
        reconciliation.AdvertiserId = Guid.NewGuid();
        Assert.Equal("REVIEW_REQUIRED", StarterServiceOffer.RecordedProgress(accepted,campaign,instructions,[reconciliation]));
        instructions.WorkspaceId = Guid.NewGuid();
        Assert.Equal("REVIEW_REQUIRED", StarterServiceOffer.RecordedProgress(accepted,campaign,instructions,[]));
    }
}