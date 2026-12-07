using System.Text.Json.Serialization;

namespace Bliss.Api.Operations;

// AGM-019-T11: historical customer value, repeat-order eligibility and held lifecycle
// candidates from existing validated Starter orders only. Read-only: no offer, message,
// subscription, price, payment or charge is created. Unknown values stay null.
// Every Starter order is a one-time USD 149 package: a repeat purchase is never recurring
// revenue, and Bliss has no subscription or contract ledger to measure recurring revenue from.
// A held candidate is derived on each read; it is not a durable or approved offer, and it
// establishes neither manufacturing capacity nor cost or profit.
public static class StarterCustomerLifecycle
{
    public const string Schema="alpha.bliss-customer-lifecycle/v1";
    public const long StarterPriceCents=14900; // existing approved Starter price; no other price is invented
    public const string Eligible="ELIGIBLE_FOR_HUMAN_REVIEW",NotEligible="NOT_ELIGIBLE",Suppressed="SUPPRESSED_INCOMPLETE_LEDGER";

    // One offer row. Paid = reconciled signed live receipt; PaymentIntentId = its signed intent
    // (null when unresolved); Provenance = recorded attestation (LIVE_CUSTOMER, TEST_OR_FIXTURE or
    // null). MalformedOffer = the row could not be validated or its accepted binding disagrees.
    public sealed record OrderFact(Guid AdvertiserId,bool Accepted,bool Paid,bool Fulfilled,string? PaymentIntentId,
        StarterLivePaymentReadback.CurrentState? Stripe,bool MalformedOffer=false,string? Provenance=null,Guid? OfferId=null);

    // Production MVC JSON omits null properties (WhenWritingNull). Unknown must stay an explicit
    // null on the wire, so every nullable field of this DTO is pinned to always serialize.
    public sealed record AdvertiserView(Guid AdvertiserId,[property:JsonIgnore(Condition=JsonIgnoreCondition.Never)] int? PaidOrders,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.Never)] int? CompletedOrders,[property:JsonIgnore(Condition=JsonIgnoreCondition.Never)] int? OpenOrders,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.Never)] int? RepeatOrders,[property:JsonIgnore(Condition=JsonIgnoreCondition.Never)] long? HistoricalGrossCents,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.Never)] long? CurrentRefundedCents,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.Never)] long? RealizedNetOfRefundsCents,string RepeatEligibility,string[] Reasons,
        object[] HeldCandidates);

    // A signed payment intent may back exactly one order across all advertisers. Paid orders whose
    // intent is missing or claimed more than once are conflicts: no Stripe read, no exact figure.
    public static HashSet<string> UniqueIntents(IEnumerable<OrderFact> orders)
    {
        var paid=orders.Where(x=>!x.MalformedOffer&&x.Accepted&&x.Paid).ToArray();
        return paid.Where(x=>x.PaymentIntentId is not null).GroupBy(x=>x.PaymentIntentId!,StringComparer.Ordinal)
            .Where(g=>g.Count()==1).Select(g=>g.Key).ToHashSet(StringComparer.Ordinal);
    }

    // Refund amount is known for every consistent read, including a disputed charge (T09); the
    // realized net is separately unknown while a dispute is open.
    private static bool KnownRefund(StarterLivePaymentReadback.CurrentState? s)=>s is not null&&s.RefundedCents is long r&&r is >=0 and <=StarterPriceCents
        &&s.Status is StarterLivePaymentReadback.Settled or StarterLivePaymentReadback.PartiallyRefunded
            or StarterLivePaymentReadback.FullyRefunded or StarterLivePaymentReadback.Disputed;

    public static AdvertiserView Evaluate(Guid advertiserId,IReadOnlyList<OrderFact> orders,IReadOnlySet<string> uniqueIntents,bool ledgerComplete)
    {
        var reasons=new List<string>();
        if(orders.Any(x=>x.MalformedOffer))reasons.Add("UNVALIDATED_OFFER_RECORD");
        var valid=orders.Where(x=>!x.MalformedOffer&&x.Accepted).ToArray();
        var paid=valid.Where(x=>x.Paid).ToArray();
        if(paid.Any(x=>x.PaymentIntentId is null||!uniqueIntents.Contains(x.PaymentIntentId)))reasons.Add("PAYMENT_LINK_REVIEW_REQUIRED");
        // A signed live payment is real whatever was attested. Unpaid TEST_OR_FIXTURE offers are excluded;
        // an unpaid unattested offer cannot be classified, so open-order state is unknown.
        var unpaid=valid.Where(x=>!x.Paid).ToArray();
        if(unpaid.Any(x=>x.Provenance is null))reasons.Add("UNATTESTED_OFFER_CLASSIFICATION_UNKNOWN");
        var ambiguous=reasons.Count>0;
        int? paidCount=ambiguous?null:paid.Length;
        int? completed=ambiguous?null:paid.Count(x=>x.Fulfilled);
        int? open=ambiguous?null:paid.Count(x=>!x.Fulfilled)+unpaid.Count(x=>x.Provenance==StarterOfferProvenance.Live);
        long? gross=ambiguous?null:StarterPriceCents*paid.Length;
        var refundsKnown=!ambiguous&&paid.All(x=>KnownRefund(x.Stripe));
        long? refunded=refundsKnown?paid.Sum(x=>x.Stripe!.RefundedCents!.Value):null;
        var disputed=paid.Any(x=>x.Stripe?.Status==StarterLivePaymentReadback.Disputed);
        long? net=refunded is long r&&gross is long g&&!disputed?g-r:null;
        if(!ambiguous)
        {
            if(completed==0)reasons.Add("NO_COMPLETED_ORDER");
            if(open>0)reasons.Add("OPEN_ORDER_IN_PROGRESS");
            if(disputed)reasons.Add("PAYMENT_DISPUTED");
            if(paid.Any(x=>x.Stripe?.RefundedCents>0))reasons.Add("PAYMENT_REFUNDED");
            if(!refundsKnown)reasons.Add("CURRENT_PAYMENT_STATUS_UNKNOWN");
        }
        // No candidate from incomplete evidence: an incomplete ledger suppresses every candidate.
        var eligibility=!ledgerComplete?Suppressed
            :reasons.Count==0&&paid.All(x=>x.Stripe is not null&&StarterLivePaymentReadback.DeliveryAllowed(x.Stripe))?Eligible:NotEligible;
        object[] candidates=eligibility==Eligible?
        [
            new{type="REPEAT_STARTER_PACKAGE",priceCents=StarterPriceCents,currency="USD",basis="EXISTING_APPROVED_STARTER_PRICE",
                status="HELD_FOR_HUMAN_REVIEW",derivedOnRead=true,durableOffer=false,offerCreated=false,messageSent=false,recurring=false,
                manufacturingEstablished=false,paymentAuthorized=false}
        ]:[];
        return new(advertiserId,paidCount,completed,open,paidCount is int p?Math.Max(0,p-1):null,gross,refunded,net,eligibility,
            reasons.ToArray(),candidates);
    }

    public static Dictionary<string,object?> Project(IReadOnlyList<OrderFact>? orders,bool ledgerComplete,DateTimeOffset generatedUtc,bool live,int maxRows=50)
    {
        var result=new Dictionary<string,object?>
        {
            ["schema"]=Schema,["generated_utc"]=generatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'"),["environment"]=live?"live":"test"
        };
        if(orders is null)
        {
            result["ledger_status"]="UNAVAILABLE";result["completeness"]="UNAVAILABLE";result["advertisers"]=null;result["totals"]=null;
            result["recurring"]=Recurring();result["cost_and_profit"]=CostAndProfit();result["authority"]=Authority();
            return result;
        }
        var unique=UniqueIntents(orders);
        var groups=orders.GroupBy(x=>x.AdvertiserId).OrderBy(g=>g.Key).ToArray();
        var complete=ledgerComplete&&groups.All(g=>Evaluate(g.Key,g.ToArray(),unique,true).PaidOrders is not null);
        // Test/fixture-only advertisers (no paid order and no live open order) are not listed.
        var views=groups.Select(g=>Evaluate(g.Key,g.ToArray(),unique,complete))
            .Where(v=>v.PaidOrders is null or >0||v.OpenOrders is null or >0).ToArray();
        var paying=views.Where(v=>v.PaidOrders>0).ToArray();
        var refundKnown=complete&&paying.All(v=>v.CurrentRefundedCents is not null);
        var disputed=paying.Any(v=>v.Reasons.Contains("PAYMENT_DISPUTED"));
        long? gross=complete?paying.Sum(v=>v.HistoricalGrossCents!.Value):null;
        long? refunded=refundKnown?paying.Sum(v=>v.CurrentRefundedCents!.Value):null;
        result["ledger_status"]="CONNECTED";
        result["completeness"]=complete?"COMPLETE":"INCOMPLETE_REVIEW_REQUIRED";
        result["totals"]=new Dictionary<string,object?>
        {
            ["paying_advertisers"]=complete?paying.Length:null,
            ["repeat_paying_advertisers"]=complete?paying.Count(v=>v.PaidOrders>1):null,
            ["first_orders"]=complete?paying.Length:null,
            ["repeat_one_time_orders"]=complete?paying.Sum(v=>v.RepeatOrders!.Value):null,
            ["historical_gross_usd_cents"]=gross,
            ["repeat_one_time_gross_usd_cents"]=complete?StarterPriceCents*paying.Sum(v=>v.RepeatOrders!.Value):null,
            ["current_refunded_usd_cents"]=refunded,
            // Realized net of refunds; unknown while any dispute is open or any read is unknown.
            ["realized_net_of_refunds_usd_cents"]=refunded is long r&&gross is long g&&!disputed?g-r:null,
            ["eligible_for_human_review"]=complete?views.Count(v=>v.RepeatEligibility==Eligible):null,
            ["processor_fees_included"]=false
        };
        result["advertisers"]=views.Take(maxRows).ToArray();
        result["advertisers_truncated"]=views.Length>maxRows;
        result["recurring"]=Recurring();
        result["additional_services"]=new Dictionary<string,object?>{["status"]="NO_APPROVED_ADDITIONAL_SERVICE_CATALOG",["proposals"]=Array.Empty<object>()};
        result["predicted_lifetime_value_usd_cents"]=null;
        result["cost_and_profit"]=CostAndProfit();
        result["authority"]=Authority();
        return result;
    }

    private static Dictionary<string,object?> Recurring()=>new()
    {
        ["recurring_revenue_usd_cents"]=null,
        ["basis"]="NO_SUBSCRIPTION_OR_CONTRACT_LEDGER_IN_BLISS",
        ["starter_package_billing"]="ONE_TIME",
        ["repeat_purchases_are_recurring_revenue"]=false,
        ["renewal"]="NOT_APPLICABLE_ONE_TIME_PACKAGE"
    };
    // Per the Factory audit (Devin 7471800206): provider render cost is a per-order known zero, shared
    // compute is unmetered, processor fees are not read and custody capacity is finite. None of this
    // establishes a repeat customer's cost or profit, or that a held candidate can be manufactured.
    private static Dictionary<string,object?> CostAndProfit()=>new()
    {
        ["repeat_customer_cost"]="NOT_ESTABLISHED",
        ["compute_cost_usd_cents"]=null,["processor_fees_usd_cents"]=null,["profit_usd_cents"]=null,
        ["manufacturing_capacity"]="NOT_ESTABLISHED"
    };
    private static Dictionary<string,bool> Authority()=>new()
    {
        ["offer"]=false,["message"]=false,["subscription"]=false,["payment"]=false,["outreach"]=false
    };
}
