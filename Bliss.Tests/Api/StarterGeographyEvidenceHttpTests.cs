using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Domain.CreativeAcademy;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bliss.Tests.Api;

// T03 paid Starter geography rule through the real ASP.NET pipeline (in-memory store, fictional identities, no provider, no
// payment, no dispatch). Flag OFF keeps today's behavior; flag ON holds customer preview and NEW staff releases until the latest
// staff PASS was recorded with staff market evidence, while an already released artwork stays as it is.
public sealed class StarterGeographyEvidenceHttpTests
{
    private const string Issuer = "https://identity.example.test";
    private const string Staff = "5a1e0c4d-1111-4222-8333-944455566677", LegacyStaff = "starter-legacy-staff";
    private static readonly string[] Customers = ["starter-customer-1", "starter-customer-2", "starter-customer-3", "starter-customer-4"];
    private const string Recipe = "Approved fictional recipe for a neighborhood pharmacy in Taipei.";

    private sealed class Factory(bool geography) : WebApplicationFactory<Program>
    {
        private readonly string db = Guid.NewGuid().ToString();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            foreach (var (k, v) in new Dictionary<string, string>
            {
                ["Enabled"] = "true", ["SupabaseEnabled"] = "true", ["Authority"] = Issuer, ["ClientId"] = "starter-geography-fixture",
                ["AdvertiserSelfServiceRequested"] = "true", ["AdvertiserCampaignDraftsRequested"] = "true",
                ["AdvertiserCreativeProviderConsentRequested"] = "true", ["AdvertiserCreativeArtworkRequested"] = "true",
                ["StaffCreativeReadinessRequested"] = "true", ["StaffCreativePreparationRequested"] = "true",
                ["StarterArtworkDeliveryRequested"] = "true", ["StarterPaymentReconciliationRequested"] = "true",
                ["StarterGeographyEvidenceRequested"] = geography ? "true" : "false",
                ["ApprovedTestSubjects:0"] = Staff, ["ApprovedTestSubjects:1"] = LegacyStaff,
                ["ApprovedRegistrationOperatorSubjects:0"] = Staff, ["ApprovedRegistrationOperatorSubjects:1"] = LegacyStaff,
            }) builder.UseSetting("Authentication:" + k, v);
            for (var i = 0; i < Customers.Length; i++) builder.UseSetting($"Authentication:ApprovedAdvertiserSubjects:{i}", Customers[i]);
            builder.UseSetting("Runtime:WriteRateLimitPermitLimit", "1000");
            builder.UseSetting("Runtime:RateLimitWindowSeconds", "600");
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(DbContextOptions<BlissDbContext>)
                    || d.ServiceType == typeof(Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<BlissDbContext>)
                    || d.ServiceType == typeof(BlissDbContext)).ToArray()) services.Remove(d);
                services.AddDbContext<BlissDbContext>(o => o.UseInMemoryDatabase(db).ConfigureWarnings(w =>
                    w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
                services.AddAuthentication(o =>
                {
                    o.DefaultAuthenticateScheme = Identities.Scheme; o.DefaultChallengeScheme = Identities.Scheme; o.DefaultForbidScheme = Identities.Scheme;
                }).AddScheme<AuthenticationSchemeOptions, Identities>(Identities.Scheme, _ => { });
            });
        }
        public HttpClient Secure() => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true });
    }

    // Fictional identities only. "staff": issuer-bound subject (verified principal when the subject is a UUID); "customer": the
    // approved self-service advertiser shape.
    private sealed class Identities(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        public const string Scheme = "StarterGeographyFixture";
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Fixture-Subject", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("sub", sub.ToString(), ClaimValueTypes.String, Issuer, Issuer) };
            if (Request.Headers.TryGetValue("X-Fixture-Advertiser", out var advertiser))
            {
                claims.Add(new Claim("roles", "bliss.advertiser", ClaimValueTypes.String, Issuer, Issuer));
                claims.Add(new Claim("advertiser_id", advertiser.ToString(), ClaimValueTypes.String, Issuer, Issuer));
                claims.Add(new Claim(BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType, "true", ClaimValueTypes.Boolean, Issuer, Issuer));
            }
            else claims.Add(new Claim("roles", "bliss.operator", ClaimValueTypes.String, Issuer, Issuer));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme, "sub", "roles")), Scheme)));
        }
    }

    private sealed record Seeded(Guid Advertiser, Guid Workspace, Guid Campaign, string Digest, Guid Brief, Guid Run, string Customer, string ImageSha256);

    private static async Task<Seeded> Seed(Factory factory, string customer)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
        var now = DateTime.UtcNow;
        Guid advertiser = Guid.NewGuid(), program = Guid.NewGuid(), opportunity = Guid.NewGuid(), campaign = Guid.NewGuid(),
            workspace = Guid.NewGuid(), brand = Guid.NewGuid(), brief = Guid.NewGuid(), consent = Guid.NewGuid(), run = Guid.NewGuid();
        const string name = "Fictional Taipei pharmacy launch", description = "Fictional brief: neighborhood awareness in Taipei.";
        var digest = StaffCreativePreparationController.CampaignDigest(campaign, name, description);
        var recipeSha = ControlledAiService.Hash(Recipe);
        db.Advertisers.Add(new Advertiser { Id = advertiser, Name = "Fictional Pharmacy " + customer, CreatedAt = now });
        db.Add(new AdvertiserProgram { Id = program, AdvertiserId = advertiser, Name = "Draft", ExternalProgramId = "alpha:customer-campaign-draft:v1", Status = "DRAFT" });
        db.Add(new AdvertiserOpportunity { Id = opportunity, AdvertiserProgramId = program, Name = name, Description = description, Status = "DRAFT", AuthorityStatus = "UNVERIFIED" });
        db.Add(new Campaign { Id = campaign, AdvertiserOpportunityId = opportunity, Name = name, Status = "DRAFT", AuthorityStatus = "UNVERIFIED", CreatedAt = now });
        db.Add(new AdvertiserAccountMembership { Id = Guid.NewGuid(), Subject = customer, AdvertiserId = advertiser, Status = "ACTIVE", CreatedAt = now });
        db.Add(new AdvertiserRegistrationReceipt { Id = Guid.NewGuid(), RequestKey = Guid.NewGuid(), Subject = customer, AdvertiserId = advertiser,
            RequestSha256 = new string('0', 64), PrivacyNoticeVersion = AdvertiserRegistrationController.PrivacyNoticeVersion,
            TermsVersion = AdvertiserRegistrationController.TermsVersion, ProcessingConsent = true, TermsAccepted = true, CreatedAt = now });
        db.WeddingPlannerWorkspaces.Add(new WeddingPlannerWorkspace { Id = workspace, AdvertiserId = advertiser, IsPrimary = true, Status = "ACTIVE",
            SourceSystem = "STARTER_GEOGRAPHY_TEST", IdempotencyKey = "geo-" + workspace.ToString("N"), CreatedAt = now, UpdatedAt = now });
        db.WeddingPlannerBrandDna.Add(new WeddingPlannerBrandDna { Id = brand, WorkspaceId = workspace, Version = 1, Status = "CONFIRMED",
            BrandName = "Fictional Pharmacy", Niche = "pharmacy", Market = "Taipei, Taiwan", Language = "English",
            IdempotencyKey = "brand-" + brand.ToString("N"), CreatedAt = now });
        db.Add(new AcademyProductionBrief { Id = brief, WorkspaceId = workspace, BrandDnaId = brand, Family = "pharmacy", Headline = "Fictional",
            Cta = "Visit", IdempotencyKey = CampaignRecipeRevision.OriginalKey(campaign, digest), RecipeSha256 = recipeSha,
            BrandSnapshotJson = "{\"version\":1}",
            ProductionBriefJson = JsonSerializer.Serialize(new { market = "Taipei, Taiwan", language = "English", generationRecipe = Recipe,
                casting = new { status = "MARKET_RESEARCH_REQUIRED", market = "Taipei, Taiwan", researchRequired = true } }),
            CreatedAt = now });
        db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = consent, AdvertiserId = advertiser, WorkspaceId = workspace,
            Action = AdvertiserCampaignDraftsController.ProviderConsentAction, ActorType = "ADVERTISER", ActorLabel = customer, Outcome = "GRANTED",
            Detail = AdvertiserCampaignDraftsController.ProviderConsentScope(campaign, digest, brief, recipeSha), OccurredAt = now });
        var png = Bliss.Tests.Persistence.PaidStarterRetryPostgresTests.Png(120);
        var sha = Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant();
        var snapshot = JsonSerializer.Serialize(new { consentReceiptId = consent, recipeSha256 = recipeSha, productionRecipe = Recipe });
        db.ControlledAiRuns.Add(new ControlledAiRun { Id = run, WorkspaceId = workspace, BriefId = brief, Kind = "IMAGE", Status = "SUCCEEDED_PENDING_REVIEW",
            Provider = "OpenAI", Model = AdvertiserCampaignDraftsController.ProviderConsentModel, InputSnapshotJson = snapshot,
            InputSha256 = ControlledAiService.Hash(snapshot), RequestSha256 = ControlledAiService.Hash(snapshot),
            IdempotencyKey = CampaignImageAuthorization.RunKey(brief), ActorLabel = "fixture", ReservedUsd = .25m, ActualUsd = .2m,
            CostStatus = "PROVIDER_REPORTED", ProviderRequestId = "fixture-request", OutputImage = png, OutputSha256 = sha, CreatedAt = now });
        await db.SaveChangesAsync();
        return new(advertiser, workspace, campaign, digest, brief, run, customer, sha);
    }

    private static async Task<HttpClient> Client(Factory factory, string subject, Guid? advertiser = null)
    {
        var client = factory.Secure();
        client.DefaultRequestHeaders.Add("X-Fixture-Subject", subject);
        if (advertiser is { } a) client.DefaultRequestHeaders.Add("X-Fixture-Advertiser", a.ToString("D"));
        using var session = await client.GetAsync("/api/auth/session");
        using var json = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", json.RootElement.GetProperty("csrfToken").GetString());
        return client;
    }

    private static StaffImageReviewRequest Staffing(Seeded s, string action, Guid? candidate = null, RecordProductionReview? review = null,
        AcademyProductionService.RecordGeographyEvidence? evidence = null) => action == "RELEASE"
        ? new(s.Campaign, s.Digest, s.Workspace, s.Brief, s.Run, action, candidate, null, Guid.NewGuid(), true, true)
        : new(s.Campaign, s.Digest, s.Workspace, s.Brief, s.Run, action, candidate, review, GeographyEvidence: evidence);
    private static RecordProductionReview Pass(int version, string key) =>
        new(version, "PASS", "PASS", "PASS", "PASS", "PASS", false, "Fictional fixture artwork reviewed against the brief.", "", "", key);
    private static AcademyProductionService.RecordGeographyEvidence Evidence() =>
        new([new("Owner-supplied storefront photographs of the fictional Taipei branch, reviewed for local context.", null)], "starter-geo");

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Post(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        var json = response.Content.Headers.ContentType?.MediaType == "application/json" && text.Length > 0
            ? JsonDocument.Parse(text).RootElement.Clone() : default;
        return (response.StatusCode, json);
    }
    private const string StaffRoute = "/api/internal/creative-image-review", ArtworkRoute = "/api/advertisers/my-campaign-drafts/creative-artwork";

    private static async Task<(Guid Candidate, Guid Review)> AttachAndPass(HttpClient staff, Seeded s, int version, string key, Guid? candidate = null)
    {
        if (candidate is null)
        {
            var attached = await Post(staff, StaffRoute, Staffing(s, "ATTACH"));
            Assert.Equal(HttpStatusCode.OK, attached.Status);
            candidate = attached.Body.GetProperty("candidateId").GetGuid();
        }
        var reviewed = await Post(staff, StaffRoute, Staffing(s, "REVIEW", candidate, Pass(version, key)));
        Assert.Equal(HttpStatusCode.OK, reviewed.Status);
        return (candidate.Value, reviewed.Body.GetProperty("reviewId").GetGuid());
    }
    private static async Task<HttpStatusCode> Preview(HttpClient customer, Seeded s, Guid candidate, Guid review) =>
        (await Post(customer, ArtworkRoute, new CampaignArtworkRequest(s.Campaign, "PREVIEW", candidate, review, s.ImageSha256, null, null, null))).Status;
    // Simulates a customer approval recorded before the rule was enabled (the approval path itself is unchanged by this PR).
    private static async Task<Guid> PriorApproval(Factory factory, Seeded s, Guid candidate, Guid review, int version)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
        var id = Guid.NewGuid();
        db.Add(new CandidateApprovalDecision { Id = id, CandidateId = candidate, ReviewId = review, Stage = "ADVERTISER", ScopeKey = "ADVERTISER",
            Version = version, Decision = "APPROVE", Status = "RECORDED", Rationale = "Fictional approval.", ActorSubject = s.Customer,
            ActorLabel = s.Customer, IdempotencyKey = "approve-" + id.ToString("N"), RequestSha256 = new string('0', 64), CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Flag_off_keeps_existing_preview_status_and_release_behavior_and_offers_no_new_write()
    {
        await using var factory = new Factory(geography: false);
        var s = await Seed(factory, Customers[0]);
        var staff = await Client(factory, Staff);
        var customer = await Client(factory, s.Customer, s.Advertiser);
        var (candidate, review) = await AttachAndPass(staff, s, 0, "off-pass");

        Assert.Equal(HttpStatusCode.OK, await Preview(customer, s, candidate, review));              // PASS without evidence: unchanged
        var status = await Post(staff, StaffRoute, Staffing(s, "STATUS"));
        Assert.Equal(HttpStatusCode.OK, status.Status);
        Assert.False(status.Body.TryGetProperty("geography", out var g) && g.ValueKind != JsonValueKind.Null); // no new readback
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(staff, StaffRoute, Staffing(s, "GEOGRAPHY_EVIDENCE", evidence: Evidence()))).Status);
        await PriorApproval(factory, s, candidate, review, 1);
        var release = await Post(staff, StaffRoute, Staffing(s, "RELEASE", candidate));
        Assert.Equal(HttpStatusCode.Conflict, release.Status);
        Assert.Equal("Matching current reconciled order required.", release.Body.GetProperty("error").GetString()); // reaches payment check
    }

    [Fact]
    public async Task Flag_on_holds_preview_and_new_release_until_a_fresh_pass_recorded_with_verified_staff_evidence()
    {
        await using var factory = new Factory(geography: true);
        var s = await Seed(factory, Customers[1]);
        var staff = await Client(factory, Staff);
        var legacy = await Client(factory, LegacyStaff);
        var customer = await Client(factory, s.Customer, s.Advertiser);
        var (candidate, first) = await AttachAndPass(staff, s, 0, "on-first");

        // Missing evidence: customer cannot see it, staff see an actionable hold, a pre-enable approval cannot be released.
        Assert.Equal(HttpStatusCode.NotFound, await Preview(customer, s, candidate, first));
        var status = await Post(staff, StaffRoute, Staffing(s, "STATUS"));
        Assert.True(status.Body.GetProperty("geography").GetProperty("held").GetBoolean());
        Assert.Equal(AcademyProductionService.GeographyEvidenceRequired, status.Body.GetProperty("geography").GetProperty("status").GetString());
        await PriorApproval(factory, s, candidate, first, 1);
        var held = await Post(staff, StaffRoute, Staffing(s, "RELEASE", candidate));
        Assert.Equal(HttpStatusCode.Conflict, held.Status);
        Assert.Equal(AcademyProductionService.GeographyEvidenceRequired, held.Body.GetProperty("status").GetString());
        Assert.Equal("HELD", held.Body.GetProperty("release").GetString());

        // Evidence needs a verified principal; later evidence without a fresh review changes nothing.
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(legacy, StaffRoute, Staffing(s, "GEOGRAPHY_EVIDENCE", evidence: Evidence()))).Status);
        var recorded = await Post(staff, StaffRoute, Staffing(s, "GEOGRAPHY_EVIDENCE", evidence: Evidence()));
        Assert.Equal(HttpStatusCode.Created, recorded.Status);
        Assert.True(recorded.Body.GetProperty("freshReviewRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, await Preview(customer, s, candidate, first));
        Assert.Equal(AcademyProductionService.GeographyEvidenceRequired,
            (await Post(staff, StaffRoute, Staffing(s, "RELEASE", candidate))).Body.GetProperty("status").GetString());

        // A fresh PASS recorded after the evidence is eligible; the old approval no longer matches, so release needs a new one.
        var (_, fresh) = await AttachAndPass(staff, s, 1, "on-fresh", candidate);
        Assert.Equal(HttpStatusCode.OK, await Preview(customer, s, candidate, fresh));
        var after = await Post(staff, StaffRoute, Staffing(s, "STATUS"));
        Assert.False(after.Body.GetProperty("geography").GetProperty("held").GetBoolean());
        Assert.Equal("Latest staff PASS and independent advertiser approval required.",
            (await Post(staff, StaffRoute, Staffing(s, "RELEASE", candidate))).Body.GetProperty("error").GetString());
        await PriorApproval(factory, s, candidate, fresh, 2);
        Assert.Equal("Matching current reconciled order required.",
            (await Post(staff, StaffRoute, Staffing(s, "RELEASE", candidate))).Body.GetProperty("error").GetString()); // every existing check still applies
    }

    [Fact]
    public async Task Flag_on_preserves_an_artwork_already_released_before_enablement()
    {
        await using var factory = new Factory(geography: true);
        var s = await Seed(factory, Customers[2]);
        var staff = await Client(factory, Staff);
        var customer = await Client(factory, s.Customer, s.Advertiser);
        var (candidate, review) = await AttachAndPass(staff, s, 0, "released-pass");
        var approval = await PriorApproval(factory, s, candidate, review, 1);
        using (var scope = factory.Services.CreateScope())
        {
            // A release recorded before enablement for this exact artwork (fulfilled record; never re-held, never rewritten).
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = Guid.NewGuid(), AdvertiserId = s.Advertiser, WorkspaceId = s.Workspace,
                Action = StarterArtworkDelivery.ReleaseAction, ActorType = "OPERATOR", ActorLabel = Staff, Outcome = "RELEASED",
                Detail = Guid.NewGuid().ToString("N") + StarterArtworkDelivery.Suffix(s.Campaign, candidate, review, approval, s.ImageSha256),
                OccurredAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.OK, await Preview(customer, s, candidate, review));
        Assert.False((await Post(staff, StaffRoute, Staffing(s, "STATUS"))).Body.GetProperty("geography").GetProperty("held").GetBoolean());
    }
}
