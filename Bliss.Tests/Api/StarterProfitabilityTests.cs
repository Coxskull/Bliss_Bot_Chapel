using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class StarterProfitabilityTests
{
    private static StarterStripeReceipt Receipt(string intent)=>
        new("evt_"+intent,"cs_live_"+intent,"pi_"+intent,"11111111111111111111111111111111",14900,"usd","checkout.session.completed");
    private static StarterLivePaymentReadback.CurrentState Settled=>new(StarterLivePaymentReadback.Settled,0,false,DateTimeOffset.UnixEpoch);
    private static StarterLivePaymentReadback.CurrentState Refunded(long cents)=>new(cents==14900?StarterLivePaymentReadback.FullyRefunded
        :StarterLivePaymentReadback.PartiallyRefunded,cents,false,DateTimeOffset.UnixEpoch);
    [Fact]
    public void Payment_review_milestone_matches_the_recorded_progress_value_counted_as_unresolved()
    {
        var accepted=new StarterServiceOffer.Accepted(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        var row=new Bliss.Domain.Entities.WeddingPlannerAuditEvent{Id=Guid.NewGuid(),AdvertiserId=accepted.AdvertiserId,WorkspaceId=accepted.WorkspaceId};
        Assert.Equal(Bliss.Api.Controllers.StaffCreativePreparationController.StarterPaymentReviewRequired,
            StarterServiceOffer.RecordedProgress(accepted,Guid.NewGuid(),null,new[]{row,row}));
        Assert.False(StarterProfitability.Collect(new StarterStripeReceipt?[]{null},0).Complete);
    }
    private static JsonNode Node(object value)=>JsonSerializer.SerializeToNode(value)!;

    [Fact]
    public void Complete_link_set_reports_exact_totals_and_an_empty_set_is_explicitly_complete()
    {
        var links=StarterProfitability.Collect(new StarterStripeReceipt?[]{Receipt("a"),Receipt("b")},0);
        Assert.True(links.Complete);
        var json=Node(StarterProfitability.ProjectPaymentStatus(links,new[]{Settled,Refunded(4900)},DateTimeOffset.UnixEpoch));
        Assert.Equal("COMPLETE",(string?)json["completeness"]);
        Assert.Equal(29800,(long?)json["historicalGrossCents"]);Assert.Equal(4900,(long?)json["currentRefundedCents"]);
        Assert.Equal(24900,(long?)json["currentNetOfRefundsCents"]);Assert.Null(json["knownSubset"]);
        var empty=Node(StarterProfitability.ProjectPaymentStatus(StarterProfitability.Collect(Array.Empty<StarterStripeReceipt?>(),0),
            Array.Empty<StarterLivePaymentReadback.CurrentState>(),DateTimeOffset.UnixEpoch));
        Assert.Equal("COMPLETE",(string?)empty["completeness"]);Assert.Equal(0,(int?)empty["eligibleReconciledOrders"]);
        Assert.Equal(0,(long?)empty["historicalGrossCents"]);
    }

    [Theory]
    [InlineData("unresolved")]
    [InlineData("duplicate")]
    [InlineData("malformed")]
    public void Unresolved_duplicate_or_malformed_links_null_exact_totals_and_label_the_known_subset(string fault)
    {
        var links=StarterProfitability.Collect(fault switch
        {
            "unresolved"=>new StarterStripeReceipt?[]{Receipt("a"),null},
            "duplicate"=>new StarterStripeReceipt?[]{Receipt("a"),Receipt("a") with{EventId="evt_other",SessionId="cs_live_other"}},
            _=>new StarterStripeReceipt?[]{Receipt("a")}
        },fault=="malformed"?1:0);
        Assert.False(links.Complete);
        Assert.Single(links.Receipts);
        Assert.Equal(fault=="malformed"?1:2,links.EligibleReconciledOrders);
        var json=Node(StarterProfitability.ProjectPaymentStatus(links,new[]{Settled},DateTimeOffset.UnixEpoch));
        Assert.Equal("INCOMPLETE_LINK_REVIEW_REQUIRED",(string?)json["completeness"]);
        Assert.Null(json["historicalGrossCents"]);Assert.Null(json["currentRefundedCents"]);Assert.Null(json["currentNetOfRefundsCents"]);
        Assert.Equal("DISTINCT_RESOLVED_RECEIPTS_ONLY_NOT_A_TOTAL",(string?)json["knownSubset"]!["basis"]);
        Assert.Equal(1,(int?)json["knownSubset"]!["orders"]);Assert.Equal(14900,(long?)json["knownSubset"]!["historicalGrossCents"]);
        Assert.Equal(fault=="unresolved"?1:0,(int?)json["unresolvedLinks"]);Assert.Equal(fault=="duplicate"?1:0,(int?)json["duplicateLinks"]);
        Assert.Equal(fault=="malformed"?1:0,(int?)json["malformedOffers"]);
        Assert.DoesNotContain("pi_a",json.ToJsonString());Assert.DoesNotContain("cs_live",json.ToJsonString());
    }

    private static Dictionary<string,object?> CostReceipt(StarterVideoRenderAuthorization.Authorization a,string state="RENDERED")
    {
        var dispatched=state!="SOURCE_HELD";
        return new()
        {
            ["schema"]=StarterProfitability.CostSchema,["manifestSha256"]=a.ManifestSha256,
            ["order"]=new Dictionary<string,object?>{["offerId"]=a.OfferId.ToString("D"),["campaignId"]=a.CampaignId.ToString("D"),
                ["workspaceId"]=a.WorkspaceId.ToString("D"),["reconciliationId"]=a.ReconciliationId.ToString("D")},
            ["scope"]="FACTORY_VIDEO_RENDER_ONLY",["excludes"]=StarterProfitability.CostExcludes,["state"]=state,
            ["authorizationId"]=dispatched?a.AuthorizationId.ToString("D"):null,
            ["authorizationSha256"]=dispatched?StarterVideoRenderAuthorization.Digest(a):null,
            ["renderId"]=dispatched?Guid.NewGuid().ToString("D"):null,
            ["renderAttempts"]=state=="RENDERED"?1:dispatched?1:0,
            ["authorizedAt"]=dispatched?"2026-12-03T10:00:00.000Z":null,["startedAt"]=dispatched?"2026-12-03T10:00:01.000Z":null,
            ["finishedAt"]=state=="RENDERED"?"2026-12-03T10:00:31.000Z":null,
            ["provider"]=new Dictionary<string,object?>{["calls"]=0,["costMicroUsd"]=0,["basis"]="LOCAL_FFMPEG_ONLY_NO_PAID_PROVIDER_CALLS"},
            ["compute"]=new Dictionary<string,object?>{["wallMilliseconds"]=state=="RENDERED"?30000:null,
                ["wallBasis"]="START_MARKER_TO_FINISH_RECORD_END_TO_END_NOT_A_COST",["costMicroUsd"]=null,
                ["basis"]="SHARED_SERVICE_NOT_METERED_PER_RENDER"},
            ["revenue"]="NOT_RECORDED_IN_FACTORY",["release"]="HELD",["delivery"]="NOT_SENT"
        };
    }
    private static StarterProfitability.FactoryCost Validate(StarterVideoRenderAuthorization.Authorization a,Dictionary<string,object?> r)=>
        StarterProfitability.ValidateCost(a,JsonSerializer.SerializeToElement(r));

    [Fact]
    public void Factory_cost_receipt_is_verified_only_when_bound_to_bliss_own_authorization()
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        var rendered=Validate(a,CostReceipt(a));
        Assert.Equal((StarterProfitability.Verified,"RENDERED",0L,1,30000),(rendered.Status,rendered.State,rendered.ProviderCostMicroUsd!.Value,rendered.RenderAttempts!.Value,rendered.WallMilliseconds!.Value));
        Assert.Null(rendered.ComputeCostMicroUsd);
        var held=Validate(a,CostReceipt(a,"SOURCE_HELD"));
        Assert.Equal(StarterProfitability.Verified,held.Status);Assert.Equal(0,held.RenderAttempts);
        var unknownAttempts=CostReceipt(a,"RENDER_FAILED");unknownAttempts["renderAttempts"]=null;
        Assert.Equal(StarterProfitability.Verified,Validate(a,unknownAttempts).Status);
        Assert.Null(Validate(a,unknownAttempts).RenderAttempts);
    }

    [Theory]
    [InlineData("offer")]
    [InlineData("reconciliation")]
    [InlineData("authorization")]
    [InlineData("digest")]
    [InlineData("manifest")]
    [InlineData("provider_cost")]
    [InlineData("provider_calls")]
    [InlineData("compute_cost")]
    [InlineData("extra_key")]
    [InlineData("excludes")]
    [InlineData("revenue")]
    [InlineData("attempts_two")]
    [InlineData("wall_without_attempts")]
    [InlineData("held_with_authorization")]
    [InlineData("release")]
    [InlineData("wall_basis")]
    [InlineData("wall_with_zero_attempts")]
    public void Any_mismatch_in_the_factory_cost_receipt_is_not_a_cost(string fault)
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        var r=CostReceipt(a,fault=="held_with_authorization"?"SOURCE_HELD":"RENDERED");
        var order=(Dictionary<string,object?>)r["order"]!;var provider=(Dictionary<string,object?>)r["provider"]!;var compute=(Dictionary<string,object?>)r["compute"]!;
        switch(fault)
        {
            case "offer":order["offerId"]=Guid.NewGuid().ToString("D");break;
            case "reconciliation":order["reconciliationId"]=Guid.NewGuid().ToString("D");break;
            case "authorization":r["authorizationId"]=Guid.NewGuid().ToString("D");break;
            case "digest":r["authorizationSha256"]=new string('f',64);break;
            case "manifest":r["manifestSha256"]=new string('f',64);break;
            case "provider_cost":provider["costMicroUsd"]=1;break;
            case "provider_calls":provider["calls"]=1;break;
            case "compute_cost":compute["costMicroUsd"]=0;break;
            case "extra_key":r["netProfit"]=0;break;
            case "excludes":r["excludes"]=StarterProfitability.CostExcludes.Take(3).ToArray();break;
            case "revenue":r["revenue"]=14900;break;
            case "attempts_two":r["renderAttempts"]=2;break;
            case "wall_without_attempts":r["state"]="RENDER_FAILED";r["renderAttempts"]=null;break;
            case "held_with_authorization":r["authorizationId"]=a.AuthorizationId.ToString("D");break;
            case "release":r["release"]="RELEASED";break;
            case "wall_basis":compute.Remove("wallBasis");break;
            case "wall_with_zero_attempts":r["state"]="RENDER_QUEUED";r["renderAttempts"]=0;break;
        }
        var result=Validate(a,r);
        Assert.Equal(StarterProfitability.CostMismatch,result.Status);
        Assert.Null(result.ProviderCostMicroUsd);
    }

    private static StarterOrderCompletion.Snapshot Snapshot(long refundCost=0,long other=2000,string? country="ES")
    {
        var costs=new StarterOrderCompletion.Costs(1000,3000,500,0,other,462,refundCost);
        var total=1000+3000+500+0+other+462+refundCost;
        return new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),new string('a',64),costs,14900,14900-total,"fixture-evidence",country);
    }

    [Fact]
    public void Current_contribution_replaces_operator_refund_cost_with_stripe_refund_and_never_counts_twice()
    {
        var verified=new StarterProfitability.FactoryCost(StarterProfitability.Verified,"RENDERED",0,1,30000);
        // Operator reported no refund; Stripe now shows a 4900 partial refund.
        Assert.Equal(7938-4900,StarterProfitability.CurrentContribution(Snapshot(),Refunded(4900),verified));
        // Operator already reported the same 4900 refund: replaced, not subtracted again.
        Assert.Equal(7938-4900,StarterProfitability.CurrentContribution(Snapshot(refundCost:4900),Refunded(4900),verified));
        Assert.Equal(7938,StarterProfitability.CurrentContribution(Snapshot(),Settled,StarterProfitability.NotRendered));
        var disputed=new StarterLivePaymentReadback.CurrentState(StarterLivePaymentReadback.Disputed,0,true,DateTimeOffset.UnixEpoch);
        Assert.Null(StarterProfitability.CurrentContribution(Snapshot(),disputed,verified));
        Assert.Null(StarterProfitability.CurrentContribution(Snapshot(),new(StarterLivePaymentReadback.Unavailable,null,null,null),verified));
        Assert.Null(StarterProfitability.CurrentContribution(Snapshot(),Settled,StarterProfitability.Unknown));
        Assert.Null(StarterProfitability.CurrentContribution(Snapshot(),Settled,new(StarterProfitability.CostMismatch,null,null,null,null)));
    }

    [Fact]
    public void Current_country_totals_are_null_when_any_order_in_the_country_is_unknown()
    {
        var totals=StarterProfitability.AggregateCurrent(new (StarterOrderCompletion.Snapshot,long?)[]
            {(Snapshot(),7938),(Snapshot(),3038),(Snapshot(country:"PT"),7938),(Snapshot(country:"PT"),null),(Snapshot(country:null),100)});
        var es=totals.Single(x=>x.CountryCode=="ES");Assert.Equal((2,2,0,10976L),(es.ClosedOrderSnapshots,es.CurrentKnown,es.CurrentUnknown,es.CurrentContributionCents!.Value));
        var pt=totals.Single(x=>x.CountryCode=="PT");Assert.Equal((2,1,1),(pt.ClosedOrderSnapshots,pt.CurrentKnown,pt.CurrentUnknown));Assert.Null(pt.CurrentContributionCents);
        Assert.Equal(100,totals.Single(x=>x.CountryCode=="UNATTRIBUTED").CurrentContributionCents);
        Assert.Equal(0,totals.Single(x=>x.CountryCode=="RO").CurrentContributionCents);
    }

    private static StarterProfitability.ClosureEvidence Closure(StarterOrderCompletion.Snapshot snapshot,string? intent,
        StarterLivePaymentReadback.CurrentState? stripe=null)=>new(snapshot,intent,stripe??Settled,StarterProfitability.NotRendered);

    [Fact]
    public void Current_closure_section_is_exact_only_for_a_complete_verified_distinct_set()
    {
        var complete=Node(StarterProfitability.ProjectCurrentClosure(2,new[]{Closure(Snapshot(),"pi_a"),Closure(Snapshot(country:"PT"),"pi_b",Refunded(4900))},DateTimeOffset.UnixEpoch));
        Assert.Equal("COMPLETE",(string?)complete["completeness"]);Assert.True((bool?)complete["currentStripeStatusVerified"]);
        Assert.Equal(7938+3038,(long?)complete["currentContributionCents"]);Assert.Null(complete["knownSubset"]);Assert.Null(complete["netProfit"]);
        var empty=Node(StarterProfitability.ProjectCurrentClosure(0,Array.Empty<StarterProfitability.ClosureEvidence>(),DateTimeOffset.UnixEpoch));
        Assert.Equal("COMPLETE",(string?)empty["completeness"]);Assert.Equal(0,(int?)empty["distinctClosures"]);
        Assert.Equal(0,(long?)empty["currentContributionCents"]);
    }

    [Theory]
    [InlineData("all_unavailable")]
    [InlineData("skipped_candidate")]
    [InlineData("duplicate_closure")]
    [InlineData("duplicate_intent")]
    [InlineData("unresolved_receipt")]
    [InlineData("disputed")]
    public void Incomplete_or_unverified_closure_evidence_nulls_exact_totals_and_labels_the_known_subset(string fault)
    {
        var a=Snapshot();var b=Snapshot(country:"PT");
        var unavailable=new StarterLivePaymentReadback.CurrentState(StarterLivePaymentReadback.Unavailable,null,null,null);
        var disputed=new StarterLivePaymentReadback.CurrentState(StarterLivePaymentReadback.Disputed,0,true,DateTimeOffset.UnixEpoch);
        var (rows,items)=fault switch
        {
            "all_unavailable"=>(2,new[]{Closure(a,"pi_a",unavailable),Closure(b,"pi_b",unavailable)}),
            "skipped_candidate"=>(3,new[]{Closure(a,"pi_a"),Closure(b,"pi_b")}),
            "duplicate_closure"=>(2,new[]{Closure(a,"pi_a"),Closure(a,"pi_b")}),
            "duplicate_intent"=>(2,new[]{Closure(a,"pi_a"),Closure(b,"pi_a")}),
            "unresolved_receipt"=>(2,new[]{Closure(a,"pi_a"),Closure(b,null,new(StarterLivePaymentReadback.Mismatch,null,null,null))}),
            _=>(2,new[]{Closure(a,"pi_a"),Closure(b,"pi_b",disputed)})
        };
        var json=Node(StarterProfitability.ProjectCurrentClosure(rows,items,DateTimeOffset.UnixEpoch));
        Assert.Equal("INCOMPLETE_REVIEW_REQUIRED",(string?)json["completeness"]);
        Assert.Null(json["currentContributionCents"]);Assert.Null(json["countries"]);Assert.Null(json["netProfit"]);
        Assert.Equal(fault is not "disputed",(bool?)json["currentStripeStatusVerified"]==false);
        var subset=json["knownSubset"]!;
        Assert.Equal("DISTINCT_CLOSURES_WITH_KNOWN_CURRENT_CONTRIBUTION_ONLY_NOT_A_TOTAL",(string?)subset["basis"]);
        var expectedKnown=fault switch{"all_unavailable"=>0L,"duplicate_closure" or "duplicate_intent" or "unresolved_receipt" or "disputed"=>7938L,_=>7938L+7938L};
        Assert.Equal(expectedKnown,(long?)subset["currentContributionCents"]);
        if(fault=="all_unavailable")Assert.Equal(2,(int?)json["stripe"]!["unavailable"]);
        if(fault=="skipped_candidate")Assert.Equal(1,(int?)json["skippedCandidateRows"]);
        if(fault=="duplicate_closure")Assert.Equal(1,(int?)json["duplicateClosures"]);
        if(fault=="duplicate_intent")Assert.Equal(1,(int?)json["duplicatePaymentIntents"]);
        if(fault=="unresolved_receipt")Assert.Equal(1,(int?)json["unresolvedReceipts"]);
        Assert.DoesNotContain("pi_",json.ToJsonString());
    }

    [Fact]
    public async Task Factory_cost_read_without_keys_is_unknown_without_network()
    {
        using var client=new HttpClient(new NoNetwork());
        var cost=await new StarterFactoryVideoTransfer(client).ReadCost(StarterVideoRenderAuthorizationTests.Sample(),CancellationToken.None);
        Assert.Equal(StarterProfitability.CostUnavailable,cost.Status);Assert.Null(cost.ProviderCostMicroUsd);
    }
    private sealed class NoNetwork:HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>throw new Exception("Network must not be called");
    }
}
