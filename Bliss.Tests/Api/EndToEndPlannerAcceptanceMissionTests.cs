using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bliss.Api.Contracts;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bliss.Tests.Api;

// P0 bounded end-to-end acceptance mission, part B (Wedding Planner chain): one advertiser workspace carried over the real HTTP
// pipeline and one database, synthetic data only, no provider, payment, delivery or outreach. Every Planner step is an HTTP write
// that reads back what the previous step persisted:
//   open workspace -> brand DNA draft + confirm -> Academy production brief -> candidate -> instructor review
//   -> advertiser / Alpha QA / inventory-fit approvals -> handoff plan -> measurement observation -> learning proposal -> review
// Only the accepted fictional Economics (quote, rate recommendation, campaign) are seeded through services, because they belong to
// the Commercial Desk lane, not the Planner. Each write is replayed once and must not duplicate history.
public sealed class EndToEndPlannerAcceptanceMissionTests : IClassFixture<WeddingPlannerOidcFactory>
{
    private readonly WeddingPlannerOidcFactory factory;
    public EndToEndPlannerAcceptanceMissionTests(WeddingPlannerOidcFactory factory) => this.factory = factory;

    private sealed record BrandWrite(WeddingPlannerBrandDna Revision, bool IsReplay);
    private sealed record BriefWrite(AcademyProductionBrief Brief, bool IsReplay, bool CampaignReady, string Delivery);
    private sealed record CandidateWrite(AcademyProductionCandidate Candidate, bool IsReplay);
    private sealed record ReviewWrite(AcademyProductionReview Review, bool IsReplay, bool CampaignReady);
    private sealed record DecisionWrite(CandidateApprovalDecision Decision, bool IsReplay, string Delivery);
    private sealed record PlanWrite(CreativeCampaignHandoff Handoff, bool IsReplay, bool CampaignActivated);
    private sealed record ObservationWrite(CampaignObservation Observation, bool IsReplay, bool ProductionChanged, string Delivery);
    private sealed record ProposalWrite(CampaignLearningProposal Proposal, bool IsReplay, bool ProductionChanged);
    private sealed record LearningReviewWrite(CampaignLearningReview Review, bool IsReplay);

    [Fact]
    public async Task One_workspace_flows_from_brand_dna_through_production_handoff_and_measurement_with_persisted_readbacks()
    {
        var databaseName = Guid.NewGuid().ToString();
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<BlissDbContext>(); services.RemoveAll<DbContextOptions<BlissDbContext>>();
            services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<BlissDbContext>>();
            services.AddDbContext<BlissDbContext>(options => options.UseInMemoryDatabase(databaseName));
        }));
        (Guid Campaign, Guid QuoteLine, Guid Quote, decimal Amount) economics;
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            await CreativeHandoffTestData.SeedReferenceData(db);
            economics = await CreativeHandoffTestData.SeedAcceptedEconomics(db);
        }
        var advertiser = Phase2DataSeeder.Advertiser2Id;
        var owner = await Client(app, "bliss.advertiser", "E2E Planner Owner", advertiser);
        var instructor = await Client(app, "bliss.admin", "E2E Academy Instructor");
        var qa = await Client(app, "bliss.admin", "E2E Alpha QA");
        var analyst = await Client(app, "bliss.operator", "E2E Measurement Analyst");
        var researchReviewer = await Client(app, "bliss.admin", "E2E Research Reviewer");

        // 1. Workspace and brand DNA (draft, then explicit confirmation). Replays return the same rows.
        var opened = await owner.PostAsJsonAsync("/api/wedding-planner/workspaces",
            new OpenWeddingPlannerWorkspaceRequest(advertiser, "E2E_PLANNER", "e2e-planner-workspace"));
        Assert.True(opened.IsSuccessStatusCode, await opened.Content.ReadAsStringAsync());
        var workspace = (await opened.Content.ReadFromJsonAsync<WeddingPlannerWorkspaceDto>())!.WorkspaceId;
        var root = $"/api/wedding-planner/workspaces/{workspace}";
        var brandFields = new BrandDnaFields("TEST Harbor Creative", "pharmacy", "São Paulo, Brazil", "Portuguese",
            "Burgundy", "Montserrat", "Fictional test awareness", "Test fixture only");
        var draft = new SaveBrandDnaRequest(brandFields, 0, "e2e-brand-draft");
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(root + "/brand-dna", draft)).StatusCode);
        Assert.True((await Read<BrandWrite>(await owner.PostAsJsonAsync(root + "/brand-dna", draft))).IsReplay);
        var confirm = new ConfirmBrandDnaRequest(1, "e2e-brand-confirm");
        var confirmed = await owner.PostAsJsonAsync(root + "/brand-dna/confirm", confirm);
        Assert.Equal(HttpStatusCode.Created, confirmed.StatusCode);
        var brand = (await Read<BrandWrite>(confirmed)).Revision;
        Assert.Equal("CONFIRMED", brand.Status);
        Assert.True((await Read<BrandWrite>(await owner.PostAsJsonAsync(root + "/brand-dna/confirm", confirm))).IsReplay);
        var brandHistory = (await owner.GetFromJsonAsync<List<WeddingPlannerBrandDna>>(root + "/brand-dna"))!;
        Assert.Equal(new[] { 1, 2 }, brandHistory.Select(x => x.Version));

        // 2. Academy production: brief from the confirmed brand, a candidate, and an instructor PASS review.
        var briefRequest = new CreateProductionBrief(brand.Id, "pharmacy", "TEST local care", "TEST visit", "e2e-brief");
        var briefResponse = await owner.PostAsJsonAsync(root + "/production/briefs", briefRequest);
        Assert.Equal(HttpStatusCode.Created, briefResponse.StatusCode);
        var brief = (await Read<BriefWrite>(briefResponse)).Brief;
        Assert.Equal(brand.Id, brief.BrandDnaId);
        Assert.True((await Read<BriefWrite>(await owner.PostAsJsonAsync(root + "/production/briefs", briefRequest))).IsReplay);
        var briefPath = $"{root}/production/briefs/{brief.Id}";
        var candidateRequest = new SubmitProductionCandidate(0, "E2E candidate", "Synthetic PNG; not real visual acceptance",
            CreativeHandoffTestData.Png, "e2e-candidate");
        var candidateResponse = await owner.PostAsJsonAsync(briefPath + "/candidates", candidateRequest);
        Assert.Equal(HttpStatusCode.Created, candidateResponse.StatusCode);
        var candidate = (await Read<CandidateWrite>(candidateResponse)).Candidate;
        Assert.True((await Read<CandidateWrite>(await owner.PostAsJsonAsync(briefPath + "/candidates", candidateRequest))).IsReplay);
        var reviewRequest = new RecordProductionReview(0, "PASS", "PASS", "PASS", "PASS", "PASS", false,
            "Synthetic instructor decision for the end-to-end mission", "", "", "e2e-production-review");
        var reviewPath = $"{briefPath}/candidates/{candidate.Id}/reviews";
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(reviewPath, reviewRequest)).StatusCode);
        var reviewResponse = await instructor.PostAsJsonAsync(reviewPath, reviewRequest);
        Assert.Equal(HttpStatusCode.Created, reviewResponse.StatusCode);
        var productionReview = (await Read<ReviewWrite>(reviewResponse)).Review;
        Assert.False((await Read<ReviewWrite>(await instructor.PostAsJsonAsync(reviewPath, reviewRequest))).CampaignReady);
        var briefReadback = await owner.GetStringAsync(briefPath);
        Assert.Contains(candidate.Id.ToString(), briefReadback);
        Assert.Contains(productionReview.Id.ToString(), briefReadback);

        // 3. Handoff: three distinct approvals, then one plan from accepted Economics. Nothing is activated or sent.
        var handoffRoot = root + "/handoff";
        async Task<Guid> Approve(HttpClient client, string stage)
        {
            var request = new DecideCandidateApproval(stage, "APPROVE", productionReview.Id,
                stage == "INVENTORY_FIT" ? CreativeHandoffFixture.Slot : null, 0, "Fictional human decision for the end-to-end mission",
                stage == "INVENTORY_FIT", stage == "INVENTORY_FIT", stage == "INVENTORY_FIT", $"e2e-approval-{stage.ToLowerInvariant().Replace('_', '-')}");
            var path = $"{handoffRoot}/candidates/{candidate.Id}/approvals";
            var response = await client.PostAsJsonAsync(path, request);
            Assert.True(response.StatusCode == HttpStatusCode.Created, $"{stage}: {await response.Content.ReadAsStringAsync()}");
            var decision = await Read<DecisionWrite>(response);
            Assert.Equal("NOT_SENT", decision.Delivery);
            Assert.True((await Read<DecisionWrite>(await client.PostAsJsonAsync(path, request))).IsReplay);
            return decision.Decision.Id;
        }
        var advertiserApproval = await Approve(owner, "ADVERTISER");
        var qaApproval = await Approve(qa, "ALPHA_QA");
        var fitApproval = await Approve(qa, "INVENTORY_FIT");
        var approvalsReadback = await owner.GetStringAsync($"{handoffRoot}/candidates/{candidate.Id}/approvals");
        foreach (var id in new[] { advertiserApproval, qaApproval, fitApproval }) Assert.Contains(id.ToString(), approvalsReadback);
        var planRequest = new PlanCreativeHandoff(candidate.Id, productionReview.Id, advertiserApproval, qaApproval, fitApproval,
            Phase2DataSeeder.MatchBrazilApprovedId, economics.Campaign, CreativeHandoffFixture.Slot, economics.QuoteLine, "e2e-handoff-plan");
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(handoffRoot + "/plans", planRequest)).StatusCode);
        var planResponse = await qa.PostAsJsonAsync(handoffRoot + "/plans", planRequest);
        Assert.True(planResponse.StatusCode == HttpStatusCode.Created, await planResponse.Content.ReadAsStringAsync());
        var plan = await Read<PlanWrite>(planResponse);
        Assert.False(plan.CampaignActivated);
        var handoff = plan.Handoff;
        Assert.Equal(candidate.Id, handoff.CandidateId);
        Assert.Equal("NOT_SENT", handoff.Delivery);
        using (var snapshot = JsonDocument.Parse(handoff.SnapshotJson))
            Assert.Equal(economics.Amount, snapshot.RootElement.GetProperty("lineAmount").GetDecimal());
        Assert.True((await Read<PlanWrite>(await qa.PostAsJsonAsync(handoffRoot + "/plans", planRequest))).IsReplay);
        Assert.Contains(handoff.Id.ToString(), await owner.GetStringAsync(handoffRoot + "/plans"));

        // 4. Measurement: a local validation observation on THAT handoff, a research proposal and an independent review.
        var measurementRoot = root + "/measurement";
        var now = DateTime.UtcNow.AddSeconds(-1);
        var observationRequest = new RecordCampaignObservation(handoff.Id, "LOCAL_VALIDATION", "E2E workflow fixture",
            "Fictional evidence, not real campaign performance", now, null, null, null, null, null, false, "e2e-observation");
        var observationResponse = await analyst.PostAsJsonAsync(measurementRoot + "/observations", observationRequest);
        Assert.Equal(HttpStatusCode.Created, observationResponse.StatusCode);
        var observationWrite = await Read<ObservationWrite>(observationResponse);
        Assert.False(observationWrite.ProductionChanged);
        Assert.Equal("NOT_SENT", observationWrite.Delivery);
        var observation = observationWrite.Observation;
        Assert.Equal(handoff.Id, observation.HandoffId);
        Assert.Equal(handoff.SnapshotJson, observation.LineageSnapshotJson);
        Assert.True((await Read<ObservationWrite>(await analyst.PostAsJsonAsync(measurementRoot + "/observations", observationRequest))).IsReplay);
        var proposalRequest = new ProposeCampaignLearning(observation.Id, "TEST improve readability",
            "Compare fictional layouts in a controlled review", "Independent human readability assessment", false, "e2e-proposal");
        var proposalResponse = await analyst.PostAsJsonAsync(measurementRoot + "/proposals", proposalRequest);
        Assert.Equal(HttpStatusCode.Created, proposalResponse.StatusCode);
        var proposal = (await Read<ProposalWrite>(proposalResponse)).Proposal;
        Assert.True((await Read<ProposalWrite>(await analyst.PostAsJsonAsync(measurementRoot + "/proposals", proposalRequest))).IsReplay);
        var learningReview = new ReviewCampaignLearning(0, "ACCEPT_FOR_RESEARCH", "Research only; nothing applied to production", false, "e2e-learning-review");
        var learningPath = $"{measurementRoot}/proposals/{proposal.Id}/reviews";
        var learningResponse = await researchReviewer.PostAsJsonAsync(learningPath, learningReview);
        Assert.Equal(HttpStatusCode.Created, learningResponse.StatusCode);
        Assert.True((await Read<LearningReviewWrite>(await researchReviewer.PostAsJsonAsync(learningPath, learningReview))).IsReplay);
        var measurementReadback = await owner.GetStringAsync(measurementRoot);
        Assert.Contains(observation.Id.ToString(), measurementReadback);
        Assert.Contains(proposal.Id.ToString(), measurementReadback);

        // 5. Reload: a fresh client and a fresh database scope see exactly one record per step, all linked, nothing sent.
        var reload = await Client(app, "bliss.advertiser", "E2E Planner Owner", advertiser);
        Assert.Contains(handoff.Id.ToString(), await reload.GetStringAsync(handoffRoot + "/plans"));
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            Assert.Equal(2, await db.WeddingPlannerBrandDna.AsNoTracking().CountAsync(x => x.WorkspaceId == workspace));
            Assert.Equal(brand.Id, (await db.AcademyProductionBriefs.AsNoTracking().SingleAsync(x => x.WorkspaceId == workspace)).BrandDnaId);
            Assert.Equal(brief.Id, (await db.AcademyProductionCandidates.AsNoTracking().SingleAsync()).BriefId);
            Assert.Equal(candidate.Id, (await db.AcademyProductionReviews.AsNoTracking().SingleAsync()).CandidateId);
            Assert.Equal(3, await db.CandidateApprovalDecisions.AsNoTracking().CountAsync(x => x.CandidateId == candidate.Id));
            var storedHandoff = await db.CreativeCampaignHandoffs.AsNoTracking().SingleAsync();
            Assert.Equal(workspace, storedHandoff.WorkspaceId);
            Assert.Equal("NOT_SENT", storedHandoff.Delivery);
            Assert.Equal(storedHandoff.Id, (await db.CampaignObservations.AsNoTracking().SingleAsync()).HandoffId);
            var storedProposal = await db.CampaignLearningProposals.AsNoTracking().SingleAsync();
            Assert.Equal(observation.Id, storedProposal.ObservationId);
            Assert.Equal("PROPOSED", storedProposal.Status);
            Assert.Equal(proposal.Id, (await db.CampaignLearningReviews.AsNoTracking().SingleAsync()).ProposalId);
        }
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpClient> Client(WebApplicationFactory<Program> app, string roles, string name, Guid? advertiser = null)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Test-Name", name);
        client.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        if (advertiser.HasValue) client.DefaultRequestHeaders.Add("X-Test-Advertiser-Id", advertiser.Value.ToString());
        var session = await client.GetFromJsonAsync<SessionResponse>("/api/auth/session");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", session!.CsrfToken);
        return client;
    }
}
