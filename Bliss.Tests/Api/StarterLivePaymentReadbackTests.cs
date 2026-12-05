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
    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
            => throw new Exception("Network must not be called");
    }
}
