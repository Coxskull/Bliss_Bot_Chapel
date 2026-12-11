using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// Issue #891 stage 3: the default-off Commercial Desk endpoints through the real HTTP pipeline (synthetic identities,
// no database writes): unsafe requests without the CSRF token are refused before the controller, and with it neither
// a customer nor an operator reaches preview or issue while the desk is off. The restricted-preview edge gate does
// not expose the paths at all.
public sealed class CustomQuoteDeskHttpTests
{
    private static readonly string[] Routes = ["/api/internal/custom-quote-desk/preview", "/api/internal/custom-quote-desk/issue"];

    private static readonly object Body = new
    {
        quoteId = Guid.NewGuid(), marginBasisPoints = 2000, taxJurisdiction = "PH", taxBasisPoints = 1200,
        taxSourceReference = "synthetic", taxVerified = true, validDays = 14,
        previewSha256 = new string('a', 64), idempotencyKey = Guid.NewGuid(), termsReviewed = true
    };

    private static HttpClient Client(AdvertiserPrivacyHttpFactory factory, string subject, string mode)
    {
        var client = factory.CreateSecureClient();
        client.DefaultRequestHeaders.Add("X-Fixture-Subject", subject);
        client.DefaultRequestHeaders.Add("X-Fixture-Mode", mode);
        return client;
    }

    private static async Task<string> Csrf(HttpClient client)
    {
        using var response = await client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Assert.IsType<string>(json.RootElement.GetProperty("csrfToken").GetString());
    }

    [Fact]
    public async Task Desk_endpoints_require_csrf_and_are_closed_to_customers_and_staff_while_off()
    {
        await using var factory = new AdvertiserPrivacyHttpFactory(operatorReviewEnabled: true);
        foreach (var (subject, mode) in new[] { ("fixture-b", "pending"), ("fixture-operator", "operator") })
        {
            using var client = Client(factory, subject, mode);
            foreach (var route in Routes)
                Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, Body)).StatusCode);   // no CSRF token
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await Csrf(client));
            foreach (var route in Routes)
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route, Body)).StatusCode);    // desk off / not staff
        }
        using var anonymous = factory.CreateSecureClient();
        foreach (var route in Routes)
            Assert.NotEqual(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync(route, Body)).StatusCode);
    }

    [Fact]
    public void Restricted_preview_edge_gate_does_not_expose_the_desk()
    {
        foreach (var route in Routes)
            foreach (var method in new[] { "GET", "POST" })
            {
                Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(route)));
                Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(route), staffCreativePreparationEnabled: true));
            }
    }
}
