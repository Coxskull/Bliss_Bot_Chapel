using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Bliss.Api.Operations;

// Existing restricted Stripe key only, no payment mutation and no PII returned.
// Payer identity requires separate authoritative order evidence; a public quote
// reference or an email from Stripe alone does not prove who accepted the order.
public sealed class StarterLivePaymentReadback(HttpClient client, IConfiguration config)
{
    public const string Merchant = "acct_1UOn7hH6XjUXn6bh";
    public const string Price = "price_1UfWONH6XjUXn6bhPYLJNax5";
    public const string Product = "prod_VguCvW3SA1yQUM";
    public sealed record Evidence(bool Verified, string Status, DateTimeOffset? VerifiedAt, bool PayerMatched = false);
    private static Evidence Refused => new(false,"REFUSED_OR_UNAVAILABLE",null);
    private static bool Id(string? value,string prefix) => value is not null && value.Length <= 128
        && value.StartsWith(prefix,StringComparison.Ordinal) && Regex.IsMatch(value[prefix.Length..],"^[A-Za-z0-9_]+$");
    private static string? S(JsonElement x,string key) => x.ValueKind==JsonValueKind.Object && x.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String ? v.GetString():null;
    private static bool B(JsonElement x,string key,bool expected) => x.ValueKind==JsonValueKind.Object && x.TryGetProperty(key,out var v)
        && v.ValueKind==(expected?JsonValueKind.True:JsonValueKind.False);
    private static bool N(JsonElement x,string key,long expected) => x.ValueKind==JsonValueKind.Object && x.TryGetProperty(key,out var v)
        && v.ValueKind==JsonValueKind.Number && v.TryGetInt64(out var n) && n==expected;
    // Shared configuration readiness: the same check Read and ReadMerchantAsync apply.
    // Configuration only; it is not provider connectivity or merchant verification.
    public static bool RestrictedReadConfigured(IConfiguration config)
    {
        var key=config["ALPHA_STRIPE_RESTRICTED_READ_KEY"];
        return !string.IsNullOrEmpty(key)&&key.StartsWith("rk_live_",StringComparison.Ordinal)&&key.Length>=20;
    }
    public async Task<Evidence> Read(StarterStripeReceipt receipt,CancellationToken ct,string? verifiedEmail=null)
    {
        if(!RestrictedReadConfigured(config))return new(false,"RESTRICTED_READ_NOT_CONFIGURED",null);
        var key=config["ALPHA_STRIPE_RESTRICTED_READ_KEY"]!;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return await Verify(receipt,(path,token)=>ReadJson(path,key,token),timeout.Token,verifiedEmail);
    }

    // Assignment #15: merchant connectivity is not a payment or revenue receipt.
    // Reuse the existing restricted key, injected HTTP client and fixed account route.
    public sealed record MerchantObservation(string Source,string Resource,DateTimeOffset ObservedAtUtc,
        string Status,string Reason,bool? MerchantVerified,string EvidenceSha256);
    private static MerchantObservation MerchantResult(string status,string reason,bool? verified)
    {
        var observedAtUtc=DateTimeOffset.UtcNow;
        const string source="stripe",resource="alpha-starter-live-merchant";
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new{source,resource,observedAtUtc,status,reason,merchantVerified=verified});
        return new(source,resource,observedAtUtc,status,reason,verified,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());
    }
    public async Task<MerchantObservation> ReadMerchantAsync(CancellationToken ct)
    {
        if(!RestrictedReadConfigured(config))return MerchantResult("UNAVAILABLE","RESTRICTED_READ_NOT_CONFIGURED",null);
        var key=config["ALPHA_STRIPE_RESTRICTED_READ_KEY"]!;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var account=await ReadJson("/v1/account",key,timeout.Token);
            return IsExpectedMerchant(account)
                ? MerchantResult("OK","MERCHANT_IDENTITY_VERIFIED_NOT_PAYMENT",true)
                : MerchantResult("FORBIDDEN","MERCHANT_MISMATCH",false);
        }
        catch(HttpRequestException ex) when(ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {return MerchantResult("FORBIDDEN","PROVIDER_ACCESS_DENIED",null);}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested)
        {return MerchantResult("ERROR","PROVIDER_TIMEOUT",null);}
        catch(Exception ex) when(ex is HttpRequestException or IOException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {return MerchantResult("ERROR","PROVIDER_READ_FAILED",null);}
    }
    public static bool IsExpectedMerchant(JsonElement account)=>
        S(account,"object")=="account"&&S(account,"id")==Merchant&&S(account,"country")=="US"&&S(account,"default_currency")=="usd";

    private async Task<JsonElement> ReadJson(string path,string key,CancellationToken token)
    {
            using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.stripe.com"+path);
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
            response.EnsureSuccessStatusCode();
            await using var stream=await response.Content.ReadAsStreamAsync(token);
            using var buffer=new MemoryStream();var chunk=new byte[8192];
            while(true){var count=await stream.ReadAsync(chunk.AsMemory(),token);if(count==0)break;
                if(buffer.Length+count>256*1024)throw new InvalidDataException("Stripe response limit");
                buffer.Write(chunk,0,count);}
            using var doc=JsonDocument.Parse(buffer.ToArray(),new JsonDocumentOptions{MaxDepth=32});
            return doc.RootElement.Clone();
    }
    // AGM-019-T09: post-reconciliation reversal state. Read-only GETs with the existing
    // restricted key; a refund or dispute after release must not leave a paid order
    // looking settled. Unknown stays unknown: any failed or inconsistent read is
    // UNAVAILABLE or MISMATCH with null amounts, never zero.
    public const string Settled="SETTLED_NO_REVERSAL",PartiallyRefunded="PARTIALLY_REFUNDED",
        FullyRefunded="FULLY_REFUNDED",Disputed="DISPUTED",Unavailable="UNAVAILABLE",Mismatch="MISMATCH";
    public sealed record CurrentState(string Status,long? RefundedCents,bool? Disputed,DateTimeOffset? ObservedAt);
    public async Task<CurrentState> ReadCurrent(StarterStripeReceipt receipt,CancellationToken ct)
    {
        if(!RestrictedReadConfigured(config))return new(Unavailable,null,null,null);
        var key=config["ALPHA_STRIPE_RESTRICTED_READ_KEY"]!;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return await Current(receipt,(path,token)=>ReadJson(path,key,token),timeout.Token);
    }
    public static async Task<CurrentState> Current(StarterStripeReceipt receipt,Func<string,CancellationToken,Task<JsonElement>> read,CancellationToken ct)
    {
        CurrentState mismatch=new(Mismatch,null,null,null);
        if(!Id(receipt.PaymentIntentId,"pi_")||receipt.AmountCents!=14900||receipt.Currency!="usd")return mismatch;
        try
        {
            if(!IsExpectedMerchant(await read("/v1/account",ct)))return mismatch;
            var intent=await read("/v1/payment_intents/"+receipt.PaymentIntentId,ct);var chargeId=S(intent,"latest_charge");
            if(S(intent,"id")!=receipt.PaymentIntentId||!B(intent,"livemode",true)||S(intent,"status")!="succeeded"
                ||S(intent,"currency")!="usd"||!N(intent,"amount_received",14900)||!Id(chargeId,"ch_"))return mismatch;
            var charge=await read("/v1/charges/"+chargeId,ct);
            if(S(charge,"id")!=chargeId||!B(charge,"livemode",true)||S(charge,"payment_intent")!=receipt.PaymentIntentId
                ||S(charge,"currency")!="usd"||!N(charge,"amount",14900)||!N(charge,"amount_captured",14900)
                ||!B(charge,"paid",true)||!B(charge,"captured",true)
                ||!charge.TryGetProperty("amount_refunded",out var refundedValue)||refundedValue.ValueKind!=JsonValueKind.Number
                ||!refundedValue.TryGetInt64(out var refunded)||refunded<0||refunded>14900
                ||!charge.TryGetProperty("refunded",out var fullValue)||fullValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                ||!charge.TryGetProperty("disputed",out var disputedValue)||disputedValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return mismatch;
            var full=fullValue.ValueKind==JsonValueKind.True;var disputed=disputedValue.ValueKind==JsonValueKind.True;
            if(full!=(refunded==14900))return mismatch; // Stripe sets refunded only when fully refunded.
            var status=disputed?Disputed:refunded==14900?FullyRefunded:refunded>0?PartiallyRefunded:Settled;
            return new(status,refunded,disputed,DateTimeOffset.UtcNow);
        }
        catch(Exception ex) when(ex is HttpRequestException or IOException or JsonException or InvalidOperationException or InvalidDataException
            or FormatException or OperationCanceledException)
        {return new(Unavailable,null,null,null);}
    }
    // AGM-019-T10: customer delivery is released only while the payment is settled with no
    // refund or dispute. Partial refunds, disputes, unavailable or inconsistent reads hold.
    public const string DeliveryHeldMessage="Delivery is on hold while payment status is reviewed. Contact ALPHA support.";
    public static bool DeliveryAllowed(CurrentState state)=>state.Status==Settled&&state.RefundedCents==0&&state.Disputed==false;
    public sealed record Reversals(int Orders,int Settled,int PartiallyRefunded,int FullyRefunded,int Disputed,int Unavailable,int Mismatch,
        long? GrossCents,long? RefundedCents,long? NetCents);
    // Refunded total is exact only when every reconciled order was read consistently.
    // Net is additionally unknown while any order is disputed: the dispute amount and
    // outcome are not settled facts. Gross is the historical reconciled amount only.
    public static Reversals Summarize(IReadOnlyCollection<CurrentState> states)
    {
        int Count(string s)=>states.Count(x=>x.Status==s);
        var complete=states.All(x=>x.Status is not (Unavailable or Mismatch));
        long? refunded=complete?states.Sum(x=>x.RefundedCents!.Value):null;
        long? net=refunded is long r&&Count(Disputed)==0?14900L*states.Count-r:null;
        return new(states.Count,Count(Settled),Count(PartiallyRefunded),Count(FullyRefunded),Count(Disputed),Count(Unavailable),Count(Mismatch),
            14900L*states.Count,refunded,net);
    }
    public static async Task<Evidence> Verify(StarterStripeReceipt receipt,Func<string,CancellationToken,Task<JsonElement>> read,CancellationToken ct,string? verifiedEmail=null)
    {
        if(!Id(receipt.SessionId,"cs_live_")||!Id(receipt.PaymentIntentId,"pi_")||receipt.AmountCents!=14900||receipt.Currency!="usd"
            ||string.IsNullOrEmpty(receipt.QuoteReference)||!Guid.TryParse(receipt.QuoteReference,out _))return Refused;
        try
        {
            var account=await read("/v1/account",ct);
            if(!IsExpectedMerchant(account))return Refused;
            var session=await read("/v1/checkout/sessions/"+receipt.SessionId,ct);
            if(S(session,"object")!="checkout.session"||S(session,"id")!=receipt.SessionId||!B(session,"livemode",true)
                ||S(session,"payment_link")!=StarterStripeReceipt.PaymentLinkId||S(session,"client_reference_id")!=receipt.QuoteReference
                ||S(session,"mode")!="payment"||S(session,"status")!="complete"||S(session,"payment_status")!="paid"
                ||S(session,"currency")!="usd"||!N(session,"amount_total",14900)||!N(session,"amount_subtotal",14900)
                ||S(session,"payment_intent")!=receipt.PaymentIntentId)return Refused;
            var payerMatched=verifiedEmail is not null && session.TryGetProperty("customer_details",out var customer)
                && StarterPayerEvidence.EmailMatches(verifiedEmail,S(customer,"email"));
            var items=await read("/v1/checkout/sessions/"+receipt.SessionId+"/line_items?limit=2",ct);
            if(!B(items,"has_more",false)||!items.TryGetProperty("data",out var data)||data.ValueKind!=JsonValueKind.Array||data.GetArrayLength()!=1)return Refused;
            var item=data[0];
            if(!N(item,"quantity",1)||!N(item,"amount_subtotal",14900)||!N(item,"amount_total",14900)
                ||!N(item,"amount_discount",0)||!N(item,"amount_tax",0)||S(item,"currency")!="usd"
                ||!item.TryGetProperty("price",out var price)||S(price,"id")!=Price||S(price,"product")!=Product||!N(price,"unit_amount",14900))return Refused;
            var intent=await read("/v1/payment_intents/"+receipt.PaymentIntentId,ct);var chargeId=S(intent,"latest_charge");
            if(S(intent,"id")!=receipt.PaymentIntentId||!B(intent,"livemode",true)||S(intent,"status")!="succeeded"
                ||S(intent,"currency")!="usd"||!N(intent,"amount_received",14900)||!Id(chargeId,"ch_"))return Refused;
            var charge=await read("/v1/charges/"+chargeId,ct);
            if(S(charge,"id")!=chargeId||!B(charge,"livemode",true)||S(charge,"payment_intent")!=receipt.PaymentIntentId
                ||S(charge,"currency")!="usd"||!N(charge,"amount",14900)||!N(charge,"amount_captured",14900)
                ||S(charge,"status")!="succeeded"||!B(charge,"paid",true)||!B(charge,"captured",true)
                ||!B(charge,"refunded",false)||!N(charge,"amount_refunded",0)||!B(charge,"disputed",false))return Refused;
            return new(true,"MERCHANT_TRANSACTION_VERIFIED_AT_READ_TIME",DateTimeOffset.UtcNow,payerMatched);
        }
        catch(Exception ex) when(ex is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {return Refused;}
    }
}
