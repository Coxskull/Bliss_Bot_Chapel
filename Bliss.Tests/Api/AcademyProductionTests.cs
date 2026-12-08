using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Bliss.Api.Contracts;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Security;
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
    private async Task<HttpClient> Client(string roles, Guid? advertiser = null, Guid? reviewWorkspace = null,
        string? name = null, string? verifiedSubject = null, string? issuer = null)
    {
        var client = factory.CreateSecureClient();
        client.DefaultRequestHeaders.Add("X-Test-Name", name ?? $"Production Tester {Guid.NewGuid():N}");
        if (verifiedSubject is not null) client.DefaultRequestHeaders.Add("X-Test-Verified-Subject", verifiedSubject);
        if (issuer is not null) client.DefaultRequestHeaders.Add("X-Test-Issuer", issuer);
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
        // Default test identities carry no verified principal: legacy-equivalent rows.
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
            var only = Assert.Single(body.RootElement.GetProperty("independence").EnumerateArray());
            Assert.Equal("SELF_REVIEW", only.GetProperty("judgment").GetString());
            Assert.Equal("UNVERIFIED", only.GetProperty("producerEvidence").GetString());
            // No plan for a PASS (null may be omitted by the API serializer).
            Assert.True(!body.RootElement.TryGetProperty("correctionPlan", out var none) || none.ValueKind == JsonValueKind.Null);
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
        {
            Assert.Equal("REVISE", body.RootElement.GetProperty("quality").GetString()); // latest judgment, never the best one
            // All four gates PASS: no structured reason, so no plan is invented from the repair text.
            var plan = body.RootElement.GetProperty("correctionPlan");
            Assert.Equal("UNAVAILABLE_NO_STRUCTURED_REASONS", plan.GetProperty("status").GetString());
            Assert.Equal("NOT_RECORDED", plan.GetProperty("rejectionCodes").GetString());
            Assert.Empty(plan.GetProperty("correctionLines").EnumerateArray());
            Assert.Equal(0, plan.GetProperty("providerCalls").GetInt32());
            Assert.False(plan.GetProperty("generationAuthorized").GetBoolean());
        }
    }

    [Fact]
    public async Task Only_distinct_verified_subjects_from_the_configured_issuer_prove_an_independent_pass()
    {
        var (owner, workspace, brand, _) = await Setup();
        async Task<(string Path, string ReviewPath)> Candidate(HttpClient producer, string key)
        {
            var brief = await owner.PostAsJsonAsync(Path(workspace) + "/briefs", new CreateProductionBrief(brand, "pharmacy", "Your neighborhood wellness partner", "Visit our store", key));
            Assert.Equal(HttpStatusCode.Created, brief.StatusCode);
            var path = $"{Path(workspace)}/briefs/{(await brief.Content.ReadFromJsonAsync<BriefWrite>())!.Brief.Id}";
            var saved = await producer.PostAsJsonAsync(path + "/candidates", new SubmitProductionCandidate(0, "Draft", "", Pixel, key));
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
            return (path, $"{path}/candidates/{(await saved.Content.ReadFromJsonAsync<CandidateWrite>())!.Candidate.Id}/reviews");
        }
        async Task<JsonElement> Judge(string path) => JsonDocument.Parse(await owner.GetStringAsync(path)).RootElement;

        // Distinct verified subjects: proven independent.
        var producer = await Client("bliss.admin", name: "Producer", verifiedSubject: SubjectA);
        var reviewer = await Client("bliss.admin", name: "Reviewer", verifiedSubject: SubjectB);
        var a = await Candidate(producer, "a");
        Assert.Equal(HttpStatusCode.Created, (await reviewer.PostAsJsonAsync(a.ReviewPath, Review(0))).StatusCode);
        var ja = await Judge(a.Path);
        Assert.Equal("INDEPENDENT_PASS", ja.GetProperty("quality").GetString());
        var ia = Assert.Single(ja.GetProperty("independence").EnumerateArray());
        Assert.Equal("VERIFIED_SUBJECT", ia.GetProperty("producerEvidence").GetString());
        Assert.Equal("VERIFIED_SUBJECT", ia.GetProperty("reviewerEvidence").GetString());
        Assert.Equal("SUBMITTER", ia.GetProperty("producerRole").GetString());
        Assert.Equal("Reviewer", ja.GetProperty("reviews")[0].GetProperty("actorLabel").GetString()); // ActorLabel preserved

        // Same principal under another display name (alias): self-review, not independent.
        var alias = await Client("bliss.admin", name: "Different Name", verifiedSubject: SubjectA.ToUpperInvariant());
        var b = await Candidate(producer, "b");
        Assert.Equal(HttpStatusCode.Created, (await alias.PostAsJsonAsync(b.ReviewPath, Review(0))).StatusCode);
        Assert.Equal("PASS_SELF_REVIEW_ONLY", (await Judge(b.Path)).GetProperty("quality").GetString());

        // UUID-shaped DISPLAY names with no verified subject: syntax is not provenance.
        var uuidNamedProducer = await Client("bliss.admin", name: SubjectA);
        var uuidNamedReviewer = await Client("bliss.admin", name: SubjectB);
        var c = await Candidate(uuidNamedProducer, "c");
        Assert.Equal(HttpStatusCode.Created, (await uuidNamedReviewer.PostAsJsonAsync(c.ReviewPath, Review(0))).StatusCode);
        var jc = await Judge(c.Path);
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", jc.GetProperty("quality").GetString());
        Assert.Equal("UNVERIFIED", jc.GetProperty("independence")[0].GetProperty("producerEvidence").GetString());

        // A subject from another issuer is not a verified principal of this deployment.
        var foreign = await Client("bliss.admin", name: "Foreign", verifiedSubject: SubjectB, issuer: "https://other-issuer.example.test");
        var d = await Candidate(producer, "d");
        Assert.Equal(HttpStatusCode.Created, (await foreign.PostAsJsonAsync(d.ReviewPath, Review(0))).StatusCode);
        var jd = await Judge(d.Path);
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", jd.GetProperty("quality").GetString());
        Assert.Equal("UNVERIFIED", jd.GetProperty("independence")[0].GetProperty("reviewerEvidence").GetString());

        // A later REVISE from the verified independent reviewer wins over the earlier independent PASS.
        Assert.Equal(HttpStatusCode.Created, (await reviewer.PostAsJsonAsync(a.ReviewPath,
            new RecordProductionReview(1, "REVISE", "PASS", "FAIL", "PASS", "FAIL", false, "Below reference bar.", "", "Repair parity", "a-revise"))).StatusCode);
        var again = await Judge(a.Path);
        Assert.Equal("REVISE", again.GetProperty("quality").GetString());
        var plan = again.GetProperty("correctionPlan");
        Assert.Equal("PLAN_ONLY_NO_GENERATION", plan.GetProperty("status").GetString());
        Assert.Equal(new[] { "QUALITY_PARITY", "GEOGRAPHIC_AUTHENTICITY" }, plan.GetProperty("failedGates").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(new[] { PaidStarterCorrectionPlan.GateLines["QUALITY_PARITY"], PaidStarterCorrectionPlan.GateLines["GEOGRAPHIC_AUTHENTICITY"] },
            plan.GetProperty("correctionLines").EnumerateArray().Select(x => x.GetString()));
        Assert.Matches("^[0-9a-f]{64}$", again.GetProperty("correctionPlanSha256").GetString()!);
    }

    [Fact]
    public async Task An_ai_draft_is_judged_against_its_run_requester_only_with_server_attachment_provenance_and_exact_bytes()
    {
        var (owner, workspace, brand, advertiser) = await Setup();
        var created = await owner.PostAsJsonAsync(Path(workspace) + "/briefs", new CreateProductionBrief(brand, "pharmacy", "Your neighborhood wellness partner", "Visit our store", "ai"));
        var briefId = (await created.Content.ReadFromJsonAsync<BriefWrite>())!.Brief.Id;
        var path = $"{Path(workspace)}/briefs/{briefId}";
        var png = Convert.FromBase64String(Pixel); var pngSha = Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant();
        var other = new byte[] { 1, 2, 3 }; var otherSha = Convert.ToHexString(SHA256.HashData(other)).ToLowerInvariant();
        Guid verifiedRun = Guid.NewGuid(), unverifiedRun = Guid.NewGuid(), bytesRun = Guid.NewGuid(), unboundRun = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            // Fixture rows only (test database): stored image runs with known requester provenance. No provider is involved.
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            foreach (var id in new[] { verifiedRun, unverifiedRun, bytesRun, unboundRun })
            {
                db.ControlledAiRuns.Add(new ControlledAiRun { Id = id, WorkspaceId = workspace, BriefId = briefId, Kind = "IMAGE",
                    Status = "SUCCEEDED_PENDING_REVIEW", Provider = "TEST", Model = "TEST", InputSnapshotJson = "{}", InputSha256 = "0",
                    RequestSha256 = "0", ExecutionConfigSha256 = "0", IdempotencyKey = "fixture-" + id, ActorLabel = "Requester",
                    OutputImage = png, OutputSha256 = pngSha, CreatedAt = DateTime.UtcNow });
                if (id != unverifiedRun)
                    db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = Guid.NewGuid(), AdvertiserId = advertiser, WorkspaceId = workspace,
                        Action = VerifiedPrincipal.AuditAction, ActorType = "OPERATOR", ActorLabel = "Requester", Outcome = "APPENDED",
                        Detail = new VerifiedPrincipal(Issuer, SubjectA).Detail(VerifiedPrincipal.AiRunRequest, id), OccurredAt = DateTime.UtcNow });
            }
            await db.SaveChangesAsync();
        }
        // Attacher and reviewer are the same verified principal B; the producer is the run requester A.
        var staff = await Client("bliss.admin", name: "Attacher", verifiedSubject: SubjectB);
        async Task<JsonElement> Attach(Guid run, int version)
        {
            var response = await staff.PostAsJsonAsync($"/api/wedding-planner/workspaces/{workspace}/ai/runs/{run}/attach-candidate", new AttachAiCandidate(version, "AI draft " + version));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("candidate");
        }
        async Task<JsonElement> ReviewLatest(Guid candidate, string key)
        {
            Assert.Equal(HttpStatusCode.Created, (await staff.PostAsJsonAsync($"{path}/candidates/{candidate}/reviews", Review(0, key: key))).StatusCode);
            return JsonDocument.Parse(await owner.GetStringAsync(path)).RootElement;
        }

        var j1 = await ReviewLatest((await Attach(verifiedRun, 0)).GetProperty("id").GetGuid(), "r1");
        Assert.Equal("AI_RUN_REQUESTER", j1.GetProperty("independence")[0].GetProperty("producerRole").GetString());
        Assert.Equal("INDEPENDENT_PASS", j1.GetProperty("quality").GetString()); // requester A vs reviewer B, not attacher B

        var j2 = await ReviewLatest((await Attach(unverifiedRun, 1)).GetProperty("id").GetGuid(), "r2");
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", j2.GetProperty("quality").GetString()); // requester unproven
        Assert.Equal("UNVERIFIED", j2.GetProperty("independence")[1].GetProperty("producerEvidence").GetString());

        // The public upload route cannot use the reserved key namespace (any case), whatever the bytes.
        foreach (var key in new[] { "ai-run-" + bytesRun, "AI-RUN-" + unboundRun })
            Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync(path + "/candidates", new SubmitProductionCandidate(2, "Spoof", "", Pixel, key))).StatusCode);

        // Rows that bypass the attachment path (legacy or crafted): a bound attachment with different bytes, and a valid key
        // and matching bytes with no attachment binding. Neither inherits the verified requester.
        Guid differentBytes = Guid.NewGuid(), unbound = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            db.AcademyProductionCandidates.Add(new AcademyProductionCandidate { Id = differentBytes, BriefId = briefId, Version = 3, ExpectedVersion = 2,
                Label = "Crafted", Notes = "", ImageBytes = other, ImageSha256 = otherSha, RequestSha256 = "0", IdempotencyKey = "ai-run-" + bytesRun,
                ActorLabel = "Uploader", CreatedAt = DateTime.UtcNow });
            db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = Guid.NewGuid(), AdvertiserId = advertiser, WorkspaceId = workspace,
                Action = AcademyProductionService.AttachmentAction, ActorType = "OPERATOR", ActorLabel = "Uploader", Outcome = "APPENDED",
                Detail = JsonSerializer.Serialize(new { schema = AcademyProductionService.AttachmentSchema, candidateId = differentBytes, runId = bytesRun, imageSha256 = otherSha }),
                OccurredAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var j3 = await ReviewLatest(differentBytes, "r3");
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", j3.GetProperty("quality").GetString());
        Assert.Equal("AI_DRAFT_PROVENANCE_UNVERIFIED", j3.GetProperty("independence")[2].GetProperty("producerRole").GetString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            db.AcademyProductionCandidates.Add(new AcademyProductionCandidate { Id = unbound, BriefId = briefId, Version = 4, ExpectedVersion = 3,
                Label = "Unbound", Notes = "", ImageBytes = png, ImageSha256 = pngSha, RequestSha256 = "0", IdempotencyKey = "ai-run-" + unboundRun,
                ActorLabel = "Uploader", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var j4 = await ReviewLatest(unbound, "r4");
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", j4.GetProperty("quality").GetString());
        Assert.Equal("AI_DRAFT_PROVENANCE_UNVERIFIED", j4.GetProperty("independence")[3].GetProperty("producerRole").GetString());
    }

    private const string SubjectA = "3beff0a7-0000-4000-8000-000000000001", SubjectB = "92c88a99-0000-4000-8000-000000000002";
    private const string Issuer = "https://identity.example.test";
    private static VerifiedPrincipal P(string subject, string issuer = Issuer) => new(issuer, subject);

    [Fact]
    public void Judgment_requires_verified_principals_and_never_reads_label_syntax()
    {
        Assert.Equal("INDEPENDENT", AcademyProductionService.Judgment(P(SubjectA), "x", P(SubjectB), "y"));
        Assert.Equal("SELF_REVIEW", AcademyProductionService.Judgment(P(SubjectA), "Alice", P(SubjectA), "Bob"));       // alias
        Assert.Equal("INDEPENDENCE_UNVERIFIED", AcademyProductionService.Judgment(P(SubjectA), "x", P(SubjectB, "https://other"), "y"));
        Assert.Equal("INDEPENDENCE_UNVERIFIED", AcademyProductionService.Judgment(null, SubjectA, null, SubjectB));      // UUID-shaped labels
        Assert.Equal("INDEPENDENCE_UNVERIFIED", AcademyProductionService.Judgment(P(SubjectA), "Alice", null, "Bob"));
        Assert.Equal("INDEPENDENCE_UNVERIFIED", AcademyProductionService.Judgment(null, "Alice", null, "Bob"));
        Assert.Equal("SELF_REVIEW", AcademyProductionService.Judgment(null, "Alice", null, " alice "));
        Assert.Equal("SELF_REVIEW", AcademyProductionService.Judgment(null, SubjectA, P(SubjectB), SubjectA));         // same label = same actor
        Assert.Equal("INDEPENDENCE_UNVERIFIED", AcademyProductionService.Judgment(null, "UNKNOWN", null, "UNKNOWN"));
        Assert.Equal("INDEPENDENCE_UNVERIFIED", AcademyProductionService.Judgment(null, "DEV_OPERATOR", null, "DEV_OPERATOR"));
        Assert.Equal("INDEPENDENCE_UNVERIFIED", AcademyProductionService.Judgment(null, "", null, null));
    }

    [Fact]
    public void Verified_principal_needs_enabled_auth_an_authenticated_single_uuid_subject_from_the_configured_issuer()
    {
        var auth = new BlissAuthenticationOptions { Enabled = true, Authority = Issuer + "/" };
        static System.Security.Claims.ClaimsPrincipal User(bool authenticated, params System.Security.Claims.Claim[] claims) =>
            new(new System.Security.Claims.ClaimsIdentity(claims, authenticated ? "test" : null));
        static System.Security.Claims.Claim Sub(string value, string issuer = Issuer) => new("sub", value, System.Security.Claims.ClaimValueTypes.String, issuer);
        Assert.Equal(P(SubjectA), VerifiedPrincipal.From(auth, User(true, Sub(SubjectA.ToUpperInvariant()))));
        Assert.Null(VerifiedPrincipal.From(new BlissAuthenticationOptions { Enabled = false, Authority = Issuer }, User(true, Sub(SubjectA))));
        Assert.Null(VerifiedPrincipal.From(auth, User(false, Sub(SubjectA))));
        Assert.Null(VerifiedPrincipal.From(auth, User(true, Sub(SubjectA, "LOCAL AUTHORITY"))));
        Assert.Null(VerifiedPrincipal.From(auth, User(true, Sub(SubjectA, "https://other-issuer.example.test"))));
        Assert.Null(VerifiedPrincipal.From(auth, User(true, Sub("test-alice"))));
        Assert.Null(VerifiedPrincipal.From(auth, User(true, Sub(Guid.Empty.ToString()))));
        Assert.Null(VerifiedPrincipal.From(auth, User(true, Sub(SubjectA), Sub(SubjectB))));
        Assert.Null(VerifiedPrincipal.From(auth, User(true)));
        // Binding round-trips; legacy/other details are not evidence.
        var row = Guid.NewGuid();
        Assert.Equal<(string, Guid, VerifiedPrincipal)?>((VerifiedPrincipal.AcademyReview, row, P(SubjectA)), VerifiedPrincipal.Parse(P(SubjectA).Detail(VerifiedPrincipal.AcademyReview, row)));
        Assert.Null(VerifiedPrincipal.Parse($"PRODUCTION_REVIEW_RECORDED: {row}"));
        Assert.Null(VerifiedPrincipal.Parse("{\"schema\":\"other/v1\"}"));
    }

    private static AcademyProductionReview Row(string decision, bool critical = false, string gate = "PASS") => new()
    {
        Id = Guid.NewGuid(), CandidateId = Guid.NewGuid(), Version = 1, Decision = decision, CriticalDefect = critical,
        Customization = "PASS", QualityParity = gate, Originality = "PASS", GeographicAuthenticity = "PASS"
    };

    [Fact]
    public void Quality_requires_a_consistent_latest_pass_with_a_proven_independent_judgment()
    {
        Assert.Equal("NOT_REVIEWED", AcademyProductionService.Quality(null, null));
        Assert.Equal("INDEPENDENT_PASS", AcademyProductionService.Quality(Row("PASS"), "INDEPENDENT"));
        Assert.Equal("PASS_SELF_REVIEW_ONLY", AcademyProductionService.Quality(Row("PASS"), "SELF_REVIEW"));
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", AcademyProductionService.Quality(Row("PASS"), "INDEPENDENCE_UNVERIFIED"));
        Assert.Equal("PASS_RECORD_INCONSISTENT", AcademyProductionService.Quality(Row("PASS", gate: "FAIL"), "INDEPENDENT"));
        Assert.Equal("PASS_RECORD_INCONSISTENT", AcademyProductionService.Quality(Row("PASS", critical: true), "INDEPENDENT"));
        Assert.Equal("REVISE", AcademyProductionService.Quality(Row("REVISE"), "INDEPENDENT"));
        Assert.Equal("FAIL", AcademyProductionService.Quality(Row("FAIL"), "INDEPENDENT"));
    }

    [Fact]
    public void Academy_correction_plan_uses_only_recorded_gate_failures_and_is_deterministic()
    {
        Assert.Null(AcademyProductionService.CorrectionPlan(null, Guid.NewGuid(), "sha"));
        Assert.Null(AcademyProductionService.CorrectionPlan(Row("PASS"), Guid.NewGuid(), "sha"));
        var brief = Guid.NewGuid(); var failed = Row("FAIL", critical: true, gate: "FAIL");
        var plan = AcademyProductionService.CorrectionPlan(failed, brief, "sha")!;
        Assert.Equal(("PLAN_ONLY_NO_GENERATION", "NOT_RECORDED", false, 0), (plan.Status, plan.RejectionCodes, plan.GenerationAuthorized, plan.ProviderCalls));
        Assert.Equal(new[] { "QUALITY_PARITY" }, plan.FailedGates);
        Assert.True(plan.CriticalDefect);
        Assert.Equal(AcademyProductionService.PlanSha256(plan), AcademyProductionService.PlanSha256(AcademyProductionService.CorrectionPlan(failed, brief, "sha")!));
        Assert.Equal("UNAVAILABLE_NO_STRUCTURED_REASONS", AcademyProductionService.CorrectionPlan(Row("REVISE"), brief, "sha")!.Status);
    }

    // ---- T02 custody-bound import of held Factory parent artwork ----
    private static StaffFactoryArtworkController.QualityView Quality(string sha, string? reference) =>
        new(reference, [new StaffFactoryArtworkController.QualitySubject(sha, "PARENT_ARTWORK", "NOT_REVIEWED", 0, null)], [], new string('a', 40));
    private static readonly string PixelSha = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(Pixel))).ToLowerInvariant();
    private static StaffFactoryArtworkController.VerifiedArtwork Art(string? rights = "CLEARED_FOR_CLIENT", int? version = 1, string? receiptReference = "ACA-006-V1") =>
        new(Convert.FromBase64String(Pixel), PixelSha, rights, version, receiptReference);

    [Fact]
    public void Factory_import_refuses_anything_but_exact_cleared_parent_bytes_in_the_internal_workspace_with_matching_references()
    {
        var workspace = Guid.NewGuid();
        var brand = new WeddingPlannerBrandDna { Id = Guid.NewGuid(), Status = "CONFIRMED", Version = 2 };
        var brief = new AcademyProductionBrief { Id = Guid.NewGuid(), WorkspaceId = workspace, BrandDnaId = brand.Id, ReferenceId = "ACA-006-V1" };
        var active = new[] { "ACA-006-V1" };
        string? R(StaffFactoryArtworkController.VerifiedArtwork? a, StaffFactoryArtworkController.QualityView? q, WeddingPlannerBrandDna? b = null,
            string[]? refs = null, Guid? internalWorkspace = null, bool noInternal = false) =>
            StaffFactoryAcademyImportController.Refusal(workspace, noInternal ? null : internalWorkspace ?? workspace, a, q, brief, b ?? brand, refs ?? active);
        var q = Quality(PixelSha, "ACA-006-V1");
        Assert.Null(R(Art(), q));
        Assert.Equal("WORKSPACE_NOT_INTERNAL_ASSESSMENT", R(Art(), q, noInternal: true));
        Assert.Equal("WORKSPACE_NOT_INTERNAL_ASSESSMENT", R(Art(), q, internalWorkspace: Guid.NewGuid())); // never inferred from niche/reference
        Assert.Equal("ARTWORK_UNVERIFIED", R(null, q));
        Assert.Equal("RIGHTS_NOT_CLEARED_FOR_CLIENT", R(Art("INTERNAL_ONLY"), q));
        Assert.Equal("RIGHTS_NOT_CLEARED_FOR_CLIENT", R(Art("UNREVIEWED", 0), q));
        Assert.Equal("RIGHTS_NOT_CLEARED_FOR_CLIENT", R(Art(null), q));
        Assert.Equal("RIGHTS_VERSION_UNKNOWN", R(Art(version: null), q));
        Assert.Equal("RIGHTS_VERSION_UNKNOWN", R(Art(version: 0), q));
        Assert.Equal("QUALITY_RECORD_INVALID", R(Art(), null));
        Assert.Equal("PARENT_DIGEST_MISMATCH", R(Art(), Quality(new string('b', 64), "ACA-006-V1")));
        Assert.Equal("ACADEMY_REFERENCE_MISSING", R(Art(), Quality(PixelSha, null)));
        Assert.Equal("RECEIPT_REFERENCE_MISMATCH", R(Art(receiptReference: "ACA-018-V1"), q));
        Assert.Equal("RECEIPT_REFERENCE_MISMATCH", R(Art(receiptReference: null), q));
        Assert.Equal("ACADEMY_REFERENCE_MISMATCH", R(Art(receiptReference: "ACA-018-V1"), Quality(PixelSha, "ACA-018-V1"), refs: ["ACA-018-V1"]));
        Assert.Equal("ACADEMY_REFERENCE_INACTIVE", R(Art(), q, refs: []));
        Assert.Equal("BRAND_DNA_NOT_CURRENT_CONFIRMED", R(Art(), q, new WeddingPlannerBrandDna { Id = brand.Id, Status = "DRAFT" }));
        Assert.Equal("BRAND_DNA_NOT_CURRENT_CONFIRMED", R(Art(), q, new WeddingPlannerBrandDna { Id = Guid.NewGuid(), Status = "CONFIRMED" }));
    }

    [Fact]
    public void Assessment_custody_requires_the_bound_digest_and_still_cleared_rights_with_a_valid_version()
    {
        var q = Quality(PixelSha, "ACA-006-V1"); string[] active = ["ACA-006-V1"];
        Assert.Null(FactoryArtworkCustody.EvidenceRefusal(Art(), q, PixelSha, active));
        Assert.Equal("DIGEST_CHANGED", FactoryArtworkCustody.EvidenceRefusal(Art(), q, new string('e', 64), active));
        Assert.Equal("RIGHTS_NOT_CLEARED_FOR_CLIENT", FactoryArtworkCustody.EvidenceRefusal(Art("RESTRICTED"), q, PixelSha, active));
        Assert.Equal("RIGHTS_VERSION_UNKNOWN", FactoryArtworkCustody.EvidenceRefusal(Art(version: 0), q, PixelSha, active));
        Assert.Equal("QUALITY_RECORD_INVALID", FactoryArtworkCustody.EvidenceRefusal(Art(), null, PixelSha, active));
        Assert.Equal("ARTWORK_UNVERIFIED", FactoryArtworkCustody.EvidenceRefusal(null, q, PixelSha, active));
        Assert.True(FactoryArtworkCustody.IsFactoryKey("FACTORY-JOB-x"));
        Assert.False(FactoryArtworkCustody.IsFactoryKey("ai-run-x"));
    }

    [Fact]
    public void Factory_files_response_yields_rehashed_bytes_with_the_same_responses_rights_version_and_receipt_reference()
    {
        var job = Guid.NewGuid(); var png = Convert.FromBase64String(Pixel);
        string Body(string recorded, string release = "HELD") => JsonSerializer.Serialize(new
        {
            schema = "alpha.owner-ad-job/v1", jobId = job.ToString("D"), status = "COMPLETED", release, delivery = "NOT_SENT", filesAvailable = true,
            artworkSha256 = recorded, asset = new { version = 3, rights = "CLEARED_FOR_CLIENT", campaign = "c", tags = Array.Empty<string>(), note = "" },
            receipt = new { academy = new { referenceId = "ACA-006-V1", sourceCommit = new string('a', 40), referenceImagesSent = false } },
            openaiFileResponse = new[] { new { name = job.ToString("D") + "-artwork.png", mime_type = "image/png", content = Pixel } }
        });
        var (ok, nf) = StaffFactoryArtworkController.ParseArtworkFile(JsonDocument.Parse(Body(PixelSha)).RootElement, job, "artwork");
        Assert.False(nf);
        Assert.Equal((PixelSha, "CLEARED_FOR_CLIENT", (int?)3, "ACA-006-V1"), (ok!.Sha256, ok.Rights, ok.RightsVersion, ok.ReceiptAcademyReferenceId));
        Assert.Equal(png, ok.Png);
        var (bad, nf2) = StaffFactoryArtworkController.ParseArtworkFile(JsonDocument.Parse(Body(new string('c', 64))).RootElement, job, "artwork");
        Assert.Null(bad); Assert.False(nf2); // recorded digest differs from the bytes
        Assert.True(StaffFactoryArtworkController.ParseArtworkFile(JsonDocument.Parse(Body(PixelSha, "RELEASED")).RootElement, job, "artwork").NotFound);
        Assert.True(StaffFactoryArtworkController.ParseArtworkFile(JsonDocument.Parse(Body(PixelSha)).RootElement, Guid.NewGuid(), "artwork").NotFound);
    }

    [Fact]
    public async Task Imported_factory_artwork_is_digest_bound_internal_only_custody_gated_and_its_producer_is_never_the_importer()
    {
        var (owner, workspace, brand, _) = await Setup();
        var briefRow = await Brief(owner, workspace, brand);
        var path = $"{Path(workspace)}/briefs/{briefRow.Id}";
        var job = Guid.NewGuid(); var png = Convert.FromBase64String(Pixel);
        var key = AcademyProductionService.FactoryJobKeyPrefix + job.ToString("D");
        var importer = new VerifiedPrincipal(Issuer, SubjectA);
        AcademyProductionService.FactoryImport Import(string digest) => new(job, digest, "CLEARED_FOR_CLIENT", 2, briefRow.ReferenceId, StaffFactoryArtworkController.TaxonomyCodesSha256);
        Guid candidateId;
        using (var scope = factory.Services.CreateScope())
        {
            var production = scope.ServiceProvider.GetRequiredService<AcademyProductionService>();
            var planner = scope.ServiceProvider.GetRequiredService<WeddingPlannerService>();
            var ws = await planner.GetWorkspaceAsync(workspace, true, null, "OPERATOR", SubjectA, null);
            SubmitProductionCandidate Request() => new(0, "Factory parent", "", "", key);
            // The reserved key requires the trusted bytes, a verified importer and a matching digest.
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => production.SubmitAsync(ws, briefRow.Id, Request(), "OPERATOR", SubjectA, null, default, png, null, null, Import(PixelSha)));
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => production.SubmitAsync(ws, briefRow.Id, Request(), "OPERATOR", SubjectA, null, default, png, importer, null, Import(new string('d', 64))));
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => production.SubmitAsync(ws, briefRow.Id, Request(), "OPERATOR", SubjectA, null, default, png, importer));
            var saved = await production.SubmitAsync(ws, briefRow.Id, Request(), "OPERATOR", SubjectA, null, default, png, importer, null, Import(PixelSha));
            Assert.False(saved.Replay); candidateId = saved.Row.Id;
            Assert.True((await production.SubmitAsync(ws, briefRow.Id, Request(), "OPERATOR", SubjectA, null, default, png, importer, null, Import(PixelSha))).Replay);
            // The same key can never be rebound to different bytes.
            var other = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR4nGOobwAAAYEBANO3v1QAAAAASUVORK5CYII="); // a different valid PNG
            await Assert.ThrowsAsync<Bliss.Domain.WeddingPlanner.WeddingPlannerConflictException>(() => production.SubmitAsync(ws, briefRow.Id, Request(), "OPERATOR", SubjectA, null, default, other, importer, null,
                Import(Convert.ToHexString(SHA256.HashData(other)).ToLowerInvariant())));
            // Assessment record written at service level (the HTTP review route enforces live custody, unavailable in tests).
            await production.ReviewAsync(ws, briefRow.Id, candidateId, Review(0), "OPERATOR", "Reviewer", null, default, new VerifiedPrincipal(Issuer, SubjectB));
        }
        // Public upload cannot use the reserved namespace.
        var staff = await Client("bliss.admin", name: "Reviewer", verifiedSubject: SubjectB);
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync(path + "/candidates", new SubmitProductionCandidate(1, "Spoof", "", Pixel, key.ToUpperInvariant()))).StatusCode);

        // Staff see it; a PASS by a verified reviewer different from the verified importer is still not independent.
        var body = JsonDocument.Parse(await staff.GetStringAsync(path)).RootElement;
        Assert.Equal("PASS_INDEPENDENCE_UNVERIFIED", body.GetProperty("quality").GetString());
        var judgment = body.GetProperty("independence")[0];
        Assert.Equal("FACTORY_JOB_UNVERIFIED_REQUESTER", judgment.GetProperty("producerRole").GetString());
        Assert.Equal("UNVERIFIED", judgment.GetProperty("producerEvidence").GetString());
        var imported = Assert.Single(body.GetProperty("factoryImports").EnumerateArray());
        Assert.Equal(PixelSha, imported.GetProperty("artworkSha256").GetString());
        Assert.Equal(AcademyProductionService.FactoryBrandBinding, imported.GetProperty("brandDnaBinding").GetString());
        Assert.Equal("UNVERIFIED", imported.GetProperty("producer").GetString());

        // The advertiser-scoped reads never expose the held import: not in history, image not found.
        var mine = JsonDocument.Parse(await owner.GetStringAsync(path)).RootElement;
        Assert.Empty(mine.GetProperty("candidates").EnumerateArray());
        Assert.Empty(mine.GetProperty("factoryImports").EnumerateArray());
        Assert.Equal("NOT_REVIEWED", mine.GetProperty("quality").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{path}/candidates/{candidateId}/image")).StatusCode);

        // Staff image read and any new assessment are custody-gated: no internal workspace configured, so unavailable.
        var image = await staff.GetAsync($"{path}/candidates/{candidateId}/image");
        Assert.Equal(HttpStatusCode.Conflict, image.StatusCode);
        Assert.Contains("WORKSPACE_NOT_INTERNAL_ASSESSMENT", await image.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await staff.PostAsJsonAsync($"{path}/candidates/{candidateId}/reviews", Review(1, key: "second"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await staff.GetAsync($"{Path(workspace)}/review/briefs/{briefRow.Id}/candidates/{candidateId}/image")).StatusCode);
    }

    [Fact]
    public async Task A_factory_import_never_replays_onto_a_reserved_key_row_without_its_exact_binding()
    {
        var (owner, workspace, brand, _) = await Setup();
        var briefRow = await Brief(owner, workspace, brand);
        var job = Guid.NewGuid(); var png = Convert.FromBase64String(Pixel);
        var key = AcademyProductionService.FactoryJobKeyPrefix + job.ToString("D");
        // The service fingerprint of the exact request below, so only the missing binding can refuse the replay.
        var fingerprint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new { ExpectedVersion = 0, label = "Factory parent", notes = "", imageHash = PixelSha }, new JsonSerializerOptions(JsonSerializerDefaults.Web))))).ToLowerInvariant();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
        db.AcademyProductionCandidates.Add(new AcademyProductionCandidate { Id = Guid.NewGuid(), BriefId = briefRow.Id, Version = 1, ExpectedVersion = 0,
            Label = "Factory parent", Notes = "", ImageBytes = png, ImageSha256 = PixelSha, RequestSha256 = fingerprint, IdempotencyKey = key,
            ActorLabel = "Legacy", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var production = scope.ServiceProvider.GetRequiredService<AcademyProductionService>();
        var ws = await scope.ServiceProvider.GetRequiredService<WeddingPlannerService>().GetWorkspaceAsync(workspace, true, null, "OPERATOR", SubjectA, null);
        var error = await Assert.ThrowsAsync<Bliss.Domain.WeddingPlanner.WeddingPlannerConflictException>(() => production.SubmitAsync(ws, briefRow.Id,
            new SubmitProductionCandidate(0, "Factory parent", "", "", key), "OPERATOR", SubjectA, null, default, png, new VerifiedPrincipal(Issuer, SubjectA), null,
            new AcademyProductionService.FactoryImport(job, PixelSha, "CLEARED_FOR_CLIENT", 1, briefRow.ReferenceId, StaffFactoryArtworkController.TaxonomyCodesSha256)));
        Assert.Contains("binding", error.Message);
    }

    [Fact]
    public async Task Factory_import_routes_are_staff_only_and_fail_closed_without_network()
    {
        var (_, workspace, _, _) = await Setup();
        var admin = await Client("bliss.admin", name: "Admin", verifiedSubject: SubjectA);
        var asset = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync($"/api/internal/factory-artwork/{asset}/academy-candidate",
            new StaffFactoryAcademyImportController.ImportRequest(workspace, Guid.NewGuid(), 0, "x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync($"/api/internal/factory-artwork/{asset}/academy-candidate/{Guid.NewGuid()}?workspaceId={workspace}")).StatusCode);
    }

    [Fact]
    public async Task A_designated_operator_reviewer_proves_independence_only_in_the_internal_workspace()
    {
        var config = factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        var ws = InternalAssessmentProvisioning.WorkspaceId;
        using (var scope = factory.Services.CreateScope())
            await InternalAssessmentProvisioning.RunAsync(scope.ServiceProvider.GetRequiredService<BlissDbContext>(), "APPLY", config,
                _ => Task.FromResult<IReadOnlyList<string>>([]), _ => Task.FromResult<IReadOnlyList<string>>([]), CancellationToken.None);
        const string Designated = "92c88a99-0000-4000-8000-000000000002";
        config[FactoryArtworkCustody.WorkspaceSetting] = ws.ToString("D");
        config[InternalAssessmentReviewers.Setting] = Designated;
        try
        {
            // Producer: a different verified staff subject. Reviewer: the designated subject keeps its operator role only.
            var producer = await Client("bliss.admin", name: "Producer", verifiedSubject: SubjectA);
            var brandPath = $"/api/wedding-planner/workspaces/{ws}/brand-dna";
            var versions = await producer.GetFromJsonAsync<List<WeddingPlannerBrandDna>>(brandPath);
            var brand = versions!.LastOrDefault();
            if (brand?.Status != "CONFIRMED")
            {
                var draft = await producer.PostAsJsonAsync(brandPath, new SaveBrandDnaRequest(new BrandDnaFields("TEST Internal Alpha", "pharmacy", "Taipei, Taiwan",
                    "English", "Gold", "Montserrat", "Internal assessment", "No medical claims"), brand?.Version ?? 0, "internal-draft"));
                draft.EnsureSuccessStatusCode();
                var confirmed = await producer.PostAsJsonAsync(brandPath + "/confirm", new ConfirmBrandDnaRequest((await draft.Content.ReadFromJsonAsync<BrandWrite>())!.Revision.Version, "internal-confirm"));
                confirmed.EnsureSuccessStatusCode();
                brand = (await confirmed.Content.ReadFromJsonAsync<BrandWrite>())!.Revision;
            }
            var created = await producer.PostAsJsonAsync(Path(ws) + "/briefs", new CreateProductionBrief(brand.Id, "pharmacy", "Internal assessment", "Visit", Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var briefId = (await created.Content.ReadFromJsonAsync<BriefWrite>())!.Brief.Id;
            var saved = await producer.PostAsJsonAsync($"{Path(ws)}/briefs/{briefId}/candidates", new SubmitProductionCandidate(0, "Genuine", "", Pixel, "genuine"));
            var candidate = (await saved.Content.ReadFromJsonAsync<CandidateWrite>())!.Candidate;

            var designated = await Client("bliss.operator", name: "Designated Reviewer", verifiedSubject: Designated);
            var notDesignated = await Client("bliss.operator", name: "Other Operator", verifiedSubject: Guid.NewGuid().ToString("D"));
            Assert.Equal(HttpStatusCode.Forbidden, (await notDesignated.PostAsJsonAsync($"{Path(ws)}/briefs/{briefId}/candidates/{candidate.Id}/reviews", Review(0))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await designated.GetAsync($"{Path(ws)}/review/briefs/{briefId}")).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await designated.PostAsJsonAsync($"{Path(ws)}/briefs/{briefId}/candidates/{candidate.Id}/reviews", Review(0))).StatusCode);
            var body = JsonDocument.Parse(await designated.GetStringAsync($"{Path(ws)}/review/briefs/{briefId}")).RootElement;
            Assert.Equal("INDEPENDENT_PASS", body.GetProperty("quality").GetString());

            // The designation never reaches an ordinary (ACTIVE) workspace.
            var (_, other, _, _) = await Setup();
            Assert.Equal(HttpStatusCode.Forbidden, (await designated.GetAsync($"{Path(other)}/review/briefs/{Guid.NewGuid()}")).StatusCode);
        }
        finally
        {
            config[FactoryArtworkCustody.WorkspaceSetting] = null;
            config[InternalAssessmentReviewers.Setting] = null;
        }
    }
}
