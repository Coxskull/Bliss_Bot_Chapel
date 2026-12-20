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
        Assert.Equal("HISTORICAL_STARTER_PRICE_REFERENCE",(string?)c["type"]);Assert.Equal("HISTORICAL_PRICE_REFERENCE_NOT_AN_OFFER",(string?)c["basis"]);Assert.Equal(14900,(long?)c["priceCents"]);Assert.Equal("USD",(string?)c["currency"]);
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

    // ---- AGM-015 T11: sustainable profitability, retention timing, renewal and referral status ----
    private static readonly DateTime T0=new(2026,11,1,10,0,0,DateTimeKind.Utc);
    private static StarterCustomerLifecycle.OrderFact Closed(Guid adv,string intent,int day,long? contribution,StarterLivePaymentReadback.CurrentState? stripe=null)=>
        Paid(adv,intent,stripe:stripe) with{PaymentReceiptUtc=T0.AddDays(day),Closure=StarterCustomerLifecycle.ClosureValidated,ClosedUtc=T0.AddDays(day+7),
            CurrentContributionCents=contribution};

    [Fact]
    public void Known_contribution_is_summed_before_unmetered_compute_and_never_called_net_profit()
    {
        var json=Project(Closed(A,"pi_1",0,6200),Closed(A,"pi_2",20,6200),Closed(B,"pi_3",3,3600,Refund(4900)));
        var p=json["sustainable_profitability"]!;
        Assert.Equal(StarterProfitability.ContributionBasis,(string?)p["basis"]);
        Assert.False((bool)p["net_profit_established"]!);Assert.False((bool)p["unmetered_compute_included"]!);
        Assert.Equal(3,(int?)p["completed_orders"]);Assert.Equal(3,(int?)p["validated_closures"]);Assert.Equal(3,(int?)p["current_contribution_known_orders"]);
        Assert.Equal(16000,(long?)p["current_contribution_usd_cents"]);Assert.Equal(2,(int?)p["advertisers_positive"]);
        Assert.Null(json["cost_and_profit"]!["profit_usd_cents"]);
        var a=json["advertisers"]!.AsArray().Single(x=>(string?)x!["advertiserId"]==A.ToString())!;
        Assert.Equal(12400,(long?)a["currentContributionCents"]);Assert.Equal(StarterCustomerLifecycle.ProfitPositive,(string?)a["profitability"]);
        Assert.Equal("2026-11-01T10:00:00Z",(string?)a["firstPaymentReceiptUtc"]);Assert.Equal("2026-11-21T10:00:00Z",(string?)a["lastPaymentReceiptUtc"]);
        Assert.Equal(0,(int?)a["nonPositiveCompletedOrders"]);Assert.Equal(2,(int?)a["validatedClosures"]);
        Assert.Equal("2026-11-28T10:00:00Z",(string?)a["lastClosedUtc"]);
        Assert.Equal(StarterCustomerLifecycle.Eligible,(string?)a["repeatEligibility"]);
        // Measured gaps between one-time repeat orders: never renewals or recurring revenue.
        var r=json["retention"]!;
        Assert.False((bool)r["repeat_purchases_are_renewals"]!);Assert.Equal("NOT_APPLICABLE_ONE_TIME_PACKAGE",(string?)r["renewal_readiness"]);
        Assert.Equal("SIGNED_STRIPE_RECEIPT_RECEIVED_TIMES",(string?)r["basis"]);
        Assert.Equal((int?)json["totals"]!["repeat_one_time_orders"],(int?)r["repeat_interval_days"]!["count"]);
        Assert.Equal(1,(int?)r["repeat_interval_days"]!["count"]);Assert.Equal(20,(int?)r["repeat_interval_days"]!["median_lower"]);
        Assert.Null(json["recurring"]!["recurring_revenue_usd_cents"]);
        var f=json["referrals"]!;
        Assert.Equal("NO_APPROVED_REFERRAL_PROGRAM",(string?)f["status"]);Assert.Null(f["eligible_advertisers"]);Assert.Empty(f["proposals"]!.AsArray());
    }

    [Fact]
    public void Unknown_contribution_stays_null_and_is_never_zero()
    {
        // One completed order without a validated closure (or without a computable contribution) makes the sum unknown.
        foreach(var missing in new[]{Paid(A,"pi_2") with{PaymentReceiptUtc=T0.AddDays(5)},Closed(A,"pi_2",5,null)})
        {
            var json=Project(Closed(A,"pi_1",0,6200),missing);
            var p=json["sustainable_profitability"]!;
            Assert.True(p.AsObject().ContainsKey("current_contribution_usd_cents"));Assert.Null(p["current_contribution_usd_cents"]);
            Assert.Equal(1,(int?)p["current_contribution_known_orders"]);Assert.Equal(1,(int?)p["advertisers_unknown"]);
            var a=json["advertisers"]![0]!;
            Assert.Null(a["currentContributionCents"]);Assert.Equal(StarterCustomerLifecycle.ProfitUnknown,(string?)a["profitability"]);
            // Unknown alone keeps the AGM-019 eligibility; the row states it beside the held candidate.
            Assert.Equal(StarterCustomerLifecycle.Eligible,(string?)a["repeatEligibility"]);
        }
        // No verified signed receipt time for any paid order: retention gaps and payment timing unknown, never inferred.
        var noTimes=Project(Closed(A,"pi_1",0,6200),Paid(A,"pi_2"));
        Assert.Null(noTimes["retention"]!["repeat_interval_days"]);Assert.Null(noTimes["advertisers"]![0]!["firstPaymentReceiptUtc"]);
        Assert.Null(noTimes["advertisers"]![0]!["lastPaymentReceiptUtc"]);
        // Incomplete ledger: every sustainability figure is unknown.
        var incomplete=Project(Closed(A,"pi_1",0,6200),Unpaid(B,null));
        Assert.Null(incomplete["sustainable_profitability"]!["completed_orders"]);Assert.Null(incomplete["sustainable_profitability"]!["current_contribution_usd_cents"]);
        Assert.Null(incomplete["retention"]!["repeat_interval_days"]);
        // Empty complete ledger: an honest zero of nothing, distinct from unknown.
        var empty=Project();
        Assert.Equal(0,(long?)empty["sustainable_profitability"]!["current_contribution_usd_cents"]);
        Assert.Equal(0,(int?)empty["retention"]!["repeat_interval_days"]!["count"]);Assert.Null(empty["retention"]!["repeat_interval_days"]!["min"]);
    }

    [Fact]
    public void Non_positive_contribution_or_an_unvalidated_closure_withholds_the_repeat_candidate()
    {
        var loss=Eval(Closed(A,"pi_1",0,-1500));
        Assert.Equal(StarterCustomerLifecycle.NotEligible,loss.RepeatEligibility);Assert.Contains("CONTRIBUTION_NOT_POSITIVE",loss.Reasons);
        Assert.Equal(StarterCustomerLifecycle.ProfitNotPositive,loss.Profitability);Assert.Empty(loss.HeldCandidates);
        var zero=Eval(Closed(A,"pi_1",0,0));
        Assert.Equal(StarterCustomerLifecycle.ProfitNotPositive,zero.Profitability);Assert.Equal(0,zero.CurrentContributionCents);
        var review=Eval(Paid(A,"pi_1") with{Closure=StarterCustomerLifecycle.ClosureReview});
        Assert.Equal(StarterCustomerLifecycle.NotEligible,review.RepeatEligibility);Assert.Contains("CLOSURE_REVIEW_REQUIRED",review.Reasons);
        Assert.Equal(0,review.ValidatedClosures);Assert.Null(review.CurrentContributionCents);
        var ok=Eval(Closed(A,"pi_1",0,6200));
        Assert.Equal(StarterCustomerLifecycle.Eligible,ok.RepeatEligibility);Assert.Single(ok.HeldCandidates);
        var held=Node(ok.HeldCandidates[0]);
        Assert.False((bool)held["offerCreated"]!);Assert.False((bool)held["recurring"]!);Assert.False((bool)held["paymentAuthorized"]!);
        // An open (unfulfilled) order has no contribution yet and is not counted as completed.
        var open=Eval(Closed(A,"pi_1",0,6200),Paid(A,"pi_2",fulfilled:false));
        Assert.Equal(6200,open.CurrentContributionCents);Assert.Contains("OPEN_ORDER_IN_PROGRESS",open.Reasons);
    }

    [Fact]
    public void A_known_non_positive_completed_order_is_never_hidden_by_a_positive_sum_or_an_unknown_order()
    {
        var mixed=Eval(Closed(A,"pi_1",0,9000),Closed(A,"pi_2",20,-1000));
        Assert.Equal(8000,mixed.CurrentContributionCents);Assert.Equal(1,mixed.NonPositiveCompletedOrders);
        Assert.Equal(StarterCustomerLifecycle.ProfitNotPositive,mixed.Profitability);Assert.Contains("CONTRIBUTION_NOT_POSITIVE",mixed.Reasons);
        Assert.Equal(StarterCustomerLifecycle.NotEligible,mixed.RepeatEligibility);Assert.Empty(mixed.HeldCandidates);
        var masked=Eval(Closed(A,"pi_1",0,-1000),Paid(A,"pi_2"));
        Assert.Null(masked.CurrentContributionCents);Assert.Equal(1,masked.NonPositiveCompletedOrders);
        Assert.Equal(StarterCustomerLifecycle.ProfitNotPositive,masked.Profitability);Assert.Contains("CONTRIBUTION_NOT_POSITIVE",masked.Reasons);
        var json=Project(Closed(A,"pi_1",0,9000),Closed(A,"pi_2",20,-1000),Closed(B,"pi_3",2,3000));
        Assert.Equal(1,(int?)json["sustainable_profitability"]!["non_positive_completed_orders"]);
        Assert.Equal(1,(int?)json["sustainable_profitability"]!["advertisers_not_positive"]);
        Assert.Equal(1,(int?)json["sustainable_profitability"]!["advertisers_positive"]);
        Assert.Equal(11000,(long?)json["sustainable_profitability"]!["current_contribution_usd_cents"]);
    }

    [Fact]
    public void A_validated_closure_on_an_open_order_is_inconsistent_and_never_counted_beyond_completed_orders()
    {
        var inconsistent=Paid(A,"pi_1",fulfilled:false) with{Closure=StarterCustomerLifecycle.ClosureValidated,CurrentContributionCents=6200,
            ClosedUtc=T0,PaymentReceiptUtc=T0};
        var v=Eval(inconsistent);
        Assert.Contains("CLOSURE_FULFILLMENT_INCONSISTENT",v.Reasons);Assert.Equal(StarterCustomerLifecycle.NotEligible,v.RepeatEligibility);
        Assert.Equal(0,v.ValidatedClosures);Assert.Equal(0,v.CompletedOrders);Assert.Null(v.CurrentContributionCents);Assert.Null(v.LastClosedUtc);
        Assert.Equal(StarterCustomerLifecycle.ProfitNoCompleted,v.Profitability);
        var p=Project(inconsistent)["sustainable_profitability"]!;
        Assert.Equal(0,(int?)p["completed_orders"]);Assert.Equal(0,(int?)p["validated_closures"]);Assert.Equal(1,(int?)p["closure_review_required"]);
    }

    [Fact]
    public void An_unresolved_payment_review_suppresses_candidates_and_nulls_exact_totals_even_for_an_attested_test_offer()
    {
        var review=new StarterCustomerLifecycle.OrderFact(B,true,false,false,null,null,Provenance:StarterOfferProvenance.Test,PaymentReview:true);
        var json=Project(Closed(A,"pi_1",0,6200),review);
        Assert.Equal("INCOMPLETE_REVIEW_REQUIRED",(string?)json["completeness"]);
        Assert.Null(json["totals"]!["paying_advertisers"]);Assert.Null(json["totals"]!["eligible_for_human_review"]);
        Assert.Null(json["sustainable_profitability"]!["current_contribution_usd_cents"]);
        var rows=json["advertisers"]!.AsArray();
        var b=rows.Single(x=>(string?)x!["advertiserId"]==B.ToString())!;
        Assert.Contains("PAYMENT_REVIEW_REQUIRED",b["reasons"]!.AsArray().Select(x=>(string?)x));
        Assert.Null(b["paidOrders"]);Assert.Null(b["profitability"]);Assert.Null(b["nonPositiveCompletedOrders"]);
        Assert.All(rows,x=>Assert.Equal(StarterCustomerLifecycle.Suppressed,(string?)x!["repeatEligibility"]));
        // Without the flag the same attested test offer is excluded and the ledger is complete.
        Assert.Equal("COMPLETE",(string?)Project(Closed(A,"pi_1",0,6200),review with{PaymentReview=false})["completeness"]);
        Assert.Equal(StarterCustomerLifecycle.Schema,(string?)json["schema"]);
        Assert.EndsWith("/v2",StarterCustomerLifecycle.Schema);
    }
}
