using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;
namespace Bliss.Tests.Api;
public sealed class StarterCheckoutInstructionsTests
{
    [Fact]
    public void Exact_offer_reference_is_added_to_existing_link()
    {
        var id=Guid.NewGuid();var url=new Uri(StaffCreativePreparationController.CheckoutInstructions(id));
        Assert.Equal("https",url.Scheme);Assert.Equal("buy.stripe.com",url.Host);
        Assert.Equal("?client_reference_id="+id.ToString("D"),url.Query);
    }
    [Fact]
    public void Checkout_instructions_are_exact_staff_post_only()
    {
        const string route="/api/internal/creative-preparation/starter-checkout";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(route)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(route),staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",new PathString(route),staffCreativePreparationEnabled:true));
    }
    [Fact]
    public void Accepting_customer_sees_the_order_bound_link_only_until_a_signed_notification_exists()
    {
        var offer=Guid.NewGuid();
        var (url,received)=AdvertiserCampaignDraftsController.CustomerPayment("PAYMENT_INSTRUCTIONS_RECORDED",true,true,false,offer);
        Assert.Equal(StaffCreativePreparationController.CheckoutInstructions(offer),url);
        Assert.False(received);
        // Once Stripe's signed notification is stored: no link, "received, do not pay again".
        Assert.Equal((null,true),AdvertiserCampaignDraftsController.CustomerPayment("PAYMENT_INSTRUCTIONS_RECORDED",true,true,true,offer));
        // Never before instructions are issued, after reconciliation, for another member, or without an order.
        foreach(var milestone in new[]{"AWAITING_ACCEPTANCE","AWAITING_PAYMENT_INSTRUCTIONS","RECONCILIATION_RECORDED","REVIEW_REQUIRED",""})
            Assert.Equal((null,false),AdvertiserCampaignDraftsController.CustomerPayment(milestone,true,true,false,offer));
        Assert.Equal((null,false),AdvertiserCampaignDraftsController.CustomerPayment("PAYMENT_INSTRUCTIONS_RECORDED",false,true,false,offer));
        Assert.Equal((null,false),AdvertiserCampaignDraftsController.CustomerPayment("PAYMENT_INSTRUCTIONS_RECORDED",true,true,false,Guid.Empty));
        // Unconfigured restricted readback: no link, but a received notification stays visible.
        Assert.Equal((null,false),AdvertiserCampaignDraftsController.CustomerPayment("PAYMENT_INSTRUCTIONS_RECORDED",true,false,false,offer));
        Assert.Equal((null,true),AdvertiserCampaignDraftsController.CustomerPayment("PAYMENT_INSTRUCTIONS_RECORDED",true,false,true,offer));
        var source=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"..","..","..","..","Bliss.Api","Controllers","AdvertiserCampaignDraftsController.cs"));
        Assert.Contains("auth.StarterCheckoutInstructionsRequested&&auth.StarterPaymentReconciliationRequested",source);
        Assert.Contains("acceptance?.ActorLabel==subject",source);
    }
}
