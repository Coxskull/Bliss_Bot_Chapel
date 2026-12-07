using System.Text.Json;

namespace Bliss.Api.Operations;

// AGM-019-T09: read-only profitability evidence for reconciled Starter orders.
// Bliss stays the only order, payment and cost ledger. Nothing here posts, refunds,
// charges or writes; unknown values stay null and are never presented as zero.
public static class StarterProfitability
{
    // ---- Payment-status completeness -------------------------------------------------
    // Every reconciled order must resolve to exactly one signed receipt. An unresolved,
    // malformed or duplicate link makes the set incomplete: exact totals become null and
    // only an explicitly labelled known subset is reported. Never conflated with empty.
    public sealed record LinkSet(IReadOnlyList<StarterStripeReceipt> Receipts,int EligibleReconciledOrders,int UnresolvedLinks,
        int DuplicateLinks,int MalformedOffers)
    {
        public bool Complete=>UnresolvedLinks==0&&DuplicateLinks==0&&MalformedOffers==0&&Receipts.Count==EligibleReconciledOrders;
    }
    public static LinkSet Collect(IEnumerable<StarterStripeReceipt?> reconciledLinks,int malformedOffers)
    {
        var receipts=new List<StarterStripeReceipt>();var intents=new HashSet<string>(StringComparer.Ordinal);
        int eligible=0,unresolved=0,duplicates=0;
        foreach(var receipt in reconciledLinks)
        {
            eligible++;
            if(receipt is null){unresolved++;continue;}
            // One signed payment intent counts once even if two orders claim it.
            if(!intents.Add(receipt.PaymentIntentId)){duplicates++;continue;}
            receipts.Add(receipt);
        }
        return new(receipts,eligible,unresolved,duplicates,malformedOffers);
    }

    public static Dictionary<string,object?> ProjectPaymentStatus(LinkSet links,IReadOnlyList<StarterLivePaymentReadback.CurrentState> states,
        DateTimeOffset observedUtc)
    {
        if(states.Count!=links.Receipts.Count)throw new ArgumentException("One current state per distinct receipt.");
        var known=StarterLivePaymentReadback.Summarize(states);
        var exact=links.Complete;
        return new()
        {
            ["schema"]="alpha.bliss-starter-payment-status/v2",
            ["currency"]="USD",["moneyUnit"]="cents",
            ["source"]="SIGNED_RECEIPTS_RECONCILED_AND_CURRENT_STRIPE_READ",
            ["observedUtc"]=observedUtc,
            ["completeness"]=exact?"COMPLETE":"INCOMPLETE_LINK_REVIEW_REQUIRED",
            ["eligibleReconciledOrders"]=links.EligibleReconciledOrders,
            ["distinctSignedReceipts"]=links.Receipts.Count,
            ["unresolvedLinks"]=links.UnresolvedLinks,["duplicateLinks"]=links.DuplicateLinks,["malformedOffers"]=links.MalformedOffers,
            ["status"]=new Dictionary<string,int>
            {
                ["settled"]=known.Settled,["partiallyRefunded"]=known.PartiallyRefunded,["fullyRefunded"]=known.FullyRefunded,
                ["disputed"]=known.Disputed,["unavailable"]=known.Unavailable,["mismatch"]=known.Mismatch
            },
            // Exact totals only for a complete link set; otherwise null, with the subset labelled below.
            ["historicalGrossCents"]=exact?known.GrossCents:null,
            ["currentRefundedCents"]=exact?known.RefundedCents:null,
            ["currentNetOfRefundsCents"]=exact?known.NetCents:null,
            ["knownSubset"]=exact?null:new Dictionary<string,object?>
            {
                ["basis"]="DISTINCT_RESOLVED_RECEIPTS_ONLY_NOT_A_TOTAL",
                ["orders"]=known.Orders,["historicalGrossCents"]=known.GrossCents,
                ["currentRefundedCents"]=known.RefundedCents,["currentNetOfRefundsCents"]=known.NetCents
            },
            ["processorFeesIncluded"]=false,["closureReportedRefundCostsIncluded"]=false,["ledgerPosted"]=false,
            ["authority"]=new Dictionary<string,bool>{["payment"]=false,["refund"]=false,["outreach"]=false,["fulfillment"]=false}
        };
    }

    // ---- Factory video production cost receipt (Devin contract, PR #510) -------------
    public const string CostSchema="alpha.henry-ford.starter-video-production-cost/v1";
    public const string Verified="VERIFIED",NoRender="NO_RENDER_AUTHORIZED",CostUnavailable="UNAVAILABLE",CostMismatch="MISMATCH";
    public static readonly string[] CostExcludes=["SOURCE_ARTWORK_GENERATION","PAYMENT_PROCESSING_FEES","LABOR","REFUNDS_AND_DISPUTES"];
    private static readonly string[] CostKeys=["schema","manifestSha256","order","scope","excludes","state","authorizationId","authorizationSha256",
        "renderId","renderAttempts","authorizedAt","startedAt","finishedAt","provider","compute","revenue","release","delivery"];
    // Known provider cost (local FFmpeg, zero calls) versus unknown shared compute (always null).
    public sealed record FactoryCost(string Status,string? State,long? ProviderCostMicroUsd,int? RenderAttempts,int? WallMilliseconds)
    {
        public long? ComputeCostMicroUsd=>null;
    }
    public static FactoryCost NotRendered=>new(NoRender,null,0,0,null);
    public static FactoryCost Unknown=>new(CostUnavailable,null,null,null,null);
    private static bool ExactKeys(JsonElement o,IReadOnlyCollection<string> keys)=>o.ValueKind==JsonValueKind.Object
        &&o.EnumerateObject().Count()==keys.Count&&keys.All(k=>o.TryGetProperty(k,out _));
    private static string? Str(JsonElement o,string k)=>o.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    private static bool Null(JsonElement o,string k)=>o.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Null;
    private static bool SameGuid(string? value,Guid expected)=>Guid.TryParseExact(value,"D",out var g)&&g==expected;
    private static bool Iso(JsonElement o,string k)=>Null(o,k)||Str(o,k) is string s&&DateTimeOffset.TryParse(s,System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AssumeUniversal,out _);

    // Binds the receipt to Bliss's own recorded authorization: manifest, every order
    // identifier, authorization id and digest. Anything else is MISMATCH, never a cost.
    public static FactoryCost ValidateCost(StarterVideoRenderAuthorization.Authorization a,JsonElement r)
    {
        var mismatch=new FactoryCost(CostMismatch,null,null,null,null);
        try
        {
            if(!ExactKeys(r,CostKeys)||Str(r,"schema")!=CostSchema||Str(r,"manifestSha256")!=a.ManifestSha256
                ||Str(r,"scope")!="FACTORY_VIDEO_RENDER_ONLY"||Str(r,"revenue")!="NOT_RECORDED_IN_FACTORY"
                ||Str(r,"release")!="HELD"||Str(r,"delivery")!="NOT_SENT")return mismatch;
            var order=r.GetProperty("order");
            if(!ExactKeys(order,["offerId","campaignId","workspaceId","reconciliationId"])||!SameGuid(Str(order,"offerId"),a.OfferId)
                ||!SameGuid(Str(order,"campaignId"),a.CampaignId)||!SameGuid(Str(order,"workspaceId"),a.WorkspaceId)
                ||!SameGuid(Str(order,"reconciliationId"),a.ReconciliationId))return mismatch;
            var excludes=r.GetProperty("excludes");
            if(excludes.ValueKind!=JsonValueKind.Array||!excludes.EnumerateArray().Select(x=>x.ValueKind==JsonValueKind.String?x.GetString():null)
                .SequenceEqual(CostExcludes))return mismatch;
            var state=Str(r,"state");
            if(state is not ("SOURCE_HELD" or "RENDER_QUEUED" or "RENDER_FAILED" or "RENDERED"))return mismatch;
            var dispatched=state!="SOURCE_HELD";
            if(dispatched)
            {
                if(!SameGuid(Str(r,"authorizationId"),a.AuthorizationId)||Str(r,"authorizationSha256")!=StarterVideoRenderAuthorization.Digest(a)
                    ||!Guid.TryParseExact(Str(r,"renderId"),"D",out var renderId)||renderId==Guid.Empty)return mismatch;
            }
            else if(!Null(r,"authorizationId")||!Null(r,"authorizationSha256")||!Null(r,"renderId"))return mismatch;
            int? attempts=null;
            var attemptsValue=r.GetProperty("renderAttempts");
            if(attemptsValue.ValueKind==JsonValueKind.Number&&attemptsValue.TryGetInt32(out var n)&&n is 0 or 1)attempts=n;
            else if(attemptsValue.ValueKind!=JsonValueKind.Null)return mismatch;
            if(state=="RENDERED"&&attempts!=1||state=="SOURCE_HELD"&&attempts!=0)return mismatch;
            if(!Iso(r,"authorizedAt")||!Iso(r,"startedAt")||!Iso(r,"finishedAt"))return mismatch;
            var provider=r.GetProperty("provider");var compute=r.GetProperty("compute");
            if(!ExactKeys(provider,["calls","costMicroUsd","basis"])||!provider.GetProperty("calls").TryGetInt64(out var calls)||calls!=0
                ||!provider.GetProperty("costMicroUsd").TryGetInt64(out var providerCost)||providerCost!=0
                ||Str(provider,"basis")!=StarterVideoRenderAuthorization.CostBasis)return mismatch;
            if(!ExactKeys(compute,["wallMilliseconds","wallBasis","costMicroUsd","basis"])||!Null(compute,"costMicroUsd")
                ||Str(compute,"wallBasis")!="START_MARKER_TO_FINISH_RECORD_END_TO_END_NOT_A_COST"
                ||Str(compute,"basis")!="SHARED_SERVICE_NOT_METERED_PER_RENDER")return mismatch;
            int? wall=null;var wallValue=compute.GetProperty("wallMilliseconds");
            if(wallValue.ValueKind==JsonValueKind.Number&&wallValue.TryGetInt32(out var w)&&w>=0)wall=w;
            else if(wallValue.ValueKind!=JsonValueKind.Null)return mismatch;
            // Wall time is end-to-end evidence only, present only with one proven renderer invocation.
            if(attempts!=1&&wall is not null)return mismatch;
            return new(Verified,state,0,attempts,wall);
        }
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException){return mismatch;}
    }

    // ---- Current contribution per closed order ---------------------------------------
    // The operator closure snapshot is the cost source. Its operator-reported refund cost
    // is replaced (not added to) by Stripe's current refunded amount, so a refund is never
    // counted twice. The Factory receipt is verification evidence with a known zero
    // provider cost; shared compute is unmetered, so the result is labelled "before
    // unmetered compute" and is never net profit. Disputed or unverified inputs give null.
    public const string ContributionBasis="CURRENT_STRIPE_REFUNDS_OPERATOR_COSTS_BEFORE_UNMETERED_COMPUTE";
    public static long? CurrentContribution(StarterOrderCompletion.Snapshot snapshot,StarterLivePaymentReadback.CurrentState stripe,FactoryCost factory)
    {
        if(stripe.Status is not (StarterLivePaymentReadback.Settled or StarterLivePaymentReadback.PartiallyRefunded or StarterLivePaymentReadback.FullyRefunded)
            ||stripe.RefundedCents is not long refunded)return null;
        if(factory.Status is not (Verified or NoRender)||factory.ProviderCostMicroUsd!=0)return null;
        return snapshot.ContributionCents+snapshot.Costs.RefundCents-refunded;
    }
    // Explicit null on the wire despite the production WhenWritingNull policy.
    public sealed record CurrentTotal(string CountryCode,int ClosedOrderSnapshots,int CurrentKnown,int CurrentUnknown,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.Never)] long? CurrentContributionCents);
    public static CurrentTotal[] AggregateCurrent(IEnumerable<(StarterOrderCompletion.Snapshot Snapshot,long? Current)> rows)
    {
        var all=rows.ToArray();
        return new[]{"ES","PT","RO","LT","CO","DO","PH","MY","UNATTRIBUTED"}.Select(code=>
        {
            var selected=all.Where(x=>(x.Snapshot.CountryCode??"UNATTRIBUTED")==code).ToArray();
            var unknown=selected.Count(x=>x.Current is null);
            return new CurrentTotal(code,selected.Length,selected.Length-unknown,unknown,unknown==0?selected.Sum(x=>x.Current!.Value):null);
        }).ToArray();
    }

    // ---- Current closure section (country closure report) ------------------------------
    // One entry per validated closure snapshot. Stripe evidence completeness is tracked
    // separately from contribution availability. Duplicate closure identities or payment
    // intents, skipped candidate rows, unresolved receipts or any unknown contribution make
    // the exact totals null; a clearly labelled known subset over distinct closures remains.
    public sealed record ClosureEvidence(StarterOrderCompletion.Snapshot Snapshot,string? PaymentIntentId,
        StarterLivePaymentReadback.CurrentState Stripe,FactoryCost Factory);
    private static bool StripeVerified(StarterLivePaymentReadback.CurrentState s)=>s.Status is StarterLivePaymentReadback.Settled
        or StarterLivePaymentReadback.PartiallyRefunded or StarterLivePaymentReadback.FullyRefunded or StarterLivePaymentReadback.Disputed;
    public static Dictionary<string,object?> ProjectCurrentClosure(int candidateRows,IReadOnlyList<ClosureEvidence> items,DateTimeOffset observedUtc)
    {
        var offers=new HashSet<Guid>();var intents=new HashSet<string>(StringComparer.Ordinal);
        var distinct=new List<ClosureEvidence>();int duplicateClosures=0,duplicateIntents=0;
        foreach(var item in items)
        {
            if(!offers.Add(item.Snapshot.OfferId)){duplicateClosures++;continue;}
            if(item.PaymentIntentId is not null&&!intents.Add(item.PaymentIntentId)){duplicateIntents++;continue;}
            distinct.Add(item);
        }
        var skipped=candidateRows-items.Count;
        var unresolved=distinct.Count(x=>x.PaymentIntentId is null);
        var verified=distinct.Count(x=>x.PaymentIntentId is not null&&StripeVerified(x.Stripe));
        var stripeComplete=skipped==0&&duplicateClosures==0&&duplicateIntents==0&&unresolved==0&&verified==distinct.Count;
        var evaluated=distinct.Select(x=>(x.Snapshot,Current:x.PaymentIntentId is null?null:CurrentContribution(x.Snapshot,x.Stripe,x.Factory))).ToArray();
        var unknown=evaluated.Count(x=>x.Current is null);
        var exact=stripeComplete&&unknown==0;
        long? KnownSum()=>evaluated.Where(x=>x.Current is not null).Sum(x=>x.Current!.Value);
        return new()
        {
            ["basis"]=ContributionBasis,["observedUtc"]=observedUtc,
            ["completeness"]=exact?"COMPLETE":"INCOMPLETE_REVIEW_REQUIRED",
            ["candidateClosureRows"]=candidateRows,["skippedCandidateRows"]=skipped,["distinctClosures"]=distinct.Count,
            ["duplicateClosures"]=duplicateClosures,["duplicatePaymentIntents"]=duplicateIntents,["unresolvedReceipts"]=unresolved,
            ["stripe"]=new Dictionary<string,int>
            {
                ["verified"]=verified,["disputed"]=distinct.Count(x=>x.PaymentIntentId is not null&&x.Stripe.Status==StarterLivePaymentReadback.Disputed),
                ["unavailable"]=distinct.Count(x=>x.PaymentIntentId is not null&&x.Stripe.Status==StarterLivePaymentReadback.Unavailable),
                ["mismatch"]=distinct.Count(x=>x.PaymentIntentId is not null&&x.Stripe.Status==StarterLivePaymentReadback.Mismatch)
            },
            ["currentStripeStatusVerified"]=stripeComplete,
            ["contributionKnown"]=evaluated.Length-unknown,["contributionUnknown"]=unknown,
            ["currentContributionCents"]=exact?KnownSum():null,
            ["countries"]=exact?AggregateCurrent(evaluated):null,
            ["knownSubset"]=exact?null:new Dictionary<string,object?>
            {
                ["basis"]="DISTINCT_CLOSURES_WITH_KNOWN_CURRENT_CONTRIBUTION_ONLY_NOT_A_TOTAL",
                ["closures"]=evaluated.Length-unknown,["currentContributionCents"]=KnownSum(),
                ["countries"]=AggregateCurrent(evaluated.Where(x=>x.Current is not null))
            },
            ["operatorRefundCostReplacedByStripeRefund"]=true,["computeCostKnown"]=false,
            ["processorFeeSource"]="OPERATOR_REPORTED",["netProfit"]=null
        };
    }
}
