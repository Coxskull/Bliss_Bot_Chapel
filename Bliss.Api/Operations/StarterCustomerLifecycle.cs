namespace Bliss.Api.Operations;

// AGM-019-T11: historical customer value, repeat-order eligibility and held lifecycle
// proposals from existing validated Starter orders only. Read-only: no offer, message,
// subscription, price, payment or charge is created. Unknown values stay null.
// Every Starter order is a one-time USD 149 package: a repeat purchase is never recurring
// revenue, and Bliss has no subscription or contract ledger to measure recurring revenue from.
public static class StarterCustomerLifecycle
{
    public const string Schema="alpha.bliss-customer-lifecycle/v1";
    public const long StarterPriceCents=14900; // existing approved Starter price; no other price is invented

    // One validated offer. Paid = reconciled signed live receipt; Stripe = current reversal state
    // for paid orders (null when not read). MalformedOffer = an offer row of this advertiser that
    // could not be validated, so its history cannot be complete.
    public sealed record OrderFact(Guid AdvertiserId,bool Accepted,bool Paid,bool Fulfilled,string? PaymentIntentId,
        StarterLivePaymentReadback.CurrentState? Stripe,bool MalformedOffer=false);

    public const string Eligible="ELIGIBLE_FOR_HUMAN_REVIEW";
    public sealed record AdvertiserView(Guid AdvertiserId,int PaidOrders,int CompletedOrders,int OpenOrders,int RepeatOrders,
        long HistoricalGrossCents,long? CurrentRefundedCents,long? RealizedNetOfRefundsCents,string RepeatEligibility,string[] Reasons,
        object[] HeldProposals);

    private static bool Settled(StarterLivePaymentReadback.CurrentState? s)=>s is not null&&StarterLivePaymentReadback.DeliveryAllowed(s);
    // Refunded amount is known for every consistent read, including a disputed charge (T09
    // semantics); realized net is separately unknown while any dispute is open.
    private static bool Known(StarterLivePaymentReadback.CurrentState? s)=>s is not null&&s.RefundedCents is not null&&s.Status is StarterLivePaymentReadback.Settled
        or StarterLivePaymentReadback.PartiallyRefunded or StarterLivePaymentReadback.FullyRefunded or StarterLivePaymentReadback.Disputed;

    public static AdvertiserView Evaluate(Guid advertiserId,IReadOnlyList<OrderFact> orders)
    {
        var malformed=orders.Any(x=>x.MalformedOffer);
        var valid=orders.Where(x=>!x.MalformedOffer).ToArray();
        // One signed payment intent counts once.
        var paid=valid.Where(x=>x.Accepted&&x.Paid).GroupBy(x=>x.PaymentIntentId??"").ToArray();
        var duplicatePayment=paid.Any(g=>g.Key==""||g.Count()>1);
        var paidOrders=paid.Select(g=>g.First()).ToArray();
        var completed=paidOrders.Count(x=>x.Fulfilled);
        var open=valid.Count(x=>x.Accepted&&!(x.Paid&&x.Fulfilled));
        var gross=StarterPriceCents*paidOrders.Length;
        var allKnown=!malformed&&!duplicatePayment&&paidOrders.All(x=>Known(x.Stripe));
        long? refunded=allKnown?paidOrders.Sum(x=>x.Stripe!.RefundedCents!.Value):null;
        var anyDisputed=paidOrders.Any(x=>x.Stripe?.Status==StarterLivePaymentReadback.Disputed);
        long? net=refunded is long r&&!anyDisputed?gross-r:null;
        var reasons=new List<string>();
        if(malformed)reasons.Add("UNVALIDATED_OFFER_RECORD");
        if(duplicatePayment)reasons.Add("PAYMENT_LINK_REVIEW_REQUIRED");
        if(completed==0)reasons.Add("NO_COMPLETED_ORDER");
        if(open>0)reasons.Add("OPEN_ORDER_IN_PROGRESS");
        if(paidOrders.Any(x=>x.Stripe is not null&&x.Stripe.Status is StarterLivePaymentReadback.Disputed))reasons.Add("PAYMENT_DISPUTED");
        if(paidOrders.Any(x=>x.Stripe?.RefundedCents>0))reasons.Add("PAYMENT_REFUNDED");
        if(paidOrders.Any(x=>x.Stripe is null||x.Stripe.Status is StarterLivePaymentReadback.Unavailable or StarterLivePaymentReadback.Mismatch))
            reasons.Add("CURRENT_PAYMENT_STATUS_UNKNOWN");
        var eligible=reasons.Count==0&&paidOrders.All(x=>Settled(x.Stripe));
        var eligibility=eligible?Eligible:"NOT_ELIGIBLE";
        object[] proposals=eligible?
        [
            new{type="REPEAT_STARTER_PACKAGE",priceCents=StarterPriceCents,currency="USD",basis="EXISTING_APPROVED_STARTER_PRICE",
                status="HELD_FOR_HUMAN_REVIEW",offerCreated=false,messageSent=false,recurring=false}
        ]:[];
        return new(advertiserId,paidOrders.Length,completed,open,Math.Max(0,paidOrders.Length-1),gross,refunded,net,eligibility,
            reasons.ToArray(),proposals);
    }

    public static Dictionary<string,object?> Project(IReadOnlyList<OrderFact>? orders,bool ledgerComplete,DateTimeOffset generatedUtc,bool live,int maxRows=50)
    {
        if(orders is null)return new()
        {
            ["schema"]=Schema,["generated_utc"]=generatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'"),["environment"]=live?"live":"test",
            ["ledger_status"]="UNAVAILABLE",["completeness"]="UNAVAILABLE",["advertisers"]=null,["totals"]=null,
            ["recurring"]=Recurring(),["authority"]=Authority()
        };
        var views=orders.GroupBy(x=>x.AdvertiserId).OrderBy(g=>g.Key).Select(g=>Evaluate(g.Key,g.ToArray()))
            .Where(v=>v.PaidOrders>0||v.OpenOrders>0||v.Reasons.Contains("UNVALIDATED_OFFER_RECORD")).ToArray();
        var complete=ledgerComplete&&views.All(v=>!v.Reasons.Contains("UNVALIDATED_OFFER_RECORD")&&!v.Reasons.Contains("PAYMENT_LINK_REVIEW_REQUIRED"));
        var paying=views.Where(v=>v.PaidOrders>0).ToArray();
        var refundKnown=complete&&paying.All(v=>v.CurrentRefundedCents is not null);
        var disputed=paying.Any(v=>v.Reasons.Contains("PAYMENT_DISPUTED"));
        long? refunded=refundKnown?paying.Sum(v=>v.CurrentRefundedCents!.Value):null;
        return new()
        {
            ["schema"]=Schema,["generated_utc"]=generatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'"),["environment"]=live?"live":"test",
            ["ledger_status"]="CONNECTED",["completeness"]=complete?"COMPLETE":"INCOMPLETE_REVIEW_REQUIRED",
            ["totals"]=new Dictionary<string,object?>
            {
                ["paying_advertisers"]=complete?paying.Length:null,
                ["repeat_paying_advertisers"]=complete?paying.Count(v=>v.PaidOrders>1):null,
                ["first_orders"]=complete?paying.Length:null,
                ["repeat_one_time_orders"]=complete?paying.Sum(v=>v.RepeatOrders):null,
                ["historical_gross_usd_cents"]=complete?paying.Sum(v=>v.HistoricalGrossCents):null,
                ["repeat_one_time_gross_usd_cents"]=complete?StarterPriceCents*paying.Sum(v=>v.RepeatOrders):null,
                ["current_refunded_usd_cents"]=refunded,
                // Realized net of refunds; unknown while any dispute is open or any read is unknown.
                ["realized_net_of_refunds_usd_cents"]=refunded is long r&&!disputed?paying.Sum(v=>v.HistoricalGrossCents)-r:null,
                ["eligible_for_human_review"]=views.Count(v=>v.RepeatEligibility==Eligible),
                ["processor_fees_included"]=false
            },
            ["advertisers"]=views.Take(maxRows).ToArray(),
            ["advertisers_truncated"]=views.Length>maxRows,
            ["recurring"]=Recurring(),
            ["additional_services"]=new Dictionary<string,object?>{["status"]="NO_APPROVED_ADDITIONAL_SERVICE_CATALOG",["proposals"]=Array.Empty<object>()},
            ["predicted_lifetime_value_usd_cents"]=null,
            ["authority"]=Authority()
        };
    }

    private static Dictionary<string,object?> Recurring()=>new()
    {
        ["recurring_revenue_usd_cents"]=null,
        ["basis"]="NO_SUBSCRIPTION_OR_CONTRACT_LEDGER_IN_BLISS",
        ["starter_package_billing"]="ONE_TIME",
        ["repeat_purchases_are_recurring_revenue"]=false,
        ["renewal"]="NOT_APPLICABLE_ONE_TIME_PACKAGE"
    };
    private static Dictionary<string,bool> Authority()=>new()
    {
        ["offer"]=false,["message"]=false,["subscription"]=false,["payment"]=false,["outreach"]=false
    };
}
