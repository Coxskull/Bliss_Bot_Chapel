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
    private static StarterCustomerLifecycle.OrderFact Paid(Guid adv,string intent,bool fulfilled=true,StarterLivePaymentReadback.CurrentState? stripe=null)=>
        new(adv,true,true,fulfilled,intent,stripe??Settled);
    private static JsonNode Node(object value)=>JsonSerializer.SerializeToNode(value,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void Repeat_one_time_purchases_are_counted_separately_and_never_as_recurring_revenue()
    {
        var json=Node(StarterCustomerLifecycle.Project(new[]{Paid(A,"pi_1"),Paid(A,"pi_2"),Paid(B,"pi_3",stripe:Refund(4900))},true,DateTimeOffset.UnixEpoch,true));
        Assert.Equal("COMPLETE",(string?)json["completeness"]);
        var t=json["totals"]!;
        Assert.Equal(2,(int?)t["paying_advertisers"]);Assert.Equal(1,(int?)t["repeat_paying_advertisers"]);
        Assert.Equal(2,(int?)t["first_orders"]);Assert.Equal(1,(int?)t["repeat_one_time_orders"]);
        Assert.Equal(44700,(long?)t["historical_gross_usd_cents"]);Assert.Equal(14900,(long?)t["repeat_one_time_gross_usd_cents"]);
        Assert.Equal(4900,(long?)t["current_refunded_usd_cents"]);Assert.Equal(39800,(long?)t["realized_net_of_refunds_usd_cents"]);
        var r=json["recurring"]!;
        Assert.Null(r["recurring_revenue_usd_cents"]);Assert.False((bool)r["repeat_purchases_are_recurring_revenue"]!);
        Assert.Equal("ONE_TIME",(string?)r["starter_package_billing"]);Assert.Equal("NOT_APPLICABLE_ONE_TIME_PACKAGE",(string?)r["renewal"]);
        Assert.Null(json["predicted_lifetime_value_usd_cents"]);
        Assert.Equal("NO_APPROVED_ADDITIONAL_SERVICE_CATALOG",(string?)json["additional_services"]!["status"]);
        Assert.Empty(json["additional_services"]!["proposals"]!.AsArray());
        Assert.All(json["authority"]!.AsObject(),kv=>Assert.False((bool)kv.Value!));
    }

    [Fact]
    public void Only_a_settled_completed_customer_with_no_open_order_gets_a_held_repeat_proposal_at_the_existing_price()
    {
        var eligible=StarterCustomerLifecycle.Evaluate(A,new[]{Paid(A,"pi_1")});
        Assert.Equal(StarterCustomerLifecycle.Eligible,eligible.RepeatEligibility);Assert.Empty(eligible.Reasons);
        var proposal=Node(eligible.HeldProposals.Single());
        Assert.Equal("REPEAT_STARTER_PACKAGE",(string?)proposal["type"]);Assert.Equal(14900,(long?)proposal["priceCents"]);
        Assert.Equal("HELD_FOR_HUMAN_REVIEW",(string?)proposal["status"]);
        Assert.False((bool)proposal["offerCreated"]!);Assert.False((bool)proposal["messageSent"]!);Assert.False((bool)proposal["recurring"]!);
        void NotEligible(StarterCustomerLifecycle.OrderFact[] orders,string reason)
        {
            var v=StarterCustomerLifecycle.Evaluate(A,orders);
            Assert.Equal("NOT_ELIGIBLE",v.RepeatEligibility);Assert.Contains(reason,v.Reasons);Assert.Empty(v.HeldProposals);
        }
        NotEligible(new[]{Paid(A,"pi_1",fulfilled:false)},"NO_COMPLETED_ORDER");
        NotEligible(new[]{Paid(A,"pi_1"),new StarterCustomerLifecycle.OrderFact(A,true,false,false,null,null)},"OPEN_ORDER_IN_PROGRESS");
        NotEligible(new[]{Paid(A,"pi_1",stripe:Refund(100))},"PAYMENT_REFUNDED");
        NotEligible(new[]{Paid(A,"pi_1",stripe:Disputed)},"PAYMENT_DISPUTED");
        NotEligible(new[]{Paid(A,"pi_1",stripe:Unavailable)},"CURRENT_PAYMENT_STATUS_UNKNOWN");
        NotEligible(new[]{Paid(A,"pi_1"),new StarterCustomerLifecycle.OrderFact(A,false,false,false,null,null,MalformedOffer:true)},"UNVALIDATED_OFFER_RECORD");
        NotEligible(new[]{Paid(A,"pi_1"),Paid(A,"pi_1")},"PAYMENT_LINK_REVIEW_REQUIRED");
    }

    [Fact]
    public void A_payment_linked_twice_counts_once_and_makes_totals_incomplete()
    {
        var v=StarterCustomerLifecycle.Evaluate(A,new[]{Paid(A,"pi_1"),Paid(A,"pi_1")});
        Assert.Equal(1,v.PaidOrders);Assert.Equal(14900,v.HistoricalGrossCents);Assert.Null(v.CurrentRefundedCents);
        var json=Node(StarterCustomerLifecycle.Project(new[]{Paid(A,"pi_1"),Paid(A,"pi_1")},true,DateTimeOffset.UnixEpoch,true));
        Assert.Equal("INCOMPLETE_REVIEW_REQUIRED",(string?)json["completeness"]);
        Assert.Null(json["totals"]!["historical_gross_usd_cents"]);Assert.Null(json["totals"]!["realized_net_of_refunds_usd_cents"]);
    }

    [Fact]
    public void Unknown_stays_null_disputes_null_the_realized_net_and_empty_differs_from_unavailable()
    {
        var unknown=Node(StarterCustomerLifecycle.Project(new[]{Paid(A,"pi_1"),Paid(B,"pi_2",stripe:Unavailable)},true,DateTimeOffset.UnixEpoch,true));
        Assert.Equal(29800,(long?)unknown["totals"]!["historical_gross_usd_cents"]);
        Assert.Null(unknown["totals"]!["current_refunded_usd_cents"]);Assert.Null(unknown["totals"]!["realized_net_of_refunds_usd_cents"]);
        var disputed=Node(StarterCustomerLifecycle.Project(new[]{Paid(A,"pi_1",stripe:Disputed)},true,DateTimeOffset.UnixEpoch,true));
        Assert.Null(disputed["totals"]!["realized_net_of_refunds_usd_cents"]);Assert.Equal(0,(long?)disputed["totals"]!["current_refunded_usd_cents"]);
        var empty=Node(StarterCustomerLifecycle.Project(Array.Empty<StarterCustomerLifecycle.OrderFact>(),true,DateTimeOffset.UnixEpoch,true));
        Assert.Equal("COMPLETE",(string?)empty["completeness"]);Assert.Equal(0,(int?)empty["totals"]!["paying_advertisers"]);
        Assert.Equal(0,(long?)empty["totals"]!["realized_net_of_refunds_usd_cents"]);Assert.Empty(empty["advertisers"]!.AsArray());
        var gone=Node(StarterCustomerLifecycle.Project(null,false,DateTimeOffset.UnixEpoch,true));
        Assert.Equal("UNAVAILABLE",(string?)gone["ledger_status"]);Assert.Null(gone["totals"]);Assert.Null(gone["advertisers"]);
        Assert.Null(gone["recurring"]!["recurring_revenue_usd_cents"]);
    }

    [Fact]
    public void Unpaid_only_advertisers_are_not_listed_and_the_list_is_bounded()
    {
        var facts=Enumerable.Range(0,60).Select(i=>Paid(Guid.NewGuid(),"pi_"+i)).Append(new StarterCustomerLifecycle.OrderFact(Guid.NewGuid(),false,false,false,null,null)).ToArray();
        var json=Node(StarterCustomerLifecycle.Project(facts,true,DateTimeOffset.UnixEpoch,true));
        Assert.Equal(50,json["advertisers"]!.AsArray().Count);Assert.True((bool)json["advertisers_truncated"]!);
        Assert.Equal(60,(int?)json["totals"]!["paying_advertisers"]);
    }
}
