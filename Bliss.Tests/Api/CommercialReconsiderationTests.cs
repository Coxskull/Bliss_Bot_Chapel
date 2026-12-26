using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.Entities;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

public sealed class CommercialReconsiderationTests
{
    private static readonly RuleVersion Rule = new()
    {
        Id = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), Version = "v-test", IsActive = true,
        DocumentJson = """{"minAudienceSize":1000,"requireOpportunityMarketCountry":true,"requireLanguageOverlap":true,"prohibitedCategories":["tobacco"]}"""
    };
    private static AdvertiserOpportunity Opp(int n, string country = "PH", string? language = "en", string? category = null) =>
        new() { Id = Guid.Parse($"00000000-0000-4000-8000-0000000000{n:00}"), Name = "o" + n, Status = "ACTIVE", MarketCountryCode = country, Language = language, Category = category };
    private static Creator Creator(int n, string? country = "PH", string? language = "en", int? audience = 5000) =>
        new() { Id = Guid.Parse($"10000000-0000-4000-8000-0000000000{n:00}"), Name = "c" + n, CountryCode = country, PrimaryLanguage = language, AudienceSize = audience };

    [Fact]
    public void Retained_demand_is_reconsidered_with_the_active_rule_without_inventing_unknowns()
    {
        var demand = new[] { Opp(1), Opp(2, country: "CO", language: "es"), Opp(3, category: "tobacco") };
        var supply = new[] { Creator(1), Creator(2, audience: null), Creator(3, country: "CO", language: "es") };
        var existing = new HashSet<(Guid, Guid)> { (demand[0].Id, supply[0].Id) };
        var r = CommercialReconsideration.Reconsider(demand, supply, existing, Rule);

        Assert.Equal(CommercialReconsideration.Schema, r.Schema);
        Assert.Equal((3, 3, 8, 1), (r.DemandConsidered, r.SupplyConsidered, r.PairsEvaluated, r.AlreadyPaired));
        Assert.False(r.MatchFormed); Assert.False(r.ContactAuthorized); Assert.False(r.QuoteAuthorized);
        // Already-paired PH/PH is skipped; prohibited category never appears.
        Assert.DoesNotContain(r.Candidates, c => c.OpportunityId == demand[0].Id && c.CreatorId == supply[0].Id);
        Assert.DoesNotContain(r.Candidates, c => c.OpportunityId == demand[2].Id);
        // CO/es demand with the CO/es creator is a newly qualifying APPROVED pair and ranks first.
        Assert.Equal((demand[1].Id, supply[2].Id, "APPROVED"), (r.Candidates[0].OpportunityId, r.Candidates[0].CreatorId, r.Candidates[0].MatchStatus));
        // Unknown audience stays REVIEW_REQUIRED with a reason; it is never scored as a pass.
        var unknown = r.Candidates.Single(c => c.OpportunityId == demand[0].Id && c.CreatorId == supply[1].Id);
        Assert.Equal("REVIEW_REQUIRED", unknown.MatchStatus);
        Assert.NotEmpty(unknown.ReviewReasons);
        Assert.All(r.Candidates, c => { Assert.Equal(Rule.Id, c.RuleVersionId); Assert.Matches("^[0-9a-f]{64}$", c.EvidenceSha256); });
        Assert.Equal(r.Candidates.Count, r.Candidates.Select(c => c.EvidenceSha256).Distinct().Count());
        // Deterministic: same inputs, same answer.
        Assert.Equal(r.Candidates.Select(c => c.EvidenceSha256), CommercialReconsideration.Reconsider(demand, supply, existing, Rule).Candidates.Select(c => c.EvidenceSha256));
    }

    // AGM-015 T09: reviewed evidence is bound to the evaluator semantics that produced it. Evidence hashed without the
    // algorithm (as before 2.1.0) or under another algorithm never equals what current code recomputes, so staff
    // formation answers 409 and the automatic pass counts it STALE; nothing is formed from it.
    [Fact]
    public void Candidate_evidence_digest_binds_the_algorithm_version()
    {
        var r = CommercialReconsideration.Reconsider([Opp(1)], [Creator(2, audience: null)], new HashSet<(Guid, Guid)>(), Rule);
        var c = Assert.Single(r.Candidates);
        Assert.Equal(Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion, r.AlgorithmVersion);
        var json = CommercialReconsideration.EvidenceJson(c.OpportunityId, c.CreatorId, c.RuleVersionId, c.MatchStatus, c.OverallScore, c.ConfidenceScore, c.ReviewReasons);
        Assert.Contains("\"algorithmVersion\":\"" + Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion + "\"", json);
        Assert.Equal(Sha(json), c.EvidenceSha256);
        var legacy = System.Text.Json.JsonSerializer.Serialize(new { opportunityId = c.OpportunityId, creatorId = c.CreatorId, ruleVersionId = c.RuleVersionId,
            c.MatchStatus, c.OverallScore, c.ConfidenceScore, reasons = c.ReviewReasons });
        Assert.NotEqual(Sha(legacy), c.EvidenceSha256);
        Assert.NotEqual(Sha(json.Replace(Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion, "deterministic-rules/2.0.0")), c.EvidenceSha256);
    }

    private static string Sha(string s) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    // AGM-015 T09: hosted receipts are count-only and keep unknown distinct from zero.
    [Fact]
    public void Pass_receipt_is_count_only_and_never_turns_unknown_into_zero()
    {
        var t = new DateTime(2026, 12, 9, 3, 0, 0, DateTimeKind.Utc);
        var match = Guid.Parse("33333333-0000-4000-8000-000000000001");
        var done = LatentReconsiderationMission.ReceiptLine(new(t, t.AddMilliseconds(42), "INTERVAL+FACTORY_RESEARCH_LEADS_REREAD:PH,RO", "COMPLETED", null, true,
            0, 0, 0, 0, 0, 0, []));
        Assert.Contains("status=COMPLETED complete=true trigger=INTERVAL+FACTORY_RESEARCH_LEADS_REREAD:PH,RO", done);
        Assert.Contains("candidates=0 formed=0 alreadyFormed=0 stale=0 contended=0 deferred=0 durationMs=42", done);
        Assert.Contains("algorithm=" + Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion, done);
        var skipped = LatentReconsiderationMission.ReceiptLine(new(t, t.AddMilliseconds(5), "STARTUP", "SKIPPED_FAIL_CLOSED", "Reconsideration page bound exceeded; nothing evaluated.",
            false, null, null, null, null, null, null, []));
        Assert.Contains("candidates=unknown formed=unknown alreadyFormed=unknown stale=unknown contended=unknown deferred=unknown", skipped);
        Assert.DoesNotContain("=0", skipped);
        var formed = LatentReconsiderationMission.ReceiptLine(new(t, t, "EVENT\nforged=1 <x>", "COMPLETED", null, true, 1, 1, 0, 0, 0, 0, [match]));
        Assert.DoesNotContain(match.ToString(), formed); Assert.DoesNotContain(match.ToString("N"), formed);
        Assert.Contains("trigger=EVENTforged1x ", formed);
        Assert.Contains("unknown", LatentReconsiderationMission.ReceiptLine(LatentReconsiderationMission.FailedBeforeLoad(t, "INTERVAL")));
    }

    [Fact]
    public void Bounds_and_missing_rule_documents_fail_closed()
    {
        Assert.Throws<InvalidOperationException>(() => CommercialReconsideration.Reconsider(
            Enumerable.Range(1, CommercialReconsideration.MaxDemand + 1).Select(i => Opp(i % 99)).ToArray(), [], new HashSet<(Guid, Guid)>(), Rule));
        Assert.Throws<InvalidOperationException>(() => CommercialReconsideration.Reconsider([], [], new HashSet<(Guid, Guid)>(), new RuleVersion { DocumentJson = null }));
        var empty = CommercialReconsideration.Reconsider([], [], new HashSet<(Guid, Guid)>(), Rule);
        Assert.Empty(empty.Candidates);
    }

    [Fact]
    public void Reconsideration_route_is_exact_staff_get_only() => ExactStaffGet("/api/internal/commercial-opportunities/reconsideration");

    [Fact]
    public void Offer_provenance_route_is_exact_staff_post_only()
    {
        const string path = "/api/internal/creative-preparation/starter-offer-provenance";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        var b = new StarterOfferProvenance.Binding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        WeddingPlannerAuditEvent Row(string outcome, string basis, Guid? workspace = null) => new()
        {
            Id = StarterOfferProvenance.Id(b.OfferId), AdvertiserId = b.AdvertiserId, WorkspaceId = workspace ?? b.WorkspaceId,
            Action = StarterOfferProvenance.Action, ActorType = "OPERATOR", ActorLabel = "op", Outcome = outcome,
            Detail = StarterOfferProvenance.Detail(b, basis, new string('a', 64))
        };
        Assert.Equal(StarterOfferProvenance.Live, StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Live, StarterOfferProvenance.CustomerBasis)));
        Assert.Equal(StarterOfferProvenance.Test, StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Test, StarterOfferProvenance.OwnerBasis)));
        Assert.Equal(StarterOfferProvenance.Test, StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Test, StarterOfferProvenance.TestSubjectBasis)));
        // Wrong basis for the outcome, other workspace, or another offer never reads as attested.
        Assert.Null(StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Live, StarterOfferProvenance.OwnerBasis)));
        Assert.Null(StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Test, StarterOfferProvenance.CustomerBasis)));
        Assert.Null(StarterOfferProvenance.Read(b, Row(StarterOfferProvenance.Live, StarterOfferProvenance.CustomerBasis, Guid.NewGuid())));
        Assert.Null(StarterOfferProvenance.Read(b with { OfferId = Guid.NewGuid() }, Row(StarterOfferProvenance.Live, StarterOfferProvenance.CustomerBasis)));
        Assert.Null(StarterOfferProvenance.Read(b with { CampaignId = Guid.NewGuid() }, Row(StarterOfferProvenance.Live, StarterOfferProvenance.CustomerBasis)));
    }

    [Fact]
    public void Research_leads_route_is_exact_staff_get_only() => ExactStaffGet("/api/internal/commercial-opportunities/research-leads");

    private static readonly DateTimeOffset LeadsNow = DateTimeOffset.Parse("2026-12-05T00:20:00Z");
    private static System.Text.Json.JsonElement Leads(string rows, int matched, int listed, bool truncated, string byMarket, string byIndustry,
        string generated = "2026-12-05T00:18:00.000Z", string market = "PH", string outreach = "false") => System.Text.Json.JsonDocument.Parse(
        "{\"schema\":\"alpha.research-leads/v1\",\"generatedAt\":\"" + generated + "\",\"market\":\"" + market + "\",\"leads\":[" + rows +
        "],\"summary\":{\"matched\":" + matched + ",\"listed\":" + listed + ",\"truncated\":" + (truncated ? "true" : "false") +
        ",\"byMarket\":" + byMarket + ",\"byIndustry\":" + byIndustry + "},\"consent\":\"NONE_RESEARCH_LEADS_ONLY\",\"outreachAuthorized\":" + outreach + "}").RootElement;
    private static string Row(Guid id, string industry = "HOTEL", string stage = "NOT_CONTACTED", string extra = "", string observed = "2026-12-04T10:00:00.000Z") =>
        "{\"discovery_id\":\"" + id + "\",\"review_id\":\"" + Guid.NewGuid() + "\",\"market\":\"PH\",\"industry\":\"" + industry +
        "\",\"contact_stage\":\"" + stage + "\",\"verification\":\"VERIFIED\",\"contact_data\":\"COMPLETE\",\"classification\":\"RESEARCH_LEAD\",\"observed_at_utc\":\"" + observed + "\"" + extra + "}";

    private static System.Text.Json.JsonElement LeadsV2(string rows, int matched, int listed, bool truncated, string byMarket, string byIndustry, string distinct) =>
        System.Text.Json.JsonDocument.Parse(Leads(rows, matched, listed, truncated, byMarket, byIndustry).GetRawText()
            .Replace("\"schema\":\"alpha.research-leads/v1\"", "\"schema\":\"alpha.research-leads/v2\"")
            .Replace("\"truncated\":" + (truncated ? "true" : "false") + ",", "\"truncated\":" + (truncated ? "true" : "false") + ",\"distinctBusinesses\":" + distinct + ",")).RootElement;
    private static string Dup(Guid? of) => ",\"duplicate_of\":" + (of is Guid g ? "\"" + g + "\"" : "null");

    [Fact]
    public void Research_leads_v2_carry_canonical_business_identity_and_exact_distinct_counts()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid();
        var rows = Row(a, extra: Dup(null)) + "," + Row(b, extra: Dup(a)) + "," + Row(c, "RESTAURANT_CAFE", extra: Dup(null));
        const string byMarket = "{\"PH\":3}", byIndustry = "{\"HOTEL\":2,\"RESTAURANT_CAFE\":1}";
        var ok = ResearchLeadMatching.Parse(LeadsV2(rows, 3, 3, false, byMarket, byIndustry, "2"), "PH", LeadsNow)!;
        Assert.True(ok.CanonicalIdentity);
        Assert.Equal(2, ok.DistinctBusinesses);
        Assert.Equal(a, ok.Leads.Single(l => l.DiscoveryId == b).DuplicateOf);
        Assert.Null(ok.Leads.Single(l => l.DiscoveryId == a).DuplicateOf);
        // v1 stays exactly v1: no identity, no distinct count.
        var v1 = ResearchLeadMatching.Parse(Leads(Row(a), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}"), "PH", LeadsNow)!;
        Assert.False(v1.CanonicalIdentity); Assert.Null(v1.DistinctBusinesses);
        // Refusals: wrong distinct count, missing/unknown key shapes, self reference, chain, unlisted representative, v1 rows under v2.
        Assert.Null(ResearchLeadMatching.Parse(LeadsV2(rows, 3, 3, false, byMarket, byIndustry, "3"), "PH", LeadsNow));
        Assert.Null(ResearchLeadMatching.Parse(LeadsV2(rows, 3, 3, false, byMarket, byIndustry, "null"), "PH", LeadsNow));
        Assert.Null(ResearchLeadMatching.Parse(LeadsV2(Row(a, extra: Dup(a)), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}", "1"), "PH", LeadsNow));
        Assert.Null(ResearchLeadMatching.Parse(LeadsV2(Row(a, extra: Dup(b)) + "," + Row(b, extra: Dup(c)), 2, 2, false, "{\"PH\":2}", "{\"HOTEL\":2}", "1"), "PH", LeadsNow));
        Assert.Null(ResearchLeadMatching.Parse(LeadsV2(Row(a, extra: Dup(null)) + "," + Row(b, extra: Dup(c)), 2, 2, false, "{\"PH\":2}", "{\"HOTEL\":2}", "1"), "PH", LeadsNow));
        Assert.Null(ResearchLeadMatching.Parse(LeadsV2(Row(a), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}", "1"), "PH", LeadsNow));
        Assert.Null(ResearchLeadMatching.Parse(LeadsV2(Row(a, extra: ",\"duplicate_of\":\"x\""), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}", "1"), "PH", LeadsNow));
        // A v1 envelope may not carry v2 fields.
        Assert.Null(ResearchLeadMatching.Parse(Leads(Row(a, extra: Dup(null)), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}"), "PH", LeadsNow));
        // Matching output carries the canonical identity through.
        var matched = System.Text.Json.JsonSerializer.SerializeToElement(ResearchLeadMatching.Match(ok, null), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(a.ToString(), matched.EnumerateArray().Single(x => x.GetProperty("discoveryId").GetGuid() == b).GetProperty("duplicateOf").GetString());
    }

    [Fact]
    public void Research_leads_enforce_the_exact_481_contract()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var two = Row(a) + "," + Row(b, "RESTAURANT_CAFE", "SENT_DELIVERY_UNKNOWN");
        const string byMarket = "{\"PH\":2}", byIndustry = "{\"HOTEL\":1,\"RESTAURANT_CAFE\":1}";
        var ok = ResearchLeadMatching.Parse(Leads(two, 2, 2, false, byMarket, byIndustry), "PH", LeadsNow)!;
        Assert.Equal((2, false, 2), (ok.Matched, ok.Truncated, ok.Leads.Count));
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 2, false, byMarket, byIndustry), "RO", LeadsNow));                  // market mismatch
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 2, false, byMarket, byIndustry, market: "US"), "US", LeadsNow));    // outside 7 markets
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 2, false, byMarket, byIndustry, generated: "2026-12-05T00:10:00.000Z"), "PH", LeadsNow)); // stale
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 2, false, byMarket, byIndustry, generated: "2026-12-05T00:30:00.000Z"), "PH", LeadsNow)); // future
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 2, false, byMarket, byIndustry, outreach: "true"), "PH", LeadsNow));      // authority
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 3, 2, false, byMarket, byIndustry), "PH", LeadsNow));                     // matched != listed untruncated
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 1, false, byMarket, byIndustry), "PH", LeadsNow));                     // listed != rows
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 2, true, byMarket, byIndustry), "PH", LeadsNow));                      // truncated flag
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 2, false, "null", byIndustry), "PH", LeadsNow));                       // null totals untruncated
        Assert.Null(ResearchLeadMatching.Parse(Leads(two, 2, 2, false, byMarket, "{\"HOTEL\":2}"), "PH", LeadsNow));              // totals mismatch
        Assert.Null(ResearchLeadMatching.Parse(Leads(Row(a, extra: ",\"name\":\"x\""), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}"), "PH", LeadsNow)); // identity
        Assert.Null(ResearchLeadMatching.Parse(Leads(Row(a, stage: "QUALIFIED"), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}"), "PH", LeadsNow)); // stage
        Assert.Null(ResearchLeadMatching.Parse(Leads(Row(a, "KARAOKE"), 1, 1, false, "{\"PH\":1}", "{\"KARAOKE\":1}"), "PH", LeadsNow)); // industry key
        Assert.Null(ResearchLeadMatching.Parse(Leads(Row(Guid.Empty), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}"), "PH", LeadsNow)); // empty GUID
        Assert.Null(ResearchLeadMatching.Parse(Leads(Row(a, observed: "2026-12-05T01:00:00.000Z"), 1, 1, false, "{\"PH\":1}", "{\"HOTEL\":1}"), "PH", LeadsNow)); // future observation
        Assert.Null(ResearchLeadMatching.Parse(Leads(Row(a) + "," + Row(a), 2, 2, false, byMarket, "{\"HOTEL\":2}"), "PH", LeadsNow)); // duplicate
        var rows21 = string.Join(",", Enumerable.Range(0, 21).Select(_ => Row(Guid.NewGuid())));
        Assert.Null(ResearchLeadMatching.Parse(Leads(rows21, 21, 21, true, "{\"PH\":21}", "{\"HOTEL\":21}"), "PH", LeadsNow)); // more than 20 rows
        var rows20 = string.Join(",", Enumerable.Range(0, 20).Select(_ => Row(Guid.NewGuid())));
        var cut = ResearchLeadMatching.Parse(Leads(rows20, 25, 20, true, "{\"PH\":25}", "{\"HOTEL\":20,\"OTHER\":5}"), "PH", LeadsNow)!;
        Assert.Equal((25, true, 20), (cut.Matched, cut.Truncated, cut.Leads.Count));
        // Grouped totals are null only above the producer's 500-row read, and the market tally must be {market: matched}.
        Assert.Null(ResearchLeadMatching.Parse(Leads(rows20, 25, 20, true, "null", "null"), "PH", LeadsNow));
        Assert.NotNull(ResearchLeadMatching.Parse(Leads(rows20, 501, 20, true, "null", "null"), "PH", LeadsNow));
        Assert.Null(ResearchLeadMatching.Parse(Leads(rows20, 501, 20, true, "{\"PH\":501}", "{\"HOTEL\":501}"), "PH", LeadsNow));
        Assert.Null(ResearchLeadMatching.Parse(Leads(rows20, 25, 20, true, "{\"RO\":25}", "{\"HOTEL\":25}"), "PH", LeadsNow));
        Assert.NotNull(ResearchLeadMatching.Parse(Leads("", 0, 0, false, "{}", "{}"), "PH", LeadsNow));

        var supply = new ResearchLeadMatching.Supply([new(Guid.NewGuid(), "Manila creator", "en", 2)], true);
        var json = System.Text.Json.JsonSerializer.Serialize(ResearchLeadMatching.Match(ok, supply));
        Assert.Contains("Manila creator", json);
        Assert.Contains("\"commercialMatch\":false", json);
        Assert.Contains("\"industryFit\":\"UNAVAILABLE\"", json);   // industry evidence not read: unknown, not none
        Assert.Contains("MARKET_ONLY_ALL_VERIFIED_AVAILABLE_INVENTORY", json);
        Assert.Contains("NO_VERIFIED_AVAILABLE_INVENTORY_IN_MARKET", System.Text.Json.JsonSerializer.Serialize(ResearchLeadMatching.Match(ok, new([], true))));
        Assert.Contains("CREATOR_SUPPLY_UNAVAILABLE", System.Text.Json.JsonSerializer.Serialize(ResearchLeadMatching.Match(ok, null)));
        Assert.Contains("MARKET_ONLY_TOP_5_BY_AVAILABLE_SLOTS", System.Text.Json.JsonSerializer.Serialize(ResearchLeadMatching.Match(ok, supply with { Complete = false })));

        // Industry shortlists come only from active reviewed evidence; OTHER is never a positive fit.
        var hotelCreator = new ResearchLeadMatching.Supply([new(Guid.NewGuid(), "Evidenced hotel creator", "en", 1)], true);
        var industry = new Dictionary<string, ResearchLeadMatching.Supply?> { ["HOTEL"] = hotelCreator, ["RESTAURANT_CAFE"] = new([], true) };
        var leads = System.Text.Json.JsonSerializer.SerializeToNode(ResearchLeadMatching.Match(ok, supply, industry))!.AsArray();
        var hotel = leads.Single(x => x!["industry"]!.GetValue<string>() == "HOTEL")!;
        var cafe = leads.Single(x => x!["industry"]!.GetValue<string>() == "RESTAURANT_CAFE")!;
        Assert.Equal("EVIDENCED", hotel["industryFit"]!.GetValue<string>());
        Assert.Contains("Evidenced hotel creator", hotel["industryCandidates"]!.ToJsonString());
        Assert.Equal("MARKET_AND_EVIDENCED_INDUSTRY_ALL_AVAILABLE", hotel["industryCandidateBasis"]!.GetValue<string>());
        Assert.False(hotel["commercialMatch"]!.GetValue<bool>());
        Assert.Equal("NOT_EVIDENCED", cafe["industryFit"]!.GetValue<string>());
        Assert.Null(cafe["industryCandidates"]);
        Assert.Contains("Manila creator", cafe["candidateCreators"]!.ToJsonString());   // market-only fallback stays labelled
        var other = ResearchLeadMatching.Parse(Leads(Row(Guid.NewGuid(), "OTHER"), 1, 1, false, "{\"PH\":1}", "{\"OTHER\":1}"), "PH", LeadsNow)!;
        Assert.Contains("NOT_APPLICABLE_OTHER", System.Text.Json.JsonSerializer.Serialize(ResearchLeadMatching.Match(other, supply, industry)));
        Assert.Contains("\"industryFit\":\"UNAVAILABLE\"", System.Text.Json.JsonSerializer.Serialize(
            ResearchLeadMatching.Match(ok, supply, new Dictionary<string, ResearchLeadMatching.Supply?> { ["HOTEL"] = null })));
    }

    [Fact]
    public void Creator_industry_evidence_is_validated_and_routes_are_exact_staff_only()
    {
        var digest = new string('a', 64);
        Assert.Null(CreatorIndustryEvidenceStore.Validate("HOTEL", "review:2026-12-05/creator-media-kit", digest));
        Assert.Equal("INDUSTRY_NOT_ALLOWED", CreatorIndustryEvidenceStore.Validate("OTHER", "ref", digest));
        Assert.Equal("INDUSTRY_NOT_ALLOWED", CreatorIndustryEvidenceStore.Validate("hotel", "ref", digest));
        Assert.Equal("EVIDENCE_REFERENCE_INVALID", CreatorIndustryEvidenceStore.Validate("HOTEL", " ", digest));
        Assert.Equal("EVIDENCE_REFERENCE_INVALID", CreatorIndustryEvidenceStore.Validate("HOTEL", "a\nb", digest));
        Assert.Equal("EVIDENCE_DIGEST_INVALID", CreatorIndustryEvidenceStore.Validate("HOTEL", "ref", digest.ToUpperInvariant()));
        Assert.Equal(ResearchLeadMatching.Industries.Where(x => x != "OTHER").OrderBy(x => x), CreatorIndustryEvidenceStore.Industries.OrderBy(x => x));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-opportunities/creator-industry")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-opportunities/creator-industry"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-opportunities/creator-industry/revoke"), staffCreativePreparationEnabled: true));
        foreach (var path in new[] { "/api/internal/commercial-opportunities/creator-industry", "/api/internal/commercial-opportunities/creator-industry/revoke" })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
        }
    }

    [Fact]
    public void Order_ledger_route_is_exact_staff_get_only() => ExactStaffGet("/api/internal/commercial-opportunities/orders");

    [Fact]
    public void Custom_quote_order_readback_opens_only_with_the_commercial_review_lane_and_writes_stay_closed()
    {
        const string path = "/api/internal/custom-quote-desk/orders";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path)));
        // Staff preparation alone (and the restricted preview) still does not open it.
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), commercialReviewStaffEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), commercialReviewStaffEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path + "/x"), commercialReviewStaffEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/custom-quote-desk/ORDERS"), commercialReviewStaffEnabled: true));
        foreach (var write in new[] { "issue", "reconcile", "production-orders" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/custom-quote-desk/" + write),
                commercialReviewStaffEnabled: true, staffCreativePreparationEnabled: true, staffCreativeReadinessEnabled: true), write);
    }

    private static void ExactStaffGet(string path)
    {
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path + "/x"), staffCreativePreparationEnabled: true));
    }
}
