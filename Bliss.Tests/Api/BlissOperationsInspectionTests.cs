using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bliss.Tests.Api;

public sealed class BlissOperationsInspectionTests
{
    private static readonly Guid A=Guid.Parse("11111111-1111-4111-8111-111111111111"),B=Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly DateTimeOffset T=DateTimeOffset.Parse("2026-12-07T05:30:00Z");
    private static StarterLifecycleEvidence.Gathered Orders(int review=0,params StarterCustomerLifecycle.OrderFact[] facts)=>new(facts.ToList(),new(),review);
    private static PaidStarterCorrectionPlan.Tally Qa(int same=0,int unreadable=0,int without=0,int unknown=0)=>
        new(3,1,1,1,unreadable,3-same-unknown,same,unknown,new Dictionary<string,int>{["FLAT_LIGHTING"]=1},new Dictionary<string,int>{["QUALITY_PARITY"]=1},without);
    private static BlissOperationsInspection.RenderExceptions NoRender=>new(0,0,0,0,0);
    private static BlissOperationsInspection.Matching NoMatches=>new(0,0);
    private static StarterCustomerLifecycle.OrderFact UnattestedOffer=>new(A,true,false,false,null,null);
    private static JsonNode Node(object v)=>JsonSerializer.SerializeToNode(v,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    private static JsonNode[] Findings(JsonNode n)=>n["findings"]!.AsArray().Select(x=>x!).ToArray();
    private static Dictionary<string,JsonNode> SourcesOf(JsonNode n)=>n["sources"]!.AsArray().ToDictionary(s=>(string)s!["source"]!,s=>s!);

    [Fact]
    public void Production_shape_one_accepted_unpaid_unattested_offer_raises_one_owner_finding_and_nothing_else()
    {
        var json=Node(BlissOperationsInspection.Project(Orders(0,UnattestedOffer),NoRender,Qa(),NoMatches,T,true));
        Assert.Equal("COMPLETE",(string?)json["completeness"]);
        var f=Assert.Single(Findings(json));
        Assert.Equal("BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED",(string?)f["code"]);Assert.Equal("bliss:starter-offers",(string?)f["subject"]);
        Assert.Equal(1,(int?)f["count"]);Assert.Equal("OWNER",(string?)f["accountable"]);Assert.Equal("CURRENT_STATE",(string?)f["scope"]);
        Assert.Contains("never to clear this finding",(string?)f["correction"]);
        Assert.All(json["sources"]!.AsArray(),s=>{Assert.Equal("INSPECTED",(string?)s!["status"]);Assert.True((bool)s["clearable"]!);});
        Assert.Equal(1,(int?)SourcesOf(json)["STARTER_ORDERS"]["rows_read"]);
        Assert.All(json["authority"]!.AsObject(),kv=>Assert.False((bool)kv.Value!));
        Assert.DoesNotContain(A.ToString(),json.ToJsonString());
        Assert.Equal(BlissOperationsInspection.ClosureRule,(string?)json["closure_rule"]);
        Assert.Contains("AGGREGATE_ABSENCE_NEVER_CLOSES",(string?)json["closure_rule"]);
    }

    [Fact]
    public void Clearable_keeps_its_wire_meaning_of_complete_coverage_and_the_closure_rule_is_outside_the_digests()
    {
        // Factory receiver (#514) pins clearable === (status == "INSPECTED") and reads closure_rule as a string.
        foreach(var p in new[]{BlissOperationsInspection.Project(Orders(0,UnattestedOffer),NoRender,Qa(),NoMatches,T,true),
            BlissOperationsInspection.Project(null,new(0,0,1,0,1),null,NoMatches,T,true)})
            Assert.All(Node(p)["sources"]!.AsArray(),s=>Assert.Equal((string?)s!["status"]=="INSPECTED",(bool)s["clearable"]!));
        var canonical=BlissOperationsInspection.Canonical(
            new List<Dictionary<string,object?>>(),Array.Empty<BlissOperationsInspection.Finding>(),"2026-12-07T05:30:00Z","live",MarketSupplyDemand.Unknown("READ_FAILED"));
        Assert.DoesNotContain("closure",canonical,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Each_source_raises_its_own_findings_with_scope_and_accountable_party()
    {
        var orders=Orders(1,
            new StarterCustomerLifecycle.OrderFact(A,true,true,true,"pi_shared",null),
            new StarterCustomerLifecycle.OrderFact(B,true,true,true,"pi_shared",null),
            new StarterCustomerLifecycle.OrderFact(B,true,true,false,null,null));
        var json=Node(BlissOperationsInspection.Project(orders,new(2,1,0,0,2),Qa(same:1,without:2,unknown:1),new(5,2),T,true));
        var byCode=Findings(json).ToDictionary(x=>(string)x["code"]!,x=>x);
        Assert.Equal(4,(int?)byCode["BLISS_STARTER_PAYMENT_LINK_REVIEW"]["count"]); // 2 shared + 1 unresolved + 1 REVIEW_REQUIRED
        Assert.Equal(2,(int?)byCode["BLISS_STARTER_RENDER_EXCEPTION_HELD"]["count"]);
        Assert.Equal("ALL_RECORDED_HISTORY_IMMUTABLE",(string?)byCode["BLISS_ACADEMY_QA_SAME_PRINCIPAL"]["scope"]);
        Assert.Equal(1,(int?)byCode["BLISS_ACADEMY_QA_IDENTITY_UNKNOWN"]["count"]);
        Assert.Equal("LOW",(string?)byCode["BLISS_ACADEMY_QA_WITHOUT_REASONS"]["severity"]);
        Assert.Equal(2,(int?)byCode["BLISS_MATCH_REVIEW_REQUIRED"]["count"]);Assert.Equal("BLISS_STAFF",(string?)byCode["BLISS_MATCH_REVIEW_REQUIRED"]["accountable"]);
        Assert.Equal(byCode.Keys.OrderBy(k=>k,StringComparer.Ordinal),Findings(json).Select(x=>(string)x["code"]!));
        Assert.Equal(1,(int?)json["learning"]!["by_rejection_code"]!["FLAT_LIGHTING"]);
    }

    [Fact]
    public void Unvalidated_rows_make_a_source_partial_and_unavailable_sources_are_never_clearable()
    {
        var json=Node(BlissOperationsInspection.Project(Orders(0,new StarterCustomerLifecycle.OrderFact(A,false,false,false,null,null,MalformedOffer:true)),
            new(0,0,1,2,3),null,NoMatches,T,true));
        Assert.Equal("PARTIAL_OR_UNAVAILABLE_SOURCES",(string?)json["completeness"]);
        var s=SourcesOf(json);
        Assert.Equal("PARTIAL",(string?)s["STARTER_ORDERS"]["status"]);Assert.False((bool)s["STARTER_ORDERS"]["clearable"]!);
        Assert.Equal("PARTIAL",(string?)s["STARTER_RENDER_EXCEPTIONS"]["status"]);Assert.Equal(3,(int?)s["STARTER_RENDER_EXCEPTIONS"]["unvalidated"]);
        Assert.Equal("UNAVAILABLE",(string?)s["ACADEMY_QA"]["status"]);Assert.False((bool)s["ACADEMY_QA"]["clearable"]!);
        Assert.Null(s["ACADEMY_QA"]["rows_read"]);Assert.Null(json["learning"]);
        Assert.Contains("BLISS_ACADEMY_QA_SAME_PRINCIPAL",s["ACADEMY_QA"]["codes"]!.AsArray().Select(x=>(string?)x));
        Assert.Equal("INSPECTED",(string?)s["COMMERCIAL_MATCHING"]["status"]);
        Assert.Contains(Findings(json),f=>(string?)f["code"]=="BLISS_STARTER_RENDER_EXCEPTION_UNVERIFIABLE"&&(int?)f["count"]==3);
    }

    [Fact]
    public void Digests_follow_the_documented_canonical_lines_and_bind_time_only_in_the_envelope()
    {
        var p=BlissOperationsInspection.Project(Orders(0,UnattestedOffer),NoRender,Qa(),NoMatches,T,true);
        var expected=string.Join('\n',
            "alpha.bliss-operations-inspection/v2","lines-v2","generated_utc=2026-12-07T05:30:00Z","environment=live",
            "S|STARTER_ORDERS|INSPECTED|1|1|0","S|STARTER_RENDER_EXCEPTIONS|INSPECTED|1|0|0","S|ACADEMY_QA|INSPECTED|1|3|0",
            "S|COMMERCIAL_MATCHING|INSPECTED|1|0|0","F|BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED|bliss:starter-offers|MEDIUM|1|OWNER|CURRENT_STATE",
            // No market read passed: the block is an explicit UNKNOWN with null counts, never zeros.
            "D|UNKNOWN|READ_FAILED|-|"+Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion,
            "M|CO|-|-|-|-|-","M|DO|-|-|-|-|-","M|ID|-|-|-|-|-","M|MY|-|-|-|-|-","M|PA|-|-|-|-|-","M|PH|-|-|-|-|-","M|RO|-|-|-|-|-",
            "M|OTHER|-|-|-|-|-","M|UNATTRIBUTED|-|-|-|-|-");
        string Sha(string t)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t))).ToLowerInvariant();
        Assert.Equal(Sha(expected),(string?)p["envelope_sha256"]);
        var observation=string.Join('\n',expected.Split('\n').Where(l=>!l.StartsWith("generated_utc=")&&!l.StartsWith("environment=")));
        Assert.Equal(Sha(observation),(string?)p["observation_sha256"]);
        var later=BlissOperationsInspection.Project(Orders(0,UnattestedOffer),NoRender,Qa(),NoMatches,T.AddMinutes(5),true);
        Assert.Equal(p["observation_sha256"],later["observation_sha256"]);Assert.NotEqual(p["envelope_sha256"],later["envelope_sha256"]);
        var test=BlissOperationsInspection.Project(Orders(0,UnattestedOffer),NoRender,Qa(),NoMatches,T,false);
        Assert.NotEqual(p["envelope_sha256"],test["envelope_sha256"]);
        var gone=BlissOperationsInspection.Project(null,NoRender,Qa(),NoMatches,T,true);
        Assert.NotEqual(p["observation_sha256"],gone["observation_sha256"]); // an unavailable source never looks like a resolved finding
        Assert.Equal(300,(int?)Node(p)["freshness"]!["max_age_seconds"]);
    }

    // AGM-015 T10: every retained demand is classified over the full evaluation (no candidate cap), by declared market.
    [Fact]
    public void Market_supply_demand_classifies_every_retained_demand_and_separates_shortage_from_pending_and_unknown()
    {
        var rule=new Bliss.Domain.Entities.RuleVersion{Id=Guid.NewGuid(),Version="2.0.0",IsActive=true,
            DocumentJson="""{"minAudienceSize":1000,"requireOpportunityMarketCountry":true,"requireLanguageOverlap":true,"prohibitedCategories":[]}"""};
        Bliss.Domain.Entities.AdvertiserOpportunity O(string? market,string lang="en")=>new(){Id=Guid.NewGuid(),Name="o",Status="ACTIVE",MarketCountryCode=market,Language=lang};
        Bliss.Domain.Entities.Creator C(string? country,string lang="en")=>new(){Id=Guid.NewGuid(),Name="c",CountryCode=country,PrimaryLanguage=lang,AudienceSize=5000};
        var phCreator=C(" ph");var roCreator=C("RO","ro");var noCountry=C(null);
        var phOpen=O("PH");                // compatible unpaired PH supply
        var phPaired=O("PH","tl");         // only PH creator is paired REVIEW_REQUIRED; nothing else compatible
        var phRejected=O("ph","tl");       // only pair was rejected (INELIGIBLE): true shortage
        var coNone=O("CO","es");           // no CO supply: true shortage
        var es=O("ES","de");               // valid code outside the research markets; no creator speaks de
        var unattributed=O(null);          // no declared market: geography is not checked by the rule, language en matches
        var pairs=new Dictionary<(Guid,Guid),string>{[(phPaired.Id,phCreator.Id)]="REVIEW_REQUIRED",[(phRejected.Id,phCreator.Id)]="INELIGIBLE"};
        // Every retained demand is classified from the evaluation itself, never from the capped candidate shortlist.
        var manyDemand=Enumerable.Range(0,44).Select(_=>O("RO","ro")).ToArray();
        var inputs=new CommercialReconsideration.Inputs(new[]{phOpen,phPaired,phRejected,coNone,es,unattributed}.Concat(manyDemand).ToArray(),
            new[]{phCreator,roCreator,noCountry},pairs,rule);
        var block=MarketSupplyDemand.Project(inputs);
        Assert.Equal("COMPLETE",block["status"]);Assert.Null(block["reason"]);Assert.Equal("2.0.0",block["rule_version"]);
        var rows=((Dictionary<string,object?>[])block["markets"]!).ToDictionary(r=>(string)r["market"]!);
        Assert.Equal(MarketSupplyDemand.Buckets,rows.Keys.ToArray());
        int?[] Of(string m)=>new[]{"demand_unmatched","with_compatible_supply","paired_pending_review","without_compatible_supply","supply_creators"}.Select(k=>(int?)rows[m][k]).ToArray();
        Assert.Equal(new int?[]{3,1,1,1,1},Of("PH"));
        Assert.Equal(new int?[]{1,0,0,1,0},Of("CO"));
        Assert.Equal(new int?[]{44,44,0,0,1},Of("RO"));
        Assert.Equal(new int?[]{1,0,0,1,0},Of("OTHER"));        // ES/de: no compatible creator (geography or language)
        Assert.Equal(new int?[]{1,1,0,0,1},Of("UNATTRIBUTED")); // unknown demand market is reviewed, never discarded
        foreach(var r in rows.Values)Assert.Equal((int?)r["demand_unmatched"],(int?)r["with_compatible_supply"]+(int?)r["paired_pending_review"]+(int?)r["without_compatible_supply"]);
        // Unknown: a reason and only nulls; the canonical lines carry it.
        var unknown=MarketSupplyDemand.Unknown("BOUND_EXCEEDED");
        Assert.All((Dictionary<string,object?>[])unknown["markets"]!,r=>Assert.All(r.Where(kv=>kv.Key!="market"),kv=>Assert.Null(kv.Value)));
        Assert.Equal("D|UNKNOWN|BOUND_EXCEEDED|-|"+Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion,MarketSupplyDemand.CanonicalLines(unknown).First());
        Assert.Contains("M|PH|3|1|1|1|1",MarketSupplyDemand.CanonicalLines(block));
        // The block is bound into the envelope digests.
        var a=BlissOperationsInspection.Project(null,NoRender,Qa(),NoMatches,T,true,block);
        var b=BlissOperationsInspection.Project(null,NoRender,Qa(),NoMatches,T,true,unknown);
        Assert.NotEqual(a["observation_sha256"],b["observation_sha256"]);Assert.Same(block,a["market_supply_demand"]);
        Assert.Equal(new[]{"PH","PH","OTHER","UNATTRIBUTED","CO"},new[]{" ph","ph","ES",null,"co"}.Select(MarketSupplyDemand.Bucket));
        Assert.Equal("UNATTRIBUTED",MarketSupplyDemand.Bucket("PHL"));
    }

    [Fact]
    public async Task Production_serializer_keeps_null_coverage_and_learning_keys()
    {
        await using var factory=new WebApplicationFactory<Program>().WithWebHostBuilder(b=>b.UseEnvironment("Development"));
        var options=factory.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>().Value.JsonSerializerOptions;
        var wire=JsonNode.Parse(JsonSerializer.Serialize<object>(BlissOperationsInspection.Project(null,null,null,null,T,true),options))!;
        Assert.True(wire.AsObject().ContainsKey("learning"));Assert.Null(wire["learning"]);
        var orders=wire["sources"]![0]!.AsObject();
        Assert.True(orders.ContainsKey("rows_read")&&orders["rows_read"] is null);Assert.True(orders.ContainsKey("unvalidated")&&orders["unvalidated"] is null);
        // v2 market block: exact snake_case keys and explicit nulls on the wire (the Factory receiver checks exact keys).
        var market=wire["market_supply_demand"]!.AsObject();
        Assert.Equal(new[]{"algorithm_version","basis","markets","reason","rule_version","status"},market.Select(kv=>kv.Key).OrderBy(k=>k,StringComparer.Ordinal));
        var row=market["markets"]![0]!.AsObject();
        Assert.Equal(new[]{"demand_unmatched","market","paired_pending_review","supply_creators","with_compatible_supply","without_compatible_supply"},row.Select(kv=>kv.Key).OrderBy(k=>k,StringComparer.Ordinal));
        Assert.True(row.ContainsKey("supply_creators")&&row["supply_creators"] is null);
        var withFinding=JsonNode.Parse(JsonSerializer.Serialize<object>(BlissOperationsInspection.Project(Orders(0,UnattestedOffer),NoRender,Qa(),NoMatches,T,true),options))!;
        Assert.Equal(new[]{"accountable","basis","code","correction","count","scope","severity","subject"},
            withFinding["findings"]![0]!.AsObject().Select(kv=>kv.Key).OrderBy(k=>k));
    }

    [Fact]
    public void Feed_route_is_exact_get_behind_the_workload_gate_only()
    {
        const string path="/api/internal/operations/inspection";
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("GET",new PathString(path),staffCreativePreparationEnabled:true));
        Assert.True(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("GET",new PathString(path),staffCreativeReadinessEnabled:true,staffCreativePreparationEnabled:true));
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(path),staffCreativeReadinessEnabled:true,staffCreativePreparationEnabled:true));
        var ctx=new DefaultHttpContext();ctx.Request.Method="GET";ctx.Request.Path=path;
        Assert.True(GeminiEngineeringWorkload.IsOperationsInspectionRequest(ctx));
        Assert.False(GeminiEngineeringWorkload.IsCommercialOrdersRequest(ctx));Assert.False(GeminiEngineeringWorkload.IsEngineeringRequest(ctx));
        ctx.Request.Path=path+"/";Assert.False(GeminiEngineeringWorkload.IsOperationsInspectionRequest(ctx));
    }

    [Theory]
    [InlineData(null,"Alpha-Galaxy/alpha-shipping-yard-test/.github/workflows/factory-inspection.yml@refs/heads/main","Bearer x")]
    [InlineData("YES","Alpha-Galaxy/alpha-shipping-yard-test/.github/workflows/factory-inspection.yml@refs/heads/feature","Bearer x")]
    [InlineData("YES","Other-Org/repo/.github/workflows/x.yml@refs/heads/main","Bearer x")]
    [InlineData("YES","Alpha-Galaxy/alpha-shipping-yard-test/.github/workflows/factory-inspection.yml@refs/heads/main","Basic x")]
    public async Task Negative_auth_refuses_disabled_switch_unpinned_workflow_or_non_bearer_before_any_read(string? enabled,string workflow,string header)
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["BLISS_OPERATIONS_INSPECTION_FEED_ENABLED"]=enabled,["BLISS_OPERATIONS_INSPECTION_WORKFLOW_REF"]=workflow}).Build();
        var ctx=new DefaultHttpContext();ctx.Request.Method="GET";ctx.Request.Path="/api/internal/operations/inspection";
        ctx.Request.Headers.Authorization=header;
        var nextCalled=false;
        await GeminiEngineeringWorkload.AuthenticateAsync(ctx,()=>{nextCalled=true;return Task.CompletedTask;},config);
        Assert.Equal(401,ctx.Response.StatusCode);Assert.False(nextCalled);Assert.False(GeminiEngineeringWorkload.IsOperationsInspectionVerified(ctx));
    }

    [Fact]
    public async Task Controller_refuses_any_request_without_the_verified_workload_marker_and_cookie_sessions_cannot_reach_it()
    {
        var controller=new Bliss.Api.Controllers.OperationsInspectionReadbackController(null!,null!){ControllerContext=new ControllerContext{HttpContext=new DefaultHttpContext()}};
        Assert.IsType<UnauthorizedResult>(await controller.Readback(CancellationToken.None));
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["BLISS_OPERATIONS_INSPECTION_FEED_ENABLED"]="YES",
            ["BLISS_OPERATIONS_INSPECTION_WORKFLOW_REF"]="Alpha-Galaxy/alpha-shipping-yard-test/.github/workflows/factory-inspection.yml@refs/heads/main"}).Build();
        var ctx=new DefaultHttpContext();ctx.Request.Method="GET";ctx.Request.Path="/api/internal/operations/inspection";
        ctx.Request.Headers.Authorization="Bearer x";ctx.Request.Headers.Cookie="session=1";
        await GeminiEngineeringWorkload.AuthenticateAsync(ctx,()=>Task.CompletedTask,config);
        Assert.Equal(401,ctx.Response.StatusCode);
    }
}
