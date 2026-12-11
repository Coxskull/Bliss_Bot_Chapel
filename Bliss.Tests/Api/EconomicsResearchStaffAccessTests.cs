using System.Net;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-015 section 05: in restricted-preview production the edge gate answers every unlisted route with 503, so the staff
// economics research and benchmark-evidence routes need their own exact, default-off opening; their reads are staff-only.
public sealed class EconomicsResearchStaffAccessTests : IClassFixture<OidcSecurityApiFactory>
{
    private readonly OidcSecurityApiFactory _factory;

    public EconomicsResearchStaffAccessTests(OidcSecurityApiFactory factory) => _factory = factory;

    private static readonly string Id = "5b0c2f1e-8d4a-4c3b-9e7f-1a2b3c4d5e6f";

    public static TheoryData<string, string> Opened => new()
    {
        { "GET", "/api/economics/benchmark-evidence" },
        { "GET", "/api/economics/research-runs" },
        { "GET", $"/api/economics/research-runs/{Id}" },
        { "POST", "/api/economics/research-runs" },
        { "POST", $"/api/economics/research-runs/{Id}/candidates" },
        { "POST", $"/api/economics/research-candidates/{Id}/review" },
    };

    public static TheoryData<string, string> NeverOpened => new()
    {
        { "DELETE", "/api/economics/research-runs" },
        { "POST", "/api/economics/benchmark-evidence" },
        { "GET", $"/api/economics/research-runs/{Id}/candidates" },
        { "POST", $"/api/economics/research-runs/{Id}/candidates/extra" },
        { "POST", "/api/economics/research-runs/not-a-guid/candidates" },
        { "POST", "/api/economics/research-runs/00000000-0000-0000-0000-000000000000/candidates" },
        { "GET", "/api/economics/markets" },   // not staff-only, so never opened by this gate
        { "GET", "/api/economics/pricing-models" },
        { "GET", "/api/economics/observations" },
        { "POST", "/api/economics/quotes" },
        { "GET", "/api/economics/benchmark-evidence/" },
        { "GET", "/API/economics/benchmark-evidence" },
    };

    [Theory]
    [MemberData(nameof(Opened))]
    public void Exact_research_routes_open_only_with_their_switch(string method, string path)
    {
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path)));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), true, true, true, true, true));   // other switches do not open it
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), economicsResearchStaffEnabled: true));
    }

    [Theory]
    [MemberData(nameof(NeverOpened))]
    public void Other_methods_shapes_and_economics_routes_stay_closed(string method, string path) =>
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), economicsResearchStaffEnabled: true));

    [Theory]
    [InlineData("/api/economics/benchmark-evidence")]
    [InlineData("/api/economics/research-runs")]
    public async Task Research_reads_are_staff_only(string path)
    {
        var anonymous = _factory.CreateSecureClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);

        var signedInNonStaff = _factory.CreateSecureClient();
        signedInNonStaff.DefaultRequestHeaders.Add("X-Test-Name", "Advertiser");
        Assert.Equal(HttpStatusCode.Forbidden, (await signedInNonStaff.GetAsync(path)).StatusCode);

        foreach (var role in new[] { "bliss.operator", "bliss.reviewer", "bliss.admin" })
        {
            var staff = _factory.CreateSecureClient();
            staff.DefaultRequestHeaders.Add("X-Test-Name", "Staff " + role);
            staff.DefaultRequestHeaders.Add("X-Test-Roles", role);
            Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync(path)).StatusCode);
        }
    }

    // The real Program pipeline in production's mode (restricted preview, public-advertiser-registration gate, staff
    // identity provider), with disposable test authentication: the switch, the gate and the staff policy together.
    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Restricted(OidcSecurityApiFactory factory, bool staffAccess) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Authentication:SupabaseEnabled", "true");
            builder.UseSetting("Authentication:AdvertiserRegistrationRequested", "true");
            builder.UseSetting("Authentication:StaffCreativeReadinessRequested", "true");
            builder.UseSetting("Authentication:StaffCreativePreparationRequested", "true");
            builder.UseSetting("Runtime:RestrictedPreview", "true");
            builder.UseSetting("Runtime:PublicAdvertiserRegistrationOnly", "true");
            builder.UseSetting("Runtime:EconomicsResearch:StaffAccessEnabled", staffAccess ? "true" : "false");
        });

    private static HttpClient Client(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app, string? role, string name = "Pipeline user")
    {
        var client = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://app.alphacreativecontent.com"), AllowAutoRedirect = false, HandleCookies = true
        });
        if (role is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-Name", name);
            if (role.Length > 0) client.DefaultRequestHeaders.Add("X-Test-Roles", role);
        }
        return client;
    }

    [Fact]
    public async Task Restricted_preview_pipeline_keeps_research_closed_by_default()
    {
        await using var baseFactory = new OidcSecurityApiFactory();
        await using var app = Restricted(baseFactory, staffAccess: false);
        using var staff = Client(app, "bliss.operator");
        foreach (var path in new[] { "/api/economics/benchmark-evidence", "/api/economics/research-runs", "/api/economics/markets" })
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await staff.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Restricted_preview_pipeline_with_the_switch_admits_staff_only_and_nothing_else()
    {
        await using var baseFactory = new OidcSecurityApiFactory();
        await using var app = Restricted(baseFactory, staffAccess: true);
        using var anonymous = Client(app, null);
        using var advertiser = Client(app, "", "Signed-in advertiser");
        using var staff = Client(app, "bliss.operator");
        foreach (var path in new[] { "/api/economics/benchmark-evidence", "/api/economics/research-runs" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await advertiser.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync(path)).StatusCode);
        }
        // Not staff-only, so not opened, even for staff with the switch on; other economics routes stay closed too.
        foreach (var path in new[] { "/api/economics/markets", "/api/economics/pricing-models", "/api/economics/observations" })
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await staff.GetAsync(path)).StatusCode);
        // Writes: the global CSRF check applies; a non-operator is refused by the controller policy.
        var body = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsync("/api/economics/research-runs", body)).StatusCode);
        var csrf = (await System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<SessionResponse>(advertiser, "/api/auth/session"))?.CsrfToken;
        if (csrf is not null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/economics/research-runs") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            Assert.Equal(HttpStatusCode.Forbidden, (await advertiser.SendAsync(request)).StatusCode);
        }
    }
}
