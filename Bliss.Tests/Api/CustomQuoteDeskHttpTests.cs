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
        // A pending applicant is confined to the registration lane before CSRF is even evaluated: refused either way.
        using (var applicant = Client(factory, "fixture-b", "pending"))
        {
            foreach (var route in Routes)
                Assert.Equal(HttpStatusCode.Forbidden, (await applicant.PostAsJsonAsync(route, Body)).StatusCode);
            applicant.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await Csrf(applicant));
            foreach (var route in Routes)
                Assert.Equal(HttpStatusCode.Forbidden, (await applicant.PostAsJsonAsync(route, Body)).StatusCode);
        }
        // An operator without the CSRF token is refused by the global antiforgery check; with it, the desk is still off.
        using (var staff = Client(factory, "fixture-operator", "operator"))
        {
            foreach (var route in Routes)
                Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync(route, Body)).StatusCode);
            staff.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await Csrf(staff));
            foreach (var route in Routes)
                Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsJsonAsync(route, Body)).StatusCode);
        }
        using var anonymous = factory.CreateSecureClient();
        foreach (var route in Routes)
            Assert.NotEqual(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync(route, Body)).StatusCode);
    }

    // With the desk enabled for an authorized operator (issuance still off), the antiforgery check alone decides:
    // without the token 400, with it the request reaches the controller, which refuses issuance as disabled (409).
    [Fact]
    public async Task Enabled_desk_for_authorized_staff_is_guarded_by_csrf_and_issuance_stays_off()
    {
        await using var factory = new AdvertiserPrivacyHttpFactory(operatorReviewEnabled: true, extraSettings: new Dictionary<string, string>
        {
            ["Authentication:StaffCreativeReadinessRequested"] = "true",
            ["Authentication:StaffCreativePreparationRequested"] = "true",
            ["Runtime:CustomQuoteDesk:Enabled"] = "true",
        });
        using var staff = Client(factory, "fixture-operator", "operator");
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync(Routes[1], Body)).StatusCode);
        staff.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await Csrf(staff));
        using var disabled = await staff.PostAsJsonAsync(Routes[1], Body);
        Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
        Assert.Contains("CUSTOM_QUOTE_ISSUANCE_DISABLED", await disabled.Content.ReadAsStringAsync());
        // A customer with a valid token on the enabled desk is still refused.
        using var applicant = Client(factory, "fixture-b", "pending");
        applicant.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await Csrf(applicant));
        Assert.Equal(HttpStatusCode.Forbidden, (await applicant.PostAsJsonAsync(Routes[1], Body)).StatusCode);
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
