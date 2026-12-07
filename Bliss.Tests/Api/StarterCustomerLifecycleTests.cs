using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class StarterCustomerLifecycleTests
{
    private static readonly Guid A=Guid.Parse("11111111-1111-4111-8111-111111111111"),B=Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static StarterLivePaymentReadback.CurrentState Settled=>new(StarterLivePaymentReadback.Settled,0,false,DateTimeOffset.UnixEpoch);
    private static StarterLivePaymentReadback.CurrentState Refund(long c)=>new(c==14900?StarterLivePaymentReadback.FullyRefunded:StarterLivePaymentReadback.PartiallyRefunded,c,false,DateTimeOffset.UnixEpoch);
    private static StarterLivePaymentReadback.CurrentState Disputed=>new(StarterLivePaymentReadback.Disputed,0,true,DateTimeOffset.UnixEpoch);
    private static StarterLivePaymentReadback.CurrentState Unavailable=>new(StarterLivePaymentReadback.Unavailable,null,null,null);
    private static StarterCustomerLifecycle.OrderFact Paid(Guid adv,string? intent,bool fulfilled=true,StarterLivePaymentReadback.CurrentState? stripe=null)=>
        new(adv,true,true,fulfilled,intent,stripe??Settled);
    private static StarterCustomerLifecycle.OrderFact Unpaid(Guid adv,string? provenance)=>new(adv,true,false,false,null,null,Provenance:provenance);
    private static JsonNode Node(object value)=>JsonSerializer.SerializeToNode(value,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    private static JsonNode Project(params StarterCustomerLifecycle.OrderFact[] facts)=>Node(StarterCustomerLifecycle.Project(facts,true,DateTimeOffset.UnixEpoch,true));
    private static StarterCustomerLifecycle.AdvertiserView Eval(params StarterCustomerLifecycle.OrderFact[] facts)=>
        StarterCustomerLifecycle.Evaluate(facts[0].AdvertiserId,facts,StarterCustomerLifecycle.UniqueIntents(facts),true);

    [Fact]
    public void Repeat_one_time_purchases_are_counted_separately_and_never_as_recurring_revenue()
    {
        var json=Project(Paid(A,"pi_1"),Paid(A,"pi_2"),Paid(B,"pi_3",stripe:Refund(4900)));
        Assert.Equal("COMPLETE",(string?)json["completeness"]);
        var t=json["totals"]!;
        Assert.Equal(2,(int?)t["paying_advertisers"]);Assert.Equal(1,(int?)t["repeat_paying_advertisers"]);
        Assert.Equal(2,(int?)t["first_orders"]);Assert.Equal(1,(int?)t["repeat_one_time_orders"]);
        Assert.Equal(44700,(long?)t["historical_gross_usd_cents"]);Assert.Equal(14900,(long?)t["repeat_one_time_gross_usd_cents"]);
        Assert.Equal(4900,(long?)t["current_refunded_usd_cents"]);Assert.Equal(39800,(long?)t["realized_net_of_refunds_usd_cents"]);
        Assert.Equal(1,(int?)t["eligible_for_human_review"]);
        var r=json["recurring"]!;
        Assert.Null(r["recurring_revenue_usd_cents"]);Assert.False((bool)r["repeat_purchases_are_recurring_revenue"]!);
        Assert.Equal("ONE_TIME",(string?)r["starter_package_billing"]);Assert.Equal("NOT_APPLICABLE_ONE_TIME_PACKAGE",(string?)r["renewal"]);
        Assert.Null(json["predicted_lifetime_value_usd_cents"]);
        Assert.Empty(json["additional_services"]!["proposals"]!.AsArray());
        var c=json["cost_and_profit"]!;
        Assert.Equal("NOT_ESTABLISHED",(string?)c["repeat_customer_cost"]);Assert.Equal("NOT_ESTABLISHED",(string?)c["manufacturing_capacity"]);
        Assert.Null(c["profit_usd_cents"]);Assert.Null(c["compute_cost_usd_cents"]);Assert.Null(c["processor_fees_usd_cents"]);
        Assert.All(json["authority"]!.AsObject(),kv=>Assert.False((bool)kv.Value!));
    }

    [Fact]
    public void Only_a_settled_completed_customer_gets_one_derived_held_candidate_at_the_existing_price()
    {
        var eligible=Eval(Paid(A,"pi_1"));
        Assert.Equal(StarterCustomerLifecycle.Eligible,eligible.RepeatEligibility);Assert.Empty(eligible.Reasons);
        var c=Node(eligible.HeldCandidates.Single());
        Assert.Equal("REPEAT_STARTER_PACKAGE",(string?)c["type"]);Assert.Equal(14900,(long?)c["priceCents"]);Assert.Equal("USD",(string?)c["currency"]);
        Assert.Equal("HELD_FOR_HUMAN_REVIEW",(string?)c["status"]);Assert.True((bool)c["derivedOnRead"]!);
        foreach(var flag in new[]{"durableOffer","offerCreated","messageSent","recurring","manufacturingEstablished","paymentAuthorized"})
            Assert.False((bool)c[flag]!,flag);
        void NotEligible(string reason,params StarterCustomerLifecycle.OrderFact[] orders)
        {
            var v=Eval(orders);
            Assert.Equal(StarterCustomerLifecycle.NotEligible,v.RepeatEligibility);Assert.Contains(reason,v.Reasons);Assert.Empty(v.HeldCandidates);
        }
        NotEligible("NO_COMPLETED_ORDER",Paid(A,"pi_1",fulfilled:false));
        NotEligible("OPEN_ORDER_IN_PROGRESS",Paid(A,"pi_1"),Unpaid(A,StarterOfferProvenance.Live));
        NotEligible("PAYMENT_REFUNDED",Paid(A,"pi_1",stripe:Refund(100)));
        NotEligible("PAYMENT_DISPUTED",Paid(A,"pi_1",stripe:Disputed));
        NotEligible("CURRENT_PAYMENT_STATUS_UNKNOWN",Paid(A,"pi_1",stripe:Unavailable));
        NotEligible("UNVALIDATED_OFFER_RECORD",Paid(A,"pi_1"),new StarterCustomerLifecycle.OrderFact(A,false,false,false,null,null,MalformedOffer:true));
        NotEligible("PAYMENT_LINK_REVIEW_REQUIRED",Paid(A,"pi_1"),Paid(A,"pi_1"));
        NotEligible("PAYMENT_LINK_REVIEW_REQUIRED",Paid(A,null));
        NotEligible("UNATTESTED_OFFER_CLASSIFICATION_UNKNOWN",Paid(A,"pi_1"),Unpaid(A,null));
    }

    [Fact]
    public void A_payment_intent_claimed_by_two_advertisers_is_a_global_conflict_with_no_candidates_or_exact_totals()
    {
        var json=Project(Paid(A,"pi_shared"),Paid(B,"pi_shared"),Paid(Guid.Parse("33333333-3333-4333-8333-333333333333"),"pi_ok"));
        Assert.Equal("INCOMPLETE_REVIEW_REQUIRED",(string?)json["completeness"]);
        var t=json["totals"]!;
        foreach(var k in new[]{"paying_advertisers","historical_gross_usd_cents","current_refunded_usd_cents","realized_net_of_refunds_usd_cents","eligible_for_human_review"})
            Assert.Null(t[k]);
        foreach(var row in json["advertisers"]!.AsArray())
        {
            Assert.Equal(StarterCustomerLifecycle.Suppressed,(string?)row!["repeatEligibility"]);Assert.Empty(row["heldCandidates"]!.AsArray());
        }
        var conflicted=json["advertisers"]!.AsArray().Where(r=>(string?)r!["advertiserId"]==A.ToString()||(string?)r!["advertiserId"]==B.ToString()).ToArray();
        Assert.Equal(2,conflicted.Length);
        Assert.All(conflicted,r=>{Assert.Null(r!["paidOrders"]);Assert.Null(r["historicalGrossCents"]);Assert.Contains("PAYMENT_LINK_REVIEW_REQUIRED",r["reasons"]!.AsArray().Select(x=>(string?)x));});
        Assert.Empty(StarterCustomerLifecycle.UniqueIntents(new[]{Paid(A,"pi_shared"),Paid(B,"pi_shared")}));
    }

    [Fact]
    public void Unpaid_test_fixture_offers_are_excluded_and_a_paid_order_stays_real_whatever_was_attested()
    {
        var json=Project(Paid(A,"pi_1"),Unpaid(B,StarterOfferProvenance.Test));
        Assert.Equal("COMPLETE",(string?)json["completeness"]);Assert.Single(json["advertisers"]!.AsArray());
        Assert.Equal(1,(int?)json["totals"]!["paying_advertisers"]);
        var testPaid=Eval(Paid(A,"pi_1")with{Provenance=StarterOfferProvenance.Test});
        Assert.Equal(1,testPaid.PaidOrders);
        var unattested=Project(Paid(A,"pi_1"),Unpaid(B,null));
        Assert.Equal("INCOMPLETE_REVIEW_REQUIRED",(string?)unattested["completeness"]);Assert.Null(unattested["totals"]!["eligible_for_human_review"]);
    }

    [Fact]
    public void Refund_range_and_dispute_semantics_follow_T09()
    {
        var disputed=Project(Paid(A,"pi_1",stripe:Disputed));
        Assert.Equal(0,(long?)disputed["totals"]!["current_refunded_usd_cents"]);Assert.Null(disputed["totals"]!["realized_net_of_refunds_usd_cents"]);
        var outOfRange=Eval(Paid(A,"pi_1",stripe:new(StarterLivePaymentReadback.PartiallyRefunded,20000,false,DateTimeOffset.UnixEpoch)));
        Assert.Null(outOfRange.CurrentRefundedCents);Assert.Contains("CURRENT_PAYMENT_STATUS_UNKNOWN",outOfRange.Reasons);
        var unknown=Project(Paid(A,"pi_1"),Paid(B,"pi_2",stripe:Unavailable));
        Assert.Equal(29800,(long?)unknown["totals"]!["historical_gross_usd_cents"]);
        Assert.Null(unknown["totals"]!["current_refunded_usd_cents"]);Assert.Null(unknown["totals"]!["realized_net_of_refunds_usd_cents"]);
    }

    [Fact]
    public void Empty_is_complete_zero_and_unavailable_is_distinct_and_the_list_is_bounded()
    {
        var empty=Project();
        Assert.Equal("COMPLETE",(string?)empty["completeness"]);Assert.Equal(0,(int?)empty["totals"]!["paying_advertisers"]);
        Assert.Equal(0,(long?)empty["totals"]!["realized_net_of_refunds_usd_cents"]);Assert.Empty(empty["advertisers"]!.AsArray());
        var gone=Node(StarterCustomerLifecycle.Project(null,false,DateTimeOffset.UnixEpoch,true));
        Assert.Equal("UNAVAILABLE",(string?)gone["ledger_status"]);Assert.Null(gone["totals"]);Assert.Null(gone["advertisers"]);
        var many=Project(Enumerable.Range(0,60).Select(i=>Paid(Guid.NewGuid(),"pi_"+i)).ToArray());
        Assert.Equal(50,many["advertisers"]!.AsArray().Count);Assert.True((bool)many["advertisers_truncated"]!);
        Assert.Equal(60,(int?)many["totals"]!["paying_advertisers"]);
    }
}
