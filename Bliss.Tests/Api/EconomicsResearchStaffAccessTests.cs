using System.Net;
using Bliss.Api.Runtime;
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
        { "GET", "/api/economics/markets" },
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
}
