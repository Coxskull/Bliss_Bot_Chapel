using System.Text.Json;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;
public sealed class StarterLivePaymentReadbackTests
{
    [Fact]
    public void Payer_match_requires_unique_authenticated_verified_email_and_never_stores_email()
    {
        var identity=new System.Security.Claims.ClaimsIdentity(new[]{
            new System.Security.Claims.Claim("email","Buyer@example.test"),
            new System.Security.Claims.Claim("email_verified","true")},"fixture");
        var principal=new System.Security.Claims.ClaimsPrincipal(identity);
        Assert.Equal("buyer@example.test",StarterPayerEvidence.VerifiedEmail(principal));
        Assert.True(StarterPayerEvidence.EmailMatches(StarterPayerEvidence.VerifiedEmail(principal)," BUYER@example.test "));
        Assert.False(StarterPayerEvidence.EmailMatches("buyer@example.test","different@example.test"));
        identity.AddClaim(new System.Security.Claims.Claim("email","different@example.test"));
        Assert.Null(StarterPayerEvidence.VerifiedEmail(principal));
        var receipt=new StarterStripeReceipt("evt_fixture","cs_live_fixture","pi_fixture",Guid.NewGuid().ToString("N"),14900,"usd","checkout.session.completed");
        var detail=StarterPayerEvidence.Detail(Guid.NewGuid(),Guid.NewGuid(),receipt);
        Assert.DoesNotContain("@",detail);Assert.DoesNotContain(receipt.SessionId,detail);
    }
    [Theory]
    [InlineData("none",true)]
    [InlineData("merchant",false)]
    [InlineData("session",false)]
    [InlineData("product",false)]
    [InlineData("tax",false)]
    [InlineData("discount",false)]
    [InlineData("offsetting_tax_discount",false)]
    [InlineData("subtotal",false)]
    [InlineData("refund",false)]
    [InlineData("dispute",false)]
    public async Task Exact_live_payment_is_read_only_and_refuses_mismatch(string fault,bool expected)
    {
        const string reference="11111111111111111111111111111111";
        var receipt=new StarterStripeReceipt("evt_fixture","cs_live_fixture","pi_fixture",reference,14900,"usd","checkout.session.completed");
        var paths=new List<string>();
        Task<JsonElement> Read(string path,CancellationToken _)
        {
            paths.Add(path);
            object result=path switch
            {
                "/v1/account"=>new { @object="account",id=fault=="merchant"?"acct_wrong":StarterLivePaymentReadback.Merchant,country="US",default_currency="usd" },
                "/v1/checkout/sessions/cs_live_fixture"=>new { @object="checkout.session",id=receipt.SessionId,livemode=true,payment_link=StarterStripeReceipt.PaymentLinkId,
                    client_reference_id=reference,mode="payment",status="complete",payment_status="paid",currency="usd",amount_total=14900,amount_subtotal=14900,
                    payment_intent=fault=="session"?"pi_other":receipt.PaymentIntentId,customer_details=new {email="buyer@example.test"} },
                "/v1/checkout/sessions/cs_live_fixture/line_items?limit=2"=>new {has_more=false,data=new[]{new {quantity=1,amount_total=14900,amount_subtotal=fault=="subtotal"?14800:14900,amount_tax=fault is "tax" or "offsetting_tax_discount"?100:0,amount_discount=fault is "discount" or "offsetting_tax_discount"?100:0,currency="usd",price=new {id=StarterLivePaymentReadback.Price,product=fault=="product"?"prod_wrong":StarterLivePaymentReadback.Product,unit_amount=14900}}}},
                "/v1/payment_intents/pi_fixture"=>new {id=receipt.PaymentIntentId,livemode=true,status="succeeded",currency="usd",amount_received=14900,latest_charge="ch_fixture"},
                "/v1/charges/ch_fixture"=>new {id="ch_fixture",livemode=true,payment_intent=receipt.PaymentIntentId,currency="usd",amount=14900,amount_captured=14900,status="succeeded",paid=true,captured=true,refunded=fault=="refund",amount_refunded=fault=="refund"?100:0,disputed=fault=="dispute"},
                _=>throw new InvalidOperationException("Unexpected path")
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }
        var evidence=await StarterLivePaymentReadback.Verify(receipt,Read,CancellationToken.None,"BUYER@example.test");
        Assert.Equal(expected,evidence.Verified);
        Assert.Equal(expected,evidence.PayerMatched);
        Assert.Equal(expected,evidence.VerifiedAt.HasValue);
        if(expected)Assert.Equal(5,paths.Count);
    }
    [Theory]
    [InlineData("acct_1UOn7hH6XjUXn6bh",true)]
    [InlineData("acct_wrong",false)]
    public void Merchant_inspection_reuses_the_exact_expected_account_guard(string id,bool expected)
    {
        var account=JsonSerializer.SerializeToElement(new{@object="account",id,country="US",default_currency="usd",email="private@example.test"});
        Assert.Equal(expected,StarterLivePaymentReadback.IsExpectedMerchant(account));
    }
    [Fact]
    public async Task Merchant_inspection_without_restricted_key_reports_unknown_without_network()
    {
        using var client=new HttpClient(new NoNetworkHandler());
        var config=new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var result=await new StarterLivePaymentReadback(client,config).ReadMerchantAsync(CancellationToken.None);
        Assert.Equal("UNAVAILABLE",result.Status);
        Assert.Null(result.MerchantVerified);
        Assert.Equal(64,result.EvidenceSha256.Length);
    }
    [Theory]
    [InlineData("none","SETTLED_NO_REVERSAL",0L)]
    [InlineData("partial","PARTIALLY_REFUNDED",4900L)]
    [InlineData("full","FULLY_REFUNDED",14900L)]
    [InlineData("dispute","DISPUTED",0L)]
    [InlineData("merchant","MISMATCH",null)]
    [InlineData("intent","MISMATCH",null)]
    [InlineData("charge_amount","MISMATCH",null)]
    [InlineData("refund_flag_inconsistent","MISMATCH",null)]
    [InlineData("refund_over","MISMATCH",null)]
    [InlineData("missing_refund","MISMATCH",null)]
    [InlineData("network","UNAVAILABLE",null)]
    public async Task Current_reversal_state_is_read_only_exact_and_unknown_stays_null(string fault,string status,long? refunded)
    {
        var receipt=new StarterStripeReceipt("evt_fixture","cs_live_fixture","pi_fixture","11111111111111111111111111111111",14900,"usd","checkout.session.completed");
        var paths=new List<string>();
        Task<JsonElement> Read(string path,CancellationToken _)
        {
            paths.Add(path);
            if(fault=="network")throw new HttpRequestException("fixture offline");
            long amountRefunded=fault switch{"partial"=>4900,"full"=>14900,"refund_flag_inconsistent"=>4900,"refund_over"=>15000,_=>0};
            object charge=fault=="missing_refund"
                ?new{id="ch_fixture",livemode=true,payment_intent="pi_fixture",currency="usd",amount=14900,amount_captured=14900,paid=true,captured=true,refunded=false,disputed=false}
                :new{id="ch_fixture",livemode=true,payment_intent="pi_fixture",currency="usd",amount=fault=="charge_amount"?14800:14900,amount_captured=14900,
                    paid=true,captured=true,refunded=fault is "full" or "refund_flag_inconsistent",amount_refunded=amountRefunded,disputed=fault=="dispute"};
            object result=path switch
            {
                "/v1/account"=>new{@object="account",id=fault=="merchant"?"acct_wrong":StarterLivePaymentReadback.Merchant,country="US",default_currency="usd"},
                "/v1/payment_intents/pi_fixture"=>new{id=fault=="intent"?"pi_other":"pi_fixture",livemode=true,status="succeeded",currency="usd",amount_received=14900,latest_charge="ch_fixture"},
                "/v1/charges/ch_fixture"=>charge,
                _=>throw new InvalidOperationException("Unexpected path "+path)
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }
        var state=await StarterLivePaymentReadback.Current(receipt,Read,CancellationToken.None);
        Assert.Equal(status,state.Status);
        Assert.Equal(refunded,state.RefundedCents);
        Assert.Equal(refunded.HasValue,state.ObservedAt.HasValue);
        Assert.All(paths,p=>Assert.StartsWith("/v1/",p));
        Assert.DoesNotContain(paths,p=>p.Contains("refund",StringComparison.Ordinal)&&!p.StartsWith("/v1/charges/",StringComparison.Ordinal));
    }
    [Fact]
    public void Reversal_summary_never_double_counts_and_keeps_unknown_null()
    {
        StarterLivePaymentReadback.CurrentState S(string status,long? cents)=>new(status,cents,cents is null?null:status=="DISPUTED",cents is null?null:DateTimeOffset.UnixEpoch);
        var clean=StarterLivePaymentReadback.Summarize(new[]{S("SETTLED_NO_REVERSAL",0),S("PARTIALLY_REFUNDED",4900),S("FULLY_REFUNDED",14900)});
        Assert.Equal((3,1,1,1),(clean.Orders,clean.Settled,clean.PartiallyRefunded,clean.FullyRefunded));
        Assert.Equal(44700,clean.GrossCents);Assert.Equal(19800,clean.RefundedCents);Assert.Equal(24900,clean.NetCents);
        var disputed=StarterLivePaymentReadback.Summarize(new[]{S("SETTLED_NO_REVERSAL",0),S("DISPUTED",0)});
        Assert.Equal(0,disputed.RefundedCents);Assert.Null(disputed.NetCents);Assert.Equal(1,disputed.Disputed);
        var unknown=StarterLivePaymentReadback.Summarize(new[]{S("SETTLED_NO_REVERSAL",0),S("UNAVAILABLE",null)});
        Assert.Null(unknown.RefundedCents);Assert.Null(unknown.NetCents);Assert.Equal(1,unknown.Unavailable);Assert.Equal(29800,unknown.GrossCents);
        var none=StarterLivePaymentReadback.Summarize(Array.Empty<StarterLivePaymentReadback.CurrentState>());
        Assert.Equal((0,0L,0L,0L),(none.Orders,none.GrossCents!.Value,none.RefundedCents!.Value,none.NetCents!.Value));
    }
    [Fact]
    public async Task Current_reversal_state_without_restricted_key_is_unavailable_without_network()
    {
        using var client=new HttpClient(new NoNetworkHandler());
        var config=new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var receipt=new StarterStripeReceipt("evt_fixture","cs_live_fixture","pi_fixture",null,14900,"usd","checkout.session.completed");
        var state=await new StarterLivePaymentReadback(client,config).ReadCurrent(receipt,CancellationToken.None);
        Assert.Equal("UNAVAILABLE",state.Status);Assert.Null(state.RefundedCents);Assert.Null(state.Disputed);
    }
    [Fact]
    public void Payment_status_route_is_exact_staff_get_only()
    {
        const string path="/api/internal/creative-preparation/starter-payment-status";
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("GET",new Microsoft.AspNetCore.Http.PathString(path)));
        Assert.True(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("GET",new Microsoft.AspNetCore.Http.PathString(path),staffCreativePreparationEnabled:true));
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("POST",new Microsoft.AspNetCore.Http.PathString(path),staffCreativePreparationEnabled:true));
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("GET",new Microsoft.AspNetCore.Http.PathString(path+"/x"),staffCreativePreparationEnabled:true));
    }
    [Theory]
    [InlineData("SETTLED_NO_REVERSAL",0L,false,true)]
    [InlineData("PARTIALLY_REFUNDED",100L,false,false)]
    [InlineData("FULLY_REFUNDED",14900L,false,false)]
    [InlineData("DISPUTED",0L,true,false)]
    [InlineData("UNAVAILABLE",null,null,false)]
    [InlineData("MISMATCH",null,null,false)]
    [InlineData("SETTLED_NO_REVERSAL",null,null,false)]
    public void Delivery_is_released_only_while_payment_is_settled_without_refund_or_dispute(string status,long? refunded,bool? disputed,bool allowed)
    {
        Assert.Equal(allowed,StarterLivePaymentReadback.DeliveryAllowed(new(status,refunded,disputed,refunded is null?null:DateTimeOffset.UnixEpoch)));
        Assert.DoesNotContain("refund",StarterLivePaymentReadback.DeliveryHeldMessage,StringComparison.OrdinalIgnoreCase);
    }
    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
            => throw new Exception("Network must not be called");
    }
}
