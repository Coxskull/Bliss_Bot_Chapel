using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class StarterDeliveryRevalidationTests
{
    private static readonly StarterPackageEvidence.Output[] Outputs=
        [new("static_or_carousel_creative_1",new string('a',64)),new("short_vertical_or_social_video",new string('b',64))];
    private static StarterPackageEvidence.Readback Package(Guid id,string manifest,StarterPackageEvidence.Output[]? outputs=null)=>
        new(id,manifest,"RECORDED",2,outputs??Outputs);
    private static readonly StarterStripeReceipt Receipt=new("evt_a","cs_live_a","pi_a",null,14900,"usd","checkout.session.completed");
    private static readonly Guid Original=Guid.NewGuid(),Revised=Guid.NewGuid();
    private static StarterDeliveryRevalidation.Snapshot Before=>
        StarterDeliveryRevalidation.Of(Package(Original,new string('c',64)),false,"short_vertical_or_social_video",Receipt);

    [Fact]
    public void Unchanged_package_output_revision_state_and_signed_receipt_stays_deliverable()
    {
        Assert.True(StarterDeliveryRevalidation.StillCurrent(Before,
            StarterDeliveryRevalidation.Of(Package(Original,new string('c',64)),false,"short_vertical_or_social_video",Receipt)));
    }

    [Theory]
    [InlineData("revision_requested_during_stripe_read")]
    [InlineData("revised_package_delivered_during_stripe_read")]
    [InlineData("output_hash_changed")]
    [InlineData("output_removed")]
    [InlineData("manifest_changed")]
    [InlineData("receipt_changed")]
    [InlineData("receipt_missing")]
    [InlineData("package_missing")]
    public void Any_concurrent_supersession_between_the_two_reads_refuses_delivery(string change)
    {
        var after=change switch
        {
            "revision_requested_during_stripe_read"=>StarterDeliveryRevalidation.Of(Package(Original,new string('c',64)),true,"short_vertical_or_social_video",Receipt),
            "revised_package_delivered_during_stripe_read"=>StarterDeliveryRevalidation.Of(Package(Revised,new string('d',64)),false,"short_vertical_or_social_video",Receipt),
            "output_hash_changed"=>StarterDeliveryRevalidation.Of(Package(Original,new string('c',64),
                [Outputs[0],new("short_vertical_or_social_video",new string('e',64))]),false,"short_vertical_or_social_video",Receipt),
            "output_removed"=>StarterDeliveryRevalidation.Of(Package(Original,new string('c',64),[Outputs[0]]),false,"short_vertical_or_social_video",Receipt),
            "manifest_changed"=>StarterDeliveryRevalidation.Of(Package(Original,new string('f',64)),false,"short_vertical_or_social_video",Receipt),
            "receipt_changed"=>StarterDeliveryRevalidation.Of(Package(Original,new string('c',64)),false,"short_vertical_or_social_video",Receipt with{EventId="evt_b"}),
            "receipt_missing"=>StarterDeliveryRevalidation.Of(Package(Original,new string('c',64)),false,"short_vertical_or_social_video",null),
            _=>StarterDeliveryRevalidation.Of(null,false,"short_vertical_or_social_video",Receipt)
        };
        Assert.False(StarterDeliveryRevalidation.StillCurrent(Before,after));
    }

    [Fact]
    public void A_pending_revision_is_never_deliverable_even_if_both_reads_agree()
    {
        var pending=StarterDeliveryRevalidation.Of(Package(Original,new string('c',64)),true,"short_vertical_or_social_video",Receipt);
        Assert.False(StarterDeliveryRevalidation.Deliverable(pending));
        Assert.False(StarterDeliveryRevalidation.StillCurrent(pending,pending));
    }
}
