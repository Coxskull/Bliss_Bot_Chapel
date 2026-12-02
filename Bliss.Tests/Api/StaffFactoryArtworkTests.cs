using System.Security.Claims;
using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

public sealed class StaffFactoryArtworkTests
{
    private const string Authority = "https://issuer.example";
    private const string Id = "f63c329c-d45d-421b-a3f5-a02b0f842ccb";
    [Fact]
    public void Restricted_preview_allows_only_exact_staff_read_paths()
    {
        foreach (var path in new[] { "/api/internal/factory-artwork", "/api/internal/factory-artwork/" + Id + "/artwork", "/api/internal/factory-artwork/" + Id + "/branded" })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        }
        foreach (var path in new[] { "/api/internal/factory-artwork/not-a-guid/artwork", "/api/internal/factory-artwork/" + Id + "/files", "/api/internal/factory-artwork/" + Id + "/branded/extra" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
    }
    [Theory]
    [InlineData("customer", true, 403)]
    [InlineData("staff", false, 403)]
    [InlineData("staff", true, 503)]
    public async Task Staff_only_and_missing_credential_fail_closed_without_network(string subject, bool enabled, int status)
    {
        var options = new BlissAuthenticationOptions { Enabled = true, SupabaseEnabled = true, Authority = Authority,
            StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = enabled,
            ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"] };
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", subject), new Claim("roles", "bliss.operator", ClaimValueTypes.String, Authority, Authority)], "test", "name", "roles")) };
        var controller = new StaffFactoryArtworkController(options, new ConfigurationBuilder().Build())
        { ControllerContext = new ControllerContext { HttpContext = context } };
        var result = await controller.List(null, null, CancellationToken.None);
        Assert.Equal(status, result is ObjectResult o ? o.StatusCode : Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Equal("private, no-store", context.Response.Headers.CacheControl.ToString());
        var image = await controller.Image(Guid.Parse(Id), "branded", CancellationToken.None);
        Assert.Equal(status, Assert.IsType<StatusCodeResult>(image).StatusCode);
    }
}
