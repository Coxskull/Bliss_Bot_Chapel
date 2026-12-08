using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Bliss.Api.Contracts;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Domain.CreativeAcademy;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

public sealed class AcademyProductionTests : IClassFixture<WeddingPlannerOidcFactory>
{
    public const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private readonly WeddingPlannerOidcFactory factory;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public AcademyProductionTests(WeddingPlannerOidcFactory factory) => this.factory = factory;
    private sealed record BrandWrite(WeddingPlannerBrandDna Revision);
    private sealed record BriefWrite(AcademyProductionBrief Brief, bool IsReplay, bool CampaignReady, string Delivery);
    private sealed record CandidateWrite(AcademyProductionCandidate Candidate, bool IsReplay);
    private sealed record ReviewWrite(AcademyProductionReview Review, bool IsReplay, bool CampaignReady);
    private sealed record History(AcademyProductionBrief Brief, List<AcademyProductionCandidate> Candidates,
        List<AcademyProductionReview> Reviews, bool CampaignReady, string Delivery);
    private static string Path(Guid workspace) => $"/api/wedding-planner/workspaces/{workspace}/production";
    private async Task<HttpClient> Client(string roles, Guid? advertiser = null, Guid? reviewWorkspace = null)
    {
        var client = factory.CreateSecureClient();
        client.DefaultRequestHeaders.Add("X-Test-Name", $"Production Tester {Guid.NewGuid():N}");
        client.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        if (advertiser.HasValue) client.DefaultRequestHeaders.Add("X-Test-Advertiser-Id", advertiser.Value.ToString());
        if (reviewWorkspace.HasValue) client.DefaultRequestHeaders.Add("X-Test-Review-Workspaces", reviewWorkspace.Value.ToString());
        var session = await client.GetFromJsonAsync<SessionResponse>("/api/auth/session");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", session!.CsrfToken);
        return client;
    }
    private async Task<(HttpClient Client, Guid Workspace, Guid Brand, Guid Advertiser)> Setup(bool confirm = true)
    {
        var advertiser = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            db.Advertisers.Add(new Advertiser { Id = advertiser, Name = "TEST Production", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var client = await Client("bliss.advertiser", advertiser);
        var opened = await client.PostAsJsonAsync("/api/wedding-planner/workspaces", new OpenWeddingPlannerWorkspaceRequest(advertiser, "PRODUCTION_TEST", Guid.NewGuid().ToString()));
        opened.EnsureSuccessStatusCode();
        var workspace = (await opened.Content.ReadFromJsonAsync<WeddingPlannerWorkspaceDto>())!.WorkspaceId;
        var draft = await client.PostAsJsonAsync($"/api/wedding-planner/workspaces/{workspace}/brand-dna",
            new SaveBrandDnaRequest(new BrandDnaFields("TEST Independent Pharmacy", "pharmacy", "Taipei, Taiwan", "English", "Gold", "Montserrat", "Build neighborhood awareness", "No medical claims"), 0, "draft"));
        draft.EnsureSuccessStatusCode();
        var brand = (await draft.Content.ReadFromJsonAsync<BrandWrite>())!.Revision.Id;
        if (confirm)
        {
            var response = await client.PostAsJsonAsync($"/api/wedding-planner/workspaces/{workspace}/brand-dna/confirm", new ConfirmBrandDnaRequest(1, "confirm"));
            response.EnsureSuccessStatusCode(); brand = (await response.Content.ReadFromJsonAsync<BrandWrite>())!.Revision.Id;
        }
        return (client, workspace, brand, advertiser);
    }
    private async Task<AcademyProductionBrief> Brief(HttpClient client, Guid workspace, Guid brand)
    {
        var response = await client.PostAsJsonAsync(Path(workspace) + "/briefs", new CreateProductionBrief(brand, "pharmacy", "Your neighborhood wellness partner", "Visit our store", "brief"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<BriefWrite>())!.Brief;
    }
    private static RecordProductionReview Review(int version, string decision = "PASS", string key = "review") =>
        new(version, decision, "PASS", "PASS", "PASS", "PASS", false, "Human checked brand, reference parity, originality and local context.", "Keep the lighting", decision == "REVISE" ? "Repair the headline" : "", key);

    [Fact]
    public async Task Confirmed_brand_brief_preserves_recipe_and_reference_provenance_on_resume()
    {
        var (client, workspace, brand, _) = await Setup();
        var brief = await Brief(client, workspace, brand);
        Assert.Equal(brand, brief.BrandDnaId);
        var snapshot = JsonSerializer.Deserialize<WeddingPlannerBrandDna>(brief.BrandSnapshotJson, Json)!;
        Assert.Equal(2, snapshot.Version); Assert.Equal("Gold", snapshot.Colors);
        var spec = JsonSerializer.Deserialize<ProductionBrief>(brief.ProductionBriefJson, Json)!;
        Assert.Equal("Montserrat", spec.FontFamily); Assert.Contains("No medical claims", spec.Requirements);
        Assert.Equal(ReferenceLibrary.QualityDnaVersion, spec.QualityDnaVersion);
        Assert.Single(spec.Retrieval.Selected);
        Assert.Equal(brief.ReferenceId, spec.Retrieval.Selected[0].ReferenceId);
        using (var scope = factory.Services.CreateScope())
        {
            var refs = scope.ServiceProvider.GetRequiredService<BlueprintPhaseService>();
            var file = refs.OpenReference(brief.ReferenceId)!;
            Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file.FullPath))).ToLowerInvariant(), brief.ReferenceSha256);
        }
        var duplicate = await client.PostAsJsonAsync(Path(workspace) + "/briefs", new CreateProductionBrief(brand, "pharmacy", brief.Headline, brief.Cta, "brief"));
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.True((await duplicate.Content.ReadFromJsonAsync<BriefWrite>())!.IsReplay);
        var changed = await client.PostAsJsonAsync(Path(workspace) + "/briefs", new CreateProductionBrief(brand, "pharmacy", "Changed", brief.Cta, "brief"));
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        var newDraft = await client.PostAsJsonAsync($"/api/wedding-planner/workspaces/{workspace}/brand-dna", new SaveBrandDnaRequest(
            new BrandDnaFields("New brand", "pharmacy", "Taipei", "English", "Burgundy", "", "New goal", ""), 2, "new-direction"));
        newDraft.EnsureSuccessStatusCode();
        var resumed = await client.GetFromJsonAsync<History>($"{Path(workspace)}/briefs/{brief.Id}");
        Assert.Equal(brief.ProductionBriefJson, resumed!.Brief.ProductionBriefJson);
        Assert.False(resumed.CampaignReady); Assert.Equal("NOT_SENT", resumed.Delivery);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Path(workspace) + "/briefs", new CreateProductionBrief(brand, "pharmacy", "New", "Visit", "new"))).StatusCode);
    }

    [Fact]
    public async Task Draft_brand_and_unsupported_family_are_refused()
    {
        var (client, workspace, brand, _) = await Setup(false);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Path(workspace) + "/briefs", new CreateProductionBrief(brand, "pharmacy", "Headline", "Visit", "draft"))).StatusCode);
        var confirmed = await client.PostAsJsonAsync($"/api/wedding-planner/workspaces/{workspace}/brand-dna/confirm", new ConfirmBrandDnaRequest(1, "confirm"));
        confirmed.EnsureSuccessStatusCode(); brand = (await confirmed.Content.ReadFromJsonAsync<BrandWrite>())!.Revision.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Path(workspace) + "/briefs", new CreateProductionBrief(brand, "unsupported-family", "Headline", "Visit", "missing"))).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<List<AcademyProductionBrief>>(Path(workspace) + "/briefs"))!);
    }

    [Fact]
    public async Task Candidates_reviews_and_revisions_are_durable_and_never_campaign_approval()
    {
        var (client, workspace, brand, _) = await Setup();
        var brief = await Brief(client, workspace, brand);
        var path = $"{Path(workspace)}/briefs/{brief.Id}";
        var request = new SubmitProductionCandidate(0, "First draft", "Independent candidate", Pixel, "candidate");
        var saved = await client.PostAsJsonAsync(path + "/candidates", request);
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        Assert.DoesNotContain("imageBytes", await saved.Content.ReadAsStringAsync());
        var candidate = (await saved.Content.ReadFromJsonAsync<CandidateWrite>())!.Candidate;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path + "/candidates", request)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/candidates", request with { Notes = "Changed" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/candidates", request with { IdempotencyKey = "stale" })).StatusCode);
        var image = await client.GetAsync($"{path}/candidates/{candidate.Id}/image");
        Assert.Equal(Convert.FromBase64String(Pixel), await image.Content.ReadAsByteArrayAsync());
        Assert.Contains("no-store", image.Headers.CacheControl!.ToString());
        var reviewPath = $"{path}/candidates/{candidate.Id}/reviews";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(reviewPath, Review(0))).StatusCode);
        var reviewer = await Client("bliss.admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.PostAsJsonAsync(reviewPath, Review(0) with { QualityParity = "FAIL" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.PostAsJsonAsync(reviewPath, Review(0) with { CriticalDefect = true })).StatusCode);
        var assessed = await reviewer.PostAsJsonAsync(reviewPath, Review(0, "REVISE"));
        Assert.Equal(HttpStatusCode.Created, assessed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reviewer.PostAsJsonAsync(reviewPath, Review(0, "REVISE"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await reviewer.PostAsJsonAsync(reviewPath, Review(0, "PASS", "stale"))).StatusCode);
        var passed = await reviewer.PostAsJsonAsync(reviewPath, Review(1, "PASS", "pass"));
        Assert.Equal(HttpStatusCode.Created, passed.StatusCode);
        Assert.False((await passed.Content.ReadFromJsonAsync<ReviewWrite>())!.CampaignReady);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(path + "/candidates", request with { ExpectedVersion = 1, Label = "Revision", IdempotencyKey = "new" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await reviewer.PostAsJsonAsync(reviewPath, Review(2, "PASS", "old-candidate"))).StatusCode);
        var history = await client.GetFromJsonAsync<History>(path);
        Assert.Equal(2, history!.Candidates.Count); Assert.Equal(2, history.Reviews.Count);
        Assert.All(history.Reviews, x => Assert.Equal(candidate.Id, x.CandidateId));
        Assert.False(history.CampaignReady);
        var audit = await client.GetFromJsonAsync<List<WeddingPlannerAuditEventDto>>($"/api/wedding-planner/workspaces/{workspace}/audit");
        Assert.NotNull(audit);
        Assert.Equal(2, audit.Count(x => x.Action == "PRODUCTION_CANDIDATE_SAVED"));
        Assert.Equal(2, audit.Count(x => x.Action == "PRODUCTION_REVIEW_RECORDED"));
    }

    [Fact]
    public async Task Cross_tenant_private_asset_access_and_invalid_uploads_are_refused()
    {
        var (owner, workspace, brand, _) = await Setup();
        var (other, otherWorkspace, _, _) = await Setup();
        var brief = await Brief(owner, workspace, brand);
        var path = $"{Path(workspace)}/briefs/{brief.Id}";
        var upload = new SubmitProductionCandidate(0, "Private", "", Pixel, "private");
        var created = await owner.PostAsJsonAsync(path + "/candidates", upload);
        created.EnsureSuccessStatusCode(); var candidate = (await created.Content.ReadFromJsonAsync<CandidateWrite>())!.Candidate;
        var imagePath = $"{path}/candidates/{candidate.Id}/image";
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(imagePath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(path + "/candidates", upload)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{Path(otherWorkspace)}/briefs/{brief.Id}")).StatusCode);
        var anonymous = factory.CreateSecureClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(imagePath)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path + "/candidates", upload with { ImageBase64 = "not base64", ExpectedVersion = 1, IdempotencyKey = "invalid" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path + "/candidates", upload with { ImageBase64 = Convert.ToBase64String("<svg></svg>"u8.ToArray()), ExpectedVersion = 1, IdempotencyKey = "svg" })).StatusCode);
        owner.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path + "/candidates", upload)).StatusCode);
    }

    [Fact]
    public async Task Standalone_reviewer_may_assess_only_scoped_candidate_evidence_not_advertiser_writes()
    {
        var (owner, workspace, brand, advertiser) = await Setup();
        var (other, otherWorkspace, otherBrand, _) = await Setup();
        var brief = await Brief(owner, workspace, brand);
        var otherBrief = await Brief(other, otherWorkspace, otherBrand);
        var basePath = $"{Path(workspace)}/briefs/{brief.Id}";
        var created = await owner.PostAsJsonAsync(basePath + "/candidates",
            new SubmitProductionCandidate(0, "Review sample", "", Pixel, "review-sample"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var candidate = (await created.Content.ReadFromJsonAsync<CandidateWrite>())!.Candidate;

        using var reviewer = await Client("bliss.reviewer", reviewWorkspace: workspace); // explicitly assigned, no advertiser_id
        using var unassigned = await Client("bliss.reviewer");
        using var wrongAssignment = await Client("bliss.reviewer", reviewWorkspace: otherWorkspace);
        using var viewer = await Client("bliss.viewer", advertiser, reviewWorkspace: workspace);
        using var unknown = await Client("bliss.unrecognized", advertiser);
        var reviewPath = $"{basePath}/candidates/{candidate.Id}/reviews";
        var historyPath = $"{Path(workspace)}/review/briefs/{brief.Id}";
        var previewPath = historyPath + $"/candidates/{candidate.Id}/image";

        // An unassigned reviewer (or one assigned to a different workspace)
        // must not read private media or record a judgment. Binding a tenant
        // or passing a workspace UUID in the URL never supplies authority.
        Assert.Equal(HttpStatusCode.Forbidden, (await unassigned.GetAsync(historyPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await unassigned.GetAsync(previewPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await unassigned.PostAsJsonAsync(reviewPath, Review(0, "PASS", "unassigned"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongAssignment.GetAsync(historyPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongAssignment.GetAsync(previewPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await wrongAssignment.PostAsJsonAsync(reviewPath, Review(0, "PASS", "wrong-workspace"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await reviewer.GetAsync($"{Path(otherWorkspace)}/review/briefs/{otherBrief.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await reviewer.GetAsync(basePath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await reviewer.GetAsync($"{basePath}/candidates/{candidate.Id}/image")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync(historyPath)).StatusCode);
        var image = await reviewer.GetAsync(previewPath);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Contains("no-store", image.Headers.CacheControl!.ToString());
        Assert.Equal(Convert.FromBase64String(Pixel), await image.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound,
            (await reviewer.GetAsync($"{Path(workspace)}/review/briefs/{otherBrief.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await reviewer.GetAsync($"{Path(workspace)}/review/briefs/{otherBrief.Id}/candidates/{candidate.Id}/image")).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync(historyPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(historyPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await unknown.GetAsync(previewPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await viewer.PostAsJsonAsync(reviewPath, Review(0, "PASS", "viewer-review"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await owner.PostAsJsonAsync(reviewPath, Review(0, "PASS", "owner-review"))).StatusCode);
        // Brand/candidate creation checks role-based write permission first.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await reviewer.PostAsJsonAsync(Path(workspace) + "/briefs",
                new CreateProductionBrief(brand, "pharmacy", "Forbidden", "CTA", "reviewer-write"))).StatusCode);

        var passed = await reviewer.PostAsJsonAsync(reviewPath, Review(0, "PASS", "real-reviewer"));
        Assert.Equal(HttpStatusCode.Created, passed.StatusCode);
        var history = await owner.GetFromJsonAsync<History>(basePath);
        Assert.Single(history!.Reviews);
        Assert.Equal("PASS", history.Reviews[0].Decision);
        Assert.False(history.CampaignReady);
        Assert.Equal("NOT_SENT", history.Delivery);
    }


    [Fact]
    public async Task Self_review_and_display_name_judgments_are_recorded_but_never_an_independent_pass()
    {
        var (owner, workspace, brand, _) = await Setup();
        var brief = await Brief(owner, workspace, brand);
        var path = $"{Path(workspace)}/briefs/{brief.Id}";
        // Test identities are display names (their "sub" is not an issuer UUID): never proven subject-bound.
        var producer = await Client("bliss.admin");
        var saved = await producer.PostAsJsonAsync(path + "/candidates",
            new SubmitProductionCandidate(0, "Staff draft", "Produced by staff", Pixel, "staff-candidate"));
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        var candidate = (await saved.Content.ReadFromJsonAsync<CandidateWrite>())!.Candidate;
        var reviewPath = $"{path}/candidates/{candidate.Id}/reviews";
        Assert.Equal(HttpStatusCode.Created, (await producer.PostAsJsonAsync(reviewPath, Review(0, "PASS", "self-review"))).StatusCode);
        using (var body = JsonDocument.Parse(await owner.GetStringAsync(path)))
        {
            Assert.Equal("PASS_SELF_REVIEW_ONLY", body.RootElement.GetProperty("quality").GetString());
            Assert.Equal("SELF_REVIEW", Assert.Single(body.RootElement.GetProperty("independence").EnumerateArray()).GetProperty("judgment").GetString());
        }
        var other = await Client("bliss.admin");
        Assert.Equal(HttpStatusCode.Created, (await other.PostAsJsonAsync(reviewPath, Review(1, "PASS", "other-name"))).StatusCode);
        using (var body = JsonDocument.Parse(await owner.GetStringAsync(path)))
        {
            Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", body.RootElement.GetProperty("quality").GetString());
            Assert.Equal(new[] { "SELF_REVIEW", "INDEPENDENCE_UNVERIFIED" },
                body.RootElement.GetProperty("independence").EnumerateArray().Select(x => x.GetProperty("judgment").GetString()));
        }
        Assert.Equal(HttpStatusCode.Created, (await other.PostAsJsonAsync(reviewPath, Review(2, "REVISE", "other-revise"))).StatusCode);
        using (var body = JsonDocument.Parse(await owner.GetStringAsync(path)))
            Assert.Equal("REVISE", body.RootElement.GetProperty("quality").GetString()); // latest judgment, never the best one
    }

    private const string SubjectA = "3beff0a7-0000-4000-8000-000000000001", SubjectB = "92c88a99-0000-4000-8000-000000000002";

    [Theory]
    [InlineData(SubjectA, SubjectB, "INDEPENDENT")]
    [InlineData(SubjectA, SubjectA, "SELF_REVIEW")]
    [InlineData(SubjectA, " 3BEFF0A7-0000-4000-8000-000000000001 ", "SELF_REVIEW")]
    [InlineData("Alice", "Bob", "INDEPENDENCE_UNVERIFIED")]          // display names: possible aliases
    [InlineData(SubjectA, "Bob", "INDEPENDENCE_UNVERIFIED")]         // a name may be the same principal as the subject
    [InlineData("Alice", " alice ", "SELF_REVIEW")]
    [InlineData("UNKNOWN", SubjectB, "INDEPENDENCE_UNVERIFIED")]
    [InlineData(SubjectA, "DEV_OPERATOR", "INDEPENDENCE_UNVERIFIED")]
    [InlineData("UNKNOWN", "UNKNOWN", "INDEPENDENCE_UNVERIFIED")]
    [InlineData("", SubjectB, "INDEPENDENCE_UNVERIFIED")]
    [InlineData(null, SubjectB, "INDEPENDENCE_UNVERIFIED")]
    [InlineData("00000000-0000-0000-0000-000000000000", SubjectB, "INDEPENDENCE_UNVERIFIED")]
    public void Independence_is_proven_only_between_distinct_issuer_subjects(string? producer, string? reviewer, string expected) =>
        Assert.Equal(expected, AcademyProductionService.Judgment(producer, reviewer));

    private static AcademyProductionReview Row(string decision, string reviewer, bool critical = false, string gate = "PASS") => new()
    {
        Decision = decision, ActorLabel = reviewer, CriticalDefect = critical,
        Customization = "PASS", QualityParity = gate, Originality = "PASS", GeographicAuthenticity = "PASS"
    };

    [Fact]
    public void Quality_requires_a_consistent_latest_pass_from_a_proven_independent_subject()
    {
        Assert.Equal("NOT_REVIEWED", AcademyProductionService.Quality(null, SubjectA));
        Assert.Equal("INDEPENDENT_PASS", AcademyProductionService.Quality(Row("PASS", SubjectB), SubjectA));
        Assert.Equal("PASS_SELF_REVIEW_ONLY", AcademyProductionService.Quality(Row("PASS", SubjectA), SubjectA));
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", AcademyProductionService.Quality(Row("PASS", "Reviewer Name"), SubjectA));
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", AcademyProductionService.Quality(Row("PASS", SubjectB), "UNKNOWN"));
        // A historical PASS row is re-verified: every gate PASS and no critical defect.
        Assert.Equal("PASS_RECORD_INCONSISTENT", AcademyProductionService.Quality(Row("PASS", SubjectB, gate: "FAIL"), SubjectA));
        Assert.Equal("PASS_RECORD_INCONSISTENT", AcademyProductionService.Quality(Row("PASS", SubjectB, critical: true), SubjectA));
        Assert.Equal("REVISE", AcademyProductionService.Quality(Row("REVISE", SubjectB), SubjectA));
        Assert.Equal("FAIL", AcademyProductionService.Quality(Row("FAIL", SubjectB), SubjectA));
    }

    [Fact]
    public void Identity_records_the_issuer_subject_only_when_authentication_verified_a_uuid()
    {
        static System.Security.Claims.ClaimsPrincipal User(string sub) =>
            new(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", sub)], "test"));
        Assert.Equal(SubjectA, AcademyProductionService.Identity(true, User(SubjectA.ToUpperInvariant()), "Alice"));
        Assert.Equal("Alice", AcademyProductionService.Identity(false, User(SubjectA), "Alice"));      // auth disabled: no proof
        Assert.Equal("Alice", AcademyProductionService.Identity(true, User("test-alice"), "Alice"));  // non-UUID subject
        Assert.Equal("Alice", AcademyProductionService.Identity(true, User(Guid.Empty.ToString()), "Alice"));
    }
}
