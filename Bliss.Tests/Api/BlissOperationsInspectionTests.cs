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
            "alpha.bliss-operations-inspection/v3","lines-v3","generated_utc=2026-12-07T05:30:00Z","environment=live",
            "S|STARTER_ORDERS|INSPECTED|1|1|0","S|STARTER_RENDER_EXCEPTIONS|INSPECTED|1|0|0","S|ACADEMY_QA|INSPECTED|1|3|0",
            // This fact carries no offer id, so its defect list is incomplete (|0) and no X line is written.
            "S|COMMERCIAL_MATCHING|INSPECTED|1|0|0","F|BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED|bliss:starter-offers|MEDIUM|1|OWNER|CURRENT_STATE|0",
            // No market read passed: the block is an explicit UNKNOWN with null counts, never zeros.
            "D|UNKNOWN|READ_FAILED|-|"+Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion+"|-",
            "M|CO|-|-|-|-|-|-|-|-|-","M|DO|-|-|-|-|-|-|-|-|-","M|ID|-|-|-|-|-|-|-|-|-","M|MY|-|-|-|-|-|-|-|-|-","M|PA|-|-|-|-|-|-|-|-|-",
            "M|PH|-|-|-|-|-|-|-|-|-","M|RO|-|-|-|-|-|-|-|-|-","M|OTHER|-|-|-|-|-|-|-|-|-","M|UNATTRIBUTED|-|-|-|-|-|-|-|-|-");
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

    // AGM-015 T10: every retained demand lands in exactly one class over the full evaluation (no candidate cap).
    [Fact]
    public void Market_supply_demand_separates_approved_review_pending_rejected_held_and_no_candidate()
    {
        var rule=new Bliss.Domain.Entities.RuleVersion{Id=Guid.NewGuid(),Version="2.0.0",IsActive=true,
            DocumentJson="""{"minAudienceSize":1000,"requireOpportunityMarketCountry":true,"requireLanguageOverlap":true,"prohibitedCategories":[]}"""};
        Bliss.Domain.Entities.AdvertiserOpportunity O(string? market,string lang="en")=>new(){Id=Guid.NewGuid(),Name="o",Status="ACTIVE",MarketCountryCode=market,Language=lang};
        Bliss.Domain.Entities.Creator C(string? country,string lang="en",int? audience=5000)=>new(){Id=Guid.NewGuid(),Name="c",CountryCode=country,PrimaryLanguage=lang,AudienceSize=audience};
        var ph=C(" ph");var phUnknownAudience=C("PH","tl",null);var ro=C("RO","ro");var heldCo=C("CO","es");
        var approved=O("PH");                  // ph APPROVES
        var review=O("PH","tl");               // only phUnknownAudience: REVIEW_REQUIRED (unknown audience), never an approval
        var pending=O("PH","fil");             // no unpaired candidate; formed match with ph awaits review
        var rejected=O("ph","fil");            // no unpaired candidate; its only match with ph was rejected
        var held=O("CO","es");                 // no placeable candidate; the CO creator's slots are all held
        var none=O("DO","es");                 // nothing at all: the only no_candidate
        var other=O("ES","de");                // valid code outside the research markets, no candidate
        var unattributed=O(null);              // no declared market: geography not checked; ph approves it
        var pairs=new Dictionary<(Guid,Guid),string>{[(pending.Id,ph.Id)]="REVIEW_REQUIRED",[(rejected.Id,ph.Id)]="INELIGIBLE"};
        var heldPair=O("CO","pt");             // no placeable or held candidate; its formed match is with the held CO creator: pending, not no_candidate
        pairs[(heldPair.Id,heldCo.Id)]="REVIEW_REQUIRED";
        var many=Enumerable.Range(0,41).Select(_=>O("RO","ro")).ToArray();   // classification never reads a capped shortlist
        var inputs=new CommercialReconsideration.Inputs(new[]{approved,review,pending,rejected,held,none,other,unattributed,heldPair}.Concat(many).ToArray(),
            new[]{ph,phUnknownAudience,ro},pairs,rule,new[]{heldCo});
        var block=MarketSupplyDemand.Project(inputs);
        Assert.Equal("COMPLETE",block["status"]);Assert.Null(block["reason"]);Assert.Equal("2.0.0",block["rule_version"]);Assert.Equal(true,block["rule_requires_market_country"]);
        var rows=((Dictionary<string,object?>[])block["markets"]!).ToDictionary(r=>(string)r["market"]!);
        Assert.Equal(MarketSupplyDemand.Buckets,rows.Keys.ToArray());
        int?[] Of(string m)=>MarketSupplyDemand.RowKeys.Skip(1).Select(k=>(int?)rows[m][k]).ToArray();
        //                         demand approved review pending rejected held none placeable heldOnly
        Assert.Equal(new int?[]{4,1,1,1,1,0,0,2,0},Of("PH"));
        Assert.Equal(new int?[]{2,0,0,1,0,1,0,0,1},Of("CO"));
        Assert.Equal(new int?[]{1,0,0,0,0,0,1,0,0},Of("DO"));
        Assert.Equal(new int?[]{41,41,0,0,0,0,0,1,0},Of("RO"));
        Assert.Equal(new int?[]{1,0,0,0,0,0,1,0,0},Of("OTHER"));
        Assert.Equal(new int?[]{1,1,0,0,0,0,0,0,0},Of("UNATTRIBUTED"));
        foreach(var r in rows.Keys){var v=Of(r);Assert.Equal(v[0],v[1]+v[2]+v[3]+v[4]+v[5]+v[6]);}   // exactly one class each
        // Unknown: a reason and only nulls.
        var unknown=MarketSupplyDemand.Unknown("BOUND_EXCEEDED");
        Assert.Null(unknown["rule_requires_market_country"]);
        Assert.All((Dictionary<string,object?>[])unknown["markets"]!,r=>Assert.All(r.Where(kv=>kv.Key!="market"),kv=>Assert.Null(kv.Value)));
        Assert.Equal("D|UNKNOWN|BOUND_EXCEEDED|-|"+Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion+"|-",MarketSupplyDemand.CanonicalLines(unknown).First());
        var a=BlissOperationsInspection.Project(null,NoRender,Qa(),NoMatches,T,true,block);
        var b=BlissOperationsInspection.Project(null,NoRender,Qa(),NoMatches,T,true,unknown);
        Assert.NotEqual(a["observation_sha256"],b["observation_sha256"]);Assert.Same(block,a["market_supply_demand"]);
        Assert.Equal(new[]{"PH","PH","OTHER","UNATTRIBUTED","CO","UNATTRIBUTED"},new[]{" ph","ph","ES",null,"co","PHL"}.Select(MarketSupplyDemand.Bucket));
    }

    // Shared cross-language vector (AGM-015 T12, v3): the same literal canonical text and digests are asserted by the Factory
    // receiver (bliss-inspection-feed.test.mjs) and the factory-inspection workflow script (bliss-operations-inspection.test.mjs).
    [Fact]
    public void Canonical_v3_bytes_and_digests_match_the_shared_vector()
    {
        Dictionary<string,object?> Src(string n)=>new(){["source"]=n,["status"]="INSPECTED",["clearable"]=true,["rows_read"]=2,["unvalidated"]=0};
        Dictionary<string,object?> Row(string m,params int[] v){var r=new Dictionary<string,object?>{["market"]=m};for(var i=0;i<9;i++)r[MarketSupplyDemand.RowKeys[i+1]]=v.Length==0?0:v[i];return r;}
        var block=new Dictionary<string,object?>{["status"]="COMPLETE",["reason"]=null,["rule_version"]="2.0.0",["algorithm_version"]="deterministic-rules/2.1.0",
            ["rule_requires_market_country"]=true,["basis"]=MarketSupplyDemand.Basis,
            ["markets"]=new[]{Row("CO",1,0,0,0,0,0,1,0,0),Row("DO"),Row("ID"),Row("MY"),Row("PA"),Row("PH",4,1,1,0,0,1,1,2,1),Row("RO"),Row("OTHER"),Row("UNATTRIBUTED",1,1,0,0,0,0,0,0,0)}};
        var sources=new List<Dictionary<string,object?>>{Src("STARTER_ORDERS"),Src("STARTER_RENDER_EXCEPTIONS"),Src("ACADEMY_QA"),Src("COMMERCIAL_MATCHING")};
        string d1=new('1',64),d2=new('2',64),e1=new('e',64);
        var findings=new[]{
            new BlissOperationsInspection.Finding("BLISS_MATCH_REVIEW_REQUIRED","MEDIUM","bliss:commercial-matching",3,"BLISS_STAFF","x","RECORDED_MATCH_STATUS","CURRENT_STATE"),
            new BlissOperationsInspection.Finding(BlissOperationsInspection.ProvenanceCode,"MEDIUM","bliss:starter-offers",1,"OWNER","x","RECORDED_OFFER_PROVENANCE","CURRENT_STATE",[d1],true)};
        var resolutions=new[]{new BlissOperationsInspection.Resolution(BlissOperationsInspection.HeldRenderCode,"bliss:starter-render",d2,"VALIDATED_PACKAGE_FOR_BOUND_ORDER","STAFF",e1)};
        var envelope=BlissOperationsInspection.Canonical(sources,findings,"2026-12-10T06:00:00Z","live",block,resolutions);
        Assert.Equal(string.Join('\n',"alpha.bliss-operations-inspection/v3","lines-v3","generated_utc=2026-12-10T06:00:00Z","environment=live",
            "S|STARTER_ORDERS|INSPECTED|1|2|0","S|STARTER_RENDER_EXCEPTIONS|INSPECTED|1|2|0","S|ACADEMY_QA|INSPECTED|1|2|0","S|COMMERCIAL_MATCHING|INSPECTED|1|2|0",
            "F|BLISS_MATCH_REVIEW_REQUIRED|bliss:commercial-matching|MEDIUM|3|BLISS_STAFF|CURRENT_STATE|0","F|BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED|bliss:starter-offers|MEDIUM|1|OWNER|CURRENT_STATE|1",
            "X|BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED|bliss:starter-offers|"+d1,"R|BLISS_STARTER_RENDER_EXCEPTION_HELD|bliss:starter-render|"+d2+"|VALIDATED_PACKAGE_FOR_BOUND_ORDER|STAFF|"+e1,
            "D|COMPLETE|-|2.0.0|deterministic-rules/2.1.0|1","M|CO|1|0|0|0|0|0|1|0|0","M|DO|0|0|0|0|0|0|0|0|0","M|ID|0|0|0|0|0|0|0|0|0","M|MY|0|0|0|0|0|0|0|0|0",
            "M|PA|0|0|0|0|0|0|0|0|0","M|PH|4|1|1|0|0|1|1|2|1","M|RO|0|0|0|0|0|0|0|0|0","M|OTHER|0|0|0|0|0|0|0|0|0","M|UNATTRIBUTED|1|1|0|0|0|0|0|0|0"),envelope);
        Assert.Equal("de96fd4cfb36615ee3a4324ed6ee685d1874eeb1c85d19e97e9c50ca1f3f53b9",BlissOperationsInspection.Sha(envelope));
        Assert.Equal("358e1181c2f56a05cafed708f8d4a301088e1ee64e2cbf77238c8ae28da19eb5",
            BlissOperationsInspection.Sha(BlissOperationsInspection.Canonical(sources,findings,null,null,block,resolutions)));
    }

    // AGM-015 T12: per-defect tokens and positive resolutions. Fictional ids only; no identifier leaves Bliss.
    private static readonly Guid O1=Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"),O2=Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002"),
        O3=Guid.Parse("aaaaaaaa-0000-4000-8000-000000000003"),R1=Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001"),R2=Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static StarterCustomerLifecycle.OrderFact Unattested(Guid offer)=>new(A,true,false,false,null,null,OfferId:offer);
    private static StarterLifecycleEvidence.Gathered Attested(StarterCustomerLifecycle.OrderFact[] facts,params (Guid Offer,string Sha)[] attested)=>
        new(facts.ToList(),new(),0,null,attested.Select(a=>new StarterLifecycleEvidence.Attestation(a.Offer,a.Sha)).ToList());

    [Fact]
    public void Resolvable_findings_list_one_opaque_token_per_defect_and_resolutions_name_the_corrected_defects_with_their_evidence()
    {
        var e1=new string('c',64);
        var json=Node(BlissOperationsInspection.Project(Attested([Unattested(O1),Unattested(O2),new(B,true,false,false,null,null,Provenance:"LIVE_CUSTOMER",OfferId:O3)],(O3,e1)),
            new(1,0,0,0,2,[R1],[new(R2,new string('d',64))]),Qa(),NoMatches,T,true));
        var byCode=Findings(json).ToDictionary(x=>(string)x["code"]!,x=>x);
        var prov=byCode[BlissOperationsInspection.ProvenanceCode];
        Assert.True((bool)prov["defects_complete"]!);
        Assert.Equal(new[]{O1,O2}.Select(x=>BlissOperationsInspection.DefectToken(BlissOperationsInspection.ProvenanceCode,x)).OrderBy(x=>x,StringComparer.Ordinal),
            prov["defects"]!.AsArray().Select(x=>(string)x!));
        Assert.Equal(BlissOperationsInspection.DefectToken(BlissOperationsInspection.HeldRenderCode,R1),(string?)byCode[BlissOperationsInspection.HeldRenderCode]["defects"]![0]);
        var res=json["resolutions"]!.AsArray().Select(x=>x!.AsObject()).ToArray();
        Assert.Equal(2,res.Length);
        Assert.Equal(new[]{"attributed_to","code","defect","evidence","evidence_sha256","subject"},res[0].Select(kv=>kv.Key).OrderBy(k=>k,StringComparer.Ordinal));
        var p=res.Single(r=>(string?)r["code"]==BlissOperationsInspection.ProvenanceCode);
        Assert.Equal(BlissOperationsInspection.DefectToken(BlissOperationsInspection.ProvenanceCode,O3),(string?)p["defect"]);
        Assert.Equal(("IMMUTABLE_PROVENANCE_ATTESTATION","OPERATOR",e1),((string?)p["evidence"],(string?)p["attributed_to"],(string?)p["evidence_sha256"]));
        var h=res.Single(r=>(string?)r["code"]==BlissOperationsInspection.HeldRenderCode);
        Assert.Equal(("VALIDATED_PACKAGE_FOR_BOUND_ORDER","STAFF"),((string?)h["evidence"],(string?)h["attributed_to"]));
        // Tokens are opaque: no offer, exception or advertiser id appears anywhere on the wire.
        foreach(var id in new[]{O1,O2,O3,R1,R2,A,B})Assert.DoesNotContain(id.ToString("N"),json.ToJsonString());
        // Resolutions are bound into both digests.
        var without=BlissOperationsInspection.Project(Attested([Unattested(O1),Unattested(O2),new(B,true,false,false,null,null,Provenance:"LIVE_CUSTOMER",OfferId:O3)]),
            new(1,0,0,0,2,[R1],[new(R2,new string('d',64))]),Qa(),NoMatches,T,true);
        Assert.NotEqual((string?)json["observation_sha256"],(string?)without["observation_sha256"]);
    }

    [Fact]
    public void Incomplete_defect_lists_and_uninspected_sources_publish_nothing_that_could_close_a_record()
    {
        // A fact without an offer id: the count stands, the list is incomplete.
        var json=Node(BlissOperationsInspection.Project(Attested([Unattested(O1),new(A,true,false,false,null,null)]),new(2,0,0,0,2,[R1],null),Qa(),NoMatches,T,true));
        var byCode=Findings(json).ToDictionary(x=>(string)x["code"]!,x=>x);
        Assert.False((bool)byCode[BlissOperationsInspection.ProvenanceCode]["defects_complete"]!);Assert.Null(byCode[BlissOperationsInspection.ProvenanceCode]["defects"]);
        Assert.False((bool)byCode[BlissOperationsInspection.HeldRenderCode]["defects_complete"]!);   // 2 held, 1 id known
        // More than MaxDefects: no list.
        var many=Enumerable.Range(0,BlissOperationsInspection.MaxDefects+1).Select(i=>Unattested(Guid.NewGuid())).ToArray();
        Assert.False((bool)Findings(Node(BlissOperationsInspection.Project(Attested(many),NoRender,Qa(),NoMatches,T,true)))[0]["defects_complete"]!);
        // A non-resolvable code never carries defects.
        var match=Findings(Node(BlissOperationsInspection.Project(null,NoRender,Qa(),new(5,2),T,true))).Single(f=>(string?)f["code"]=="BLISS_MATCH_REVIEW_REQUIRED");
        Assert.Null(match["defects"]);Assert.False((bool)match["defects_complete"]!);
        // Evidence from a PARTIAL source (an unvalidated row) is not published.
        var partial=Node(BlissOperationsInspection.Project(Attested([Unattested(O1),new(A,false,false,false,null,null,MalformedOffer:true)],(O3,new string('c',64))),
            new(0,0,1,0,2,null,[new(R2,new string('d',64))]),Qa(),NoMatches,T,true));
        Assert.Empty(partial["resolutions"]!.AsArray());
        // Over the bound: nothing published rather than a partial list.
        var lots=Enumerable.Range(0,BlissOperationsInspection.MaxResolutions+1).Select(i=>(Guid.NewGuid(),new string('c',64))).ToArray();
        Assert.Empty(Node(BlissOperationsInspection.Project(Attested([],lots),NoRender,Qa(),NoMatches,T,true))["resolutions"]!.AsArray());
        Assert.Equal(new[]{BlissOperationsInspection.ProvenanceCode,BlissOperationsInspection.HeldRenderCode}.OrderBy(x=>x),BlissOperationsInspection.Resolvable.Keys.OrderBy(x=>x));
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
        Assert.Equal(new[]{"algorithm_version","basis","markets","reason","rule_requires_market_country","rule_version","status"},market.Select(kv=>kv.Key).OrderBy(k=>k,StringComparer.Ordinal));
        Assert.True(market.ContainsKey("rule_requires_market_country")&&market["rule_requires_market_country"] is null);
        var row=market["markets"]![0]!.AsObject();
        Assert.Equal(MarketSupplyDemand.RowKeys,row.Select(kv=>kv.Key));
        Assert.True(row.ContainsKey("supply_held_only")&&row["supply_held_only"] is null);
        var withFinding=JsonNode.Parse(JsonSerializer.Serialize<object>(BlissOperationsInspection.Project(Orders(0,UnattestedOffer),NoRender,Qa(),NoMatches,T,true),options))!;
        Assert.Equal(new[]{"accountable","basis","code","correction","count","defects","defects_complete","scope","severity","subject"},
            withFinding["findings"]![0]!.AsObject().Select(kv=>kv.Key).OrderBy(k=>k,StringComparer.Ordinal));
        // v3: explicit null defects and an always-present (possibly empty) resolutions list on the production wire.
        Assert.True(withFinding["findings"]![0]!.AsObject().ContainsKey("defects")&&withFinding["findings"]![0]!["defects"] is null);
        Assert.Empty(withFinding["resolutions"]!.AsArray());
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
