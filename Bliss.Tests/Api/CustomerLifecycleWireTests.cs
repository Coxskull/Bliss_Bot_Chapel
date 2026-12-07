using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bliss.Tests.Api;

// T11 P0 regression: serialize with the host's actual MVC JSON options (production omits nulls)
// and require the exact wire shape that the staff renderer test also consumes
// (scripts/fixtures/customer-lifecycle-wire.json).
public sealed class CustomerLifecycleWireTests
{
    private static readonly DateTimeOffset Generated=DateTimeOffset.Parse("2026-12-04T23:41:54Z");
    private static readonly Guid A=Guid.Parse("11111111-1111-4111-8111-111111111111"),B=Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static StarterLivePaymentReadback.CurrentState Settled=>new(StarterLivePaymentReadback.Settled,0,false,DateTimeOffset.UnixEpoch);

    private static async Task<JsonSerializerOptions> MvcOptions()
    {
        await using var factory=new WebApplicationFactory<Program>().WithWebHostBuilder(b=>b.UseEnvironment("Development"));
        return factory.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>().Value.JsonSerializerOptions;
    }
    private static JsonNode Fixture(string name)=>JsonNode.Parse(File.ReadAllText(Path.Combine(
        Phase20ProductionPostureEvaluatorTests.RepoRoot(),"scripts","fixtures","customer-lifecycle-wire.json")))![name]!;

    [Fact]
    public async Task Production_serializer_keeps_explicit_nulls_and_matches_the_renderer_fixtures()
    {
        var options=await MvcOptions();
        Assert.Equal(System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,options.DefaultIgnoreCondition);
        var cases=new (string Name,IReadOnlyList<StarterCustomerLifecycle.OrderFact>? Facts)[]
        {
            ("complete",new StarterCustomerLifecycle.OrderFact[]{new(A,true,true,true,"pi_1",Settled),new(A,true,true,true,"pi_2",Settled),
                new(B,true,true,true,"pi_3",new(StarterLivePaymentReadback.PartiallyRefunded,4900,false,DateTimeOffset.UnixEpoch))}),
            ("incomplete",new StarterCustomerLifecycle.OrderFact[]{new(A,true,true,true,"pi_1",Settled),new(B,true,false,false,null,null,Provenance:null)}),
            ("empty",Array.Empty<StarterCustomerLifecycle.OrderFact>()),
            ("unavailable",null)
        };
        foreach(var (name,facts) in cases)
        {
            var wire=JsonNode.Parse(JsonSerializer.Serialize<object>(StarterCustomerLifecycle.Project(facts,facts is not null,Generated,true),options))!;
            Assert.True(JsonNode.DeepEquals(Fixture(name),wire),name+": "+wire.ToJsonString());
        }
        var incomplete=JsonNode.Parse(JsonSerializer.Serialize<object>(StarterCustomerLifecycle.Project(cases[1].Facts,true,Generated,true),options))!;
        var unknownRow=incomplete["advertisers"]!.AsArray().Single(r=>(string?)r!["advertiserId"]==B.ToString())!.AsObject();
        foreach(var key in new[]{"paidOrders","completedOrders","openOrders","repeatOrders","historicalGrossCents","currentRefundedCents","realizedNetOfRefundsCents"})
            Assert.True(unknownRow.ContainsKey(key)&&unknownRow[key] is null,key);
    }

    [Fact]
    public async Task Closure_current_totals_keep_explicit_null_contribution_on_the_wire()
    {
        var options=await MvcOptions();
        var total=new StarterProfitability.CurrentTotal("PT",2,1,1,null);
        var wire=JsonNode.Parse(JsonSerializer.Serialize(total,options))!.AsObject();
        Assert.True(wire.ContainsKey("currentContributionCents"));Assert.Null(wire["currentContributionCents"]);
    }

    [Fact]
    public async Task Customer_value_v1_keeps_every_key_including_nulls_under_production_serializer()
    {
        var options=await MvcOptions();
        string[] keys=["schema","generated_utc","environment","ledger_status","paying_advertisers","repeat_paying_advertisers","historical_paid_orders",
            "historical_gross_usd_cents","mean_historical_gross_per_paying_advertiser_usd_cents","predicted_lifetime_value_usd_cents",
            "recurring_revenue_usd_cents","net_revenue_usd_cents","authority"];
        foreach(var orders in new IReadOnlyCollection<Bliss.Api.Controllers.CommercialOrdersReadbackController.CustomerOrder>?[]
            {null,Array.Empty<Bliss.Api.Controllers.CommercialOrdersReadbackController.CustomerOrder>()})
        {
            var wire=JsonNode.Parse(JsonSerializer.Serialize(Bliss.Api.Controllers.CommercialOrdersReadbackController.ProjectCustomerValue(orders,Generated,true),options))!.AsObject();
            Assert.Equal(keys.OrderBy(k=>k),wire.Select(kv=>kv.Key).OrderBy(k=>k));
            Assert.Null(wire["recurring_revenue_usd_cents"]);Assert.Null(wire["predicted_lifetime_value_usd_cents"]);Assert.Null(wire["net_revenue_usd_cents"]);
            Assert.Equal(new[]{"fulfillment","outreach","payment"},wire["authority"]!.AsObject().Select(kv=>kv.Key).OrderBy(k=>k));
        }
    }
}
