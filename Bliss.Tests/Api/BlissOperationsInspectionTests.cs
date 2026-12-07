using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bliss.Tests.Api;

public sealed class BlissOperationsInspectionTests
{
    private static readonly Guid A=Guid.Parse("11111111-1111-4111-8111-111111111111"),B=Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly DateTimeOffset T=DateTimeOffset.Parse("2026-12-07T05:30:00Z");
    private static StarterLifecycleEvidence.Gathered Orders(int review=0,params StarterCustomerLifecycle.OrderFact[] facts)=>new(facts.ToList(),new(),review);
    private static PaidStarterCorrectionPlan.Tally Qa(int same=0,int unreadable=0,int without=0)=>
        new(3,1,1,1,unreadable,3-same,same,0,new Dictionary<string,int>{["FLAT_LIGHTING"]=1},new Dictionary<string,int>{["QUALITY_PARITY"]=1},without);
    private static JsonNode Node(object v)=>JsonSerializer.SerializeToNode(v,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    private static JsonNode[] Findings(JsonNode n)=>n["findings"]!.AsArray().Select(x=>x!).ToArray();

    [Fact]
    public void Production_shape_one_accepted_unpaid_unattested_offer_raises_one_owner_finding_and_nothing_else()
    {
        var json=Node(BlissOperationsInspection.Project(Orders(0,new StarterCustomerLifecycle.OrderFact(A,true,false,false,null,null)),
            new(0,0,0),Qa(),T,true));
        Assert.Equal("COMPLETE",(string?)json["completeness"]);
        var f=Assert.Single(Findings(json));
        Assert.Equal("BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED",(string?)f["code"]);Assert.Equal("bliss:starter-offers",(string?)f["subject"]);
        Assert.Equal(1,(int?)f["count"]);Assert.Equal("OWNER",(string?)f["accountable"]);Assert.Equal("MEDIUM",(string?)f["severity"]);
        Assert.Contains("never to clear this finding",(string?)f["correction"]);
        Assert.All(json["sources"]!.AsArray(),s=>{Assert.Equal("INSPECTED",(string?)s!["status"]);Assert.True((bool)s["clearable"]!);});
        Assert.All(json["authority"]!.AsObject(),kv=>Assert.False((bool)kv.Value!));
        Assert.Equal("CLEARED_ONLY_BY_A_LATER_INDEPENDENT_INSPECTION_THAT_NO_LONGER_OBSERVES_IT",(string?)json["closure_rule"]);
        Assert.DoesNotContain(A.ToString(),json.ToJsonString());
    }

    [Fact]
    public void Each_source_raises_its_own_findings_with_counts_and_accountable_party()
    {
        var orders=Orders(1,
            new StarterCustomerLifecycle.OrderFact(A,false,false,false,null,null,MalformedOffer:true),
            new StarterCustomerLifecycle.OrderFact(A,true,true,true,"pi_shared",null),
            new StarterCustomerLifecycle.OrderFact(B,true,true,true,"pi_shared",null),
            new StarterCustomerLifecycle.OrderFact(B,true,true,false,null,null));
        var json=Node(BlissOperationsInspection.Project(orders,new(2,1,1),Qa(same:1,unreadable:1,without:2),T,true));
        var byCode=Findings(json).ToDictionary(x=>(string)x["code"]!,x=>x);
        Assert.Equal(1,(int?)byCode["BLISS_STARTER_OFFER_RECORD_INVALID"]["count"]);
        Assert.Equal(4,(int?)byCode["BLISS_STARTER_PAYMENT_LINK_REVIEW"]["count"]); // 2 shared + 1 unresolved + 1 REVIEW_REQUIRED
        Assert.Equal(2,(int?)byCode["BLISS_STARTER_RENDER_EXCEPTION_HELD"]["count"]);
        Assert.Equal("BLISS_ENGINEERING",(string?)byCode["BLISS_STARTER_RENDER_EXCEPTION_UNREADABLE"]["accountable"]);
        Assert.Equal(1,(int?)byCode["BLISS_ACADEMY_QA_SAME_PRINCIPAL"]["count"]);
        Assert.Equal("LOW",(string?)byCode["BLISS_ACADEMY_QA_WITHOUT_REASONS"]["severity"]);
        Assert.Equal(byCode.Keys.OrderBy(k=>k,StringComparer.Ordinal),Findings(json).Select(x=>(string)x["code"]!));
        Assert.Equal(1,(int?)json["learning"]!["by_rejection_code"]!["FLAT_LIGHTING"]);
    }

    [Fact]
    public void An_unavailable_source_is_partial_and_not_clearable_so_its_codes_cannot_be_closed()
    {
        var json=Node(BlissOperationsInspection.Project(null,new(0,0,0),null,T,true));
        Assert.Equal("PARTIAL_SOURCES_UNAVAILABLE",(string?)json["completeness"]);
        var sources=json["sources"]!.AsArray().ToDictionary(s=>(string)s!["source"]!,s=>s!);
        Assert.Equal("UNAVAILABLE",(string?)sources["STARTER_ORDERS"]["status"]);Assert.False((bool)sources["STARTER_ORDERS"]["clearable"]!);
        Assert.Contains("BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED",sources["STARTER_ORDERS"]["codes"]!.AsArray().Select(x=>(string?)x));
        Assert.Equal("INSPECTED",(string?)sources["STARTER_RENDER_EXCEPTIONS"]["status"]);
        Assert.Null(json["learning"]);Assert.Empty(Findings(json));
    }

    [Fact]
    public void Report_hash_binds_findings_and_sources_not_the_read_time()
    {
        var orders=Orders(0,new StarterCustomerLifecycle.OrderFact(A,true,false,false,null,null));
        var first=Node(BlissOperationsInspection.Project(orders,new(0,0,0),Qa(),T,true));
        var later=Node(BlissOperationsInspection.Project(orders,new(0,0,0),Qa(),T.AddHours(1),true));
        var changed=Node(BlissOperationsInspection.Project(orders,new(1,0,0),Qa(),T,true));
        Assert.Equal((string?)first["report_sha256"],(string?)later["report_sha256"]);
        Assert.NotEqual((string?)first["report_sha256"],(string?)changed["report_sha256"]);
        Assert.Matches("^[0-9a-f]{64}$",(string?)first["report_sha256"]);
    }

    [Fact]
    public async Task Production_serializer_keeps_null_learning_and_finding_keys()
    {
        await using var factory=new WebApplicationFactory<Program>().WithWebHostBuilder(b=>b.UseEnvironment("Development"));
        var options=factory.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>().Value.JsonSerializerOptions;
        var wire=JsonNode.Parse(JsonSerializer.Serialize<object>(BlissOperationsInspection.Project(null,null,null,T,true),options))!.AsObject();
        Assert.True(wire.ContainsKey("learning"));Assert.Null(wire["learning"]);
        var withFinding=JsonNode.Parse(JsonSerializer.Serialize<object>(BlissOperationsInspection.Project(
            Orders(0,new StarterCustomerLifecycle.OrderFact(A,true,false,false,null,null)),new(0,0,0),Qa(),T,true),options))!;
        Assert.Equal(new[]{"accountable","basis","code","correction","count","severity","subject"},
            withFinding["findings"]![0]!.AsObject().Select(kv=>kv.Key).OrderBy(k=>k));
    }

    [Fact]
    public void Feed_route_is_exact_get_behind_the_workload_gate_only()
    {
        const string path="/api/internal/operations/inspection";
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("GET",new Microsoft.AspNetCore.Http.PathString(path),staffCreativePreparationEnabled:true));
        Assert.True(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("GET",new Microsoft.AspNetCore.Http.PathString(path),staffCreativeReadinessEnabled:true,staffCreativePreparationEnabled:true));
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("POST",new Microsoft.AspNetCore.Http.PathString(path),staffCreativeReadinessEnabled:true,staffCreativePreparationEnabled:true));
        var ctx=new Microsoft.AspNetCore.Http.DefaultHttpContext();ctx.Request.Method="GET";ctx.Request.Path=path;
        Assert.True(Bliss.Api.Security.GeminiEngineeringWorkload.IsOperationsInspectionRequest(ctx));
        Assert.False(Bliss.Api.Security.GeminiEngineeringWorkload.IsCommercialOrdersRequest(ctx));
        Assert.False(Bliss.Api.Security.GeminiEngineeringWorkload.IsOperationsInspectionVerified(ctx));
        ctx.Request.Path=path+"/";Assert.False(Bliss.Api.Security.GeminiEngineeringWorkload.IsOperationsInspectionRequest(ctx));
    }
}
