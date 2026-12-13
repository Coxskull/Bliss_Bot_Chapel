using System.Net;
using System.Security.Claims;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// AGM-015 T02: least-privilege staff commercial review/preview access behind Runtime:CommercialReview:StaffAccessEnabled
// (default off), on the issuer-assigned staff roles. Opens only the budget-link review/decisions and the desk preview;
// never issuance or other staff functions; refuses anonymous, customers and non-staff.
public sealed class CommercialReviewStaffAccessTests : IClassFixture<OidcSecurityApiFactory>
{
    private const string Review = "/api/internal/customer-budget-links";
    private const string Unlink = "/api/internal/customer-budget-links/unlink";
    private const string Preview = "/api/internal/custom-quote-desk/preview";
    private const string Issue = "/api/internal/custom-quote-desk/issue";
    private static readonly string AdvertiserQuery = "?advertiserId=4df9e4d8-13c2-42ff-b4d1-b90ea53a8787";

    private readonly OidcSecurityApiFactory _factory;
    public CommercialReviewStaffAccessTests(OidcSecurityApiFactory factory) => _factory = factory;

    [Fact]
    public void Gate_opens_exactly_the_review_preview_paths_and_only_with_the_switch()
    {
        foreach (var (method, path) in new[] { ("GET", Review), ("POST", Review), ("POST", Unlink), ("POST", Preview) })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path)));
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), economicsResearchStaffEnabled: true));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), commercialReviewStaffEnabled: true));
        }
        foreach (var (method, path) in new[]
        {
            ("POST", Issue), ("GET", Preview), ("GET", Unlink), ("DELETE", Review), ("PUT", Review),
            ("POST", "/api/internal/custom-quote-desk"), ("POST", Review + "/"), ("POST", "/API/internal/customer-budget-links"),
            ("POST", "/api/internal/commercial-placement-quote"), ("GET", "/api/internal/creative-preparation/queue"),
            ("POST", "/api/internal/creative-preparation/starter-offer"), ("GET", "/api/internal/commercial-opportunities"),
            ("POST", "/api/internal/commercial-proposal/offer"), ("POST", "/webhooks/stripe/starter"),
        })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), commercialReviewStaffEnabled: true));
    }

    private static readonly BlissAuthenticationOptions Auth = new() { Enabled = true, SupabaseEnabled = true };

    private static ClaimsPrincipal User(string? role, params (string Type, string Value)[] extra)
    {
        if (role is null) return new ClaimsPrincipal(new ClaimsIdentity());
        var claims = new List<Claim> { new("sub", "subject-1") };
        if (role.Length > 0) claims.Add(new Claim(ClaimTypes.Role, role));
        claims.AddRange(extra.Select(x => new Claim(x.Type, x.Value)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test", "name", ClaimTypes.Role));
    }

    [Fact]
    public void Access_predicate_is_staff_role_only_and_refuses_any_customer_or_creator_scope()
    {
        Assert.False(CommercialReviewAccess.CanRead(User(null), Auth));                      // anonymous
        Assert.False(CommercialReviewAccess.CanRead(User(""), Auth));                        // signed in, no role
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.viewer"), Auth));            // unrelated role
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.advertiser"), Auth));
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.creator"), Auth));
        Assert.True(CommercialReviewAccess.CanRead(User("bliss.reviewer"), Auth));
        Assert.False(CommercialReviewAccess.CanDecide(User("bliss.reviewer"), Auth));         // review is not a decision
        foreach (var role in new[] { "bliss.operator", "bliss.admin" })
            Assert.True(CommercialReviewAccess.CanRead(User(role), Auth) && CommercialReviewAccess.CanDecide(User(role), Auth));
        // A staff role never overrides a customer or creator scope on the same identity.
        foreach (var (type, value) in new[] { ("advertiser_id", Guid.NewGuid().ToString()), ("bliss_creator_id", Guid.NewGuid().ToString()),
                     ("bliss_review_workspace_id", Guid.NewGuid().ToString()), (BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType, "true"),
                     (BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType, "true"),
                     (BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType, "true") })
            Assert.False(CommercialReviewAccess.CanRead(User("bliss.operator", (type, value)), Auth), type);
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.operator", ("sub", "second-subject")), Auth));   // ambiguous subject

        IConfiguration Config(string? value) => new ConfigurationBuilder().AddInMemoryCollection(
            value is null ? [] : new Dictionary<string, string?> { [CommercialReviewAccess.FlagKey] = value }).Build();
        Assert.False(CommercialReviewAccess.Enabled(Config(null), Auth));                    // default off
        Assert.False(CommercialReviewAccess.Enabled(Config("false"), Auth));
        Assert.True(CommercialReviewAccess.Enabled(Config("true"), Auth));
        Assert.False(CommercialReviewAccess.Enabled(Config("true"), new BlissAuthenticationOptions { Enabled = true, SupabaseEnabled = false }));
        Assert.False(CommercialReviewAccess.Enabled(Config("true"), new BlissAuthenticationOptions { Enabled = false, SupabaseEnabled = true }));
    }

    // Production mode: restricted preview + public-advertiser-registration gate + staff identity provider, the existing
    // staff-preparation switches on (as in production) but no approved-subject lists, and the new switch as given.
    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Restricted(OidcSecurityApiFactory factory, bool commercialReview) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Authentication:SupabaseEnabled", "true");
            builder.UseSetting("Authentication:AdvertiserRegistrationRequested", "true");
            builder.UseSetting("Authentication:StaffCreativeReadinessRequested", "true");
            builder.UseSetting("Authentication:StaffCreativePreparationRequested", "true");
            builder.UseSetting("Runtime:RestrictedPreview", "true");
            builder.UseSetting("Runtime:PublicAdvertiserRegistrationOnly", "true");
            builder.UseSetting(CommercialReviewAccess.FlagKey, commercialReview ? "true" : "false");
        });

    private static HttpClient Client(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app, string? role,
        string name = "Pipeline user", Guid? advertiserId = null)
    {
        var client = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://app.alphacreativecontent.com"), AllowAutoRedirect = false, HandleCookies = true
        });
        if (role is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-Name", name);
            if (role.Length > 0) client.DefaultRequestHeaders.Add("X-Test-Roles", role);
            if (advertiserId is Guid id) client.DefaultRequestHeaders.Add("X-Test-Advertiser-Id", id.ToString());
        }
        return client;
    }

    private static async Task<HttpStatusCode> Post(HttpClient client, string path, string body = "{}")
    {
        var csrf = (await System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<SessionResponse>(client, "/api/auth/session"))?.CsrfToken;
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task Without_the_switch_the_routes_stay_closed_or_refused_for_staff_roles()
    {
        await using var baseFactory = new OidcSecurityApiFactory();
        await using var app = Restricted(baseFactory, commercialReview: false);
        using var staff = Client(app, "bliss.operator");
        // The review path is still listed for the pre-existing approved-staff lane; without an approved subject it refuses.
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(Review + AdvertiserQuery)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Post(staff, Preview));
    }

    [Fact]
    public async Task With_the_switch_staff_roles_reach_review_and_preview_and_everyone_else_is_refused()
    {
        await using var baseFactory = new OidcSecurityApiFactory();
        await using var app = Restricted(baseFactory, commercialReview: true);
        using var anonymous = Client(app, null);
        using var signedInNoRole = Client(app, "", "Signed-in user");
        using var advertiser = Client(app, "bliss.advertiser", "Customer", Guid.NewGuid());
        using var operatorWithCustomerScope = Client(app, "bliss.operator", "Scoped operator", Guid.NewGuid());
        using var viewer = Client(app, "bliss.viewer", "Viewer");
        using var reviewer = Client(app, "bliss.reviewer", "Reviewer");
        using var staff = Client(app, "bliss.operator", "Operator");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Review + AdvertiserQuery)).StatusCode);
        foreach (var refused in new[] { signedInNoRole, advertiser, operatorWithCustomerScope, viewer })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await refused.GetAsync(Review + AdvertiserQuery)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, await Post(refused, Review));
            Assert.Equal(HttpStatusCode.Forbidden, await Post(refused, Preview,
                """{"quoteId":"00000000-0000-4000-8000-000000000001","marginBasisPoints":0,"taxJurisdiction":"PH","taxBasisPoints":0,"taxSourceReference":"x","taxVerified":false,"validDays":1}"""));
        }

        // Staff roles pass the gate and the role check; the in-memory test store has no budget table (503), and the
        // preview of an unknown quote is 404 or 503 depending on the store: never 403, never 401.
        foreach (var reader in new[] { reviewer, staff })
        {
            var status = (await reader.GetAsync(Review + AdvertiserQuery)).StatusCode;
            Assert.True(status is HttpStatusCode.OK or HttpStatusCode.ServiceUnavailable, status.ToString());
            var preview = await Post(reader, Preview,
                """{"quoteId":"00000000-0000-4000-8000-000000000001","marginBasisPoints":0,"taxJurisdiction":"PH","taxBasisPoints":0,"taxSourceReference":"x","taxVerified":false,"validDays":1}""");
            Assert.True(preview is HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable or HttpStatusCode.Conflict, preview.ToString());
        }
        // Review is not a decision: a reviewer cannot link or unlink; an operator passes the role check.
        Assert.Equal(HttpStatusCode.Forbidden, await Post(reviewer, Review));
        Assert.Equal(HttpStatusCode.Forbidden, await Post(reviewer, Unlink));
        Assert.NotEqual(HttpStatusCode.Forbidden, await Post(staff, Review));

        // Issuance and unrelated staff functions stay closed even for staff with the switch on.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Post(staff, Issue));
        // Pre-existing approved-staff routes keep their own approved-subject check: the new switch grants nothing there.
        Assert.Equal(HttpStatusCode.Forbidden, await Post(staff, "/api/internal/commercial-placement-quote"));
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/internal/creative-preparation/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await staff.GetAsync("/api/internal/commercial-fleet-quote/unlisted")).StatusCode);
    }
}
