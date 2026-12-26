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
    private static readonly string AdvertiserQuery = "?advertiserId=" + Guid.Parse("7a1c0de5-0000-4000-8000-00000000c0de");   // synthetic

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
    private static readonly string[] Listed = ["subject-1"];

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
        Assert.False(CommercialReviewAccess.CanRead(User(null), Auth, Listed));                      // anonymous
        Assert.False(CommercialReviewAccess.CanRead(User(""), Auth, Listed));                        // signed in, no role
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.viewer"), Auth, Listed));            // unrelated role
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.advertiser"), Auth, Listed));
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.creator"), Auth, Listed));
        Assert.True(CommercialReviewAccess.CanRead(User("bliss.reviewer"), Auth, Listed));
        Assert.False(CommercialReviewAccess.CanDecide(User("bliss.reviewer"), Auth, Listed));         // review is not a decision
        foreach (var role in new[] { "bliss.operator", "bliss.admin" })
            Assert.True(CommercialReviewAccess.CanRead(User(role), Auth, Listed) && CommercialReviewAccess.CanDecide(User(role), Auth, Listed));
        // A staff role never overrides a customer or creator scope on the same identity.
        foreach (var (type, value) in new[] { ("advertiser_id", Guid.NewGuid().ToString()), ("bliss_creator_id", Guid.NewGuid().ToString()),
                     ("bliss_review_workspace_id", Guid.NewGuid().ToString()), (BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType, "true"),
                     (BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType, "true"),
                     (BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType, "true") })
            Assert.False(CommercialReviewAccess.CanRead(User("bliss.operator", (type, value)), Auth, Listed), type);
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.operator", ("sub", "second-subject")), Auth, Listed));   // ambiguous subject
        // Bounded release: only explicitly listed subjects, whatever their role.
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.operator"), Auth, new[] { "someone-else" }));
        Assert.False(CommercialReviewAccess.CanDecide(User("bliss.admin"), Auth, Array.Empty<string>()));

        IConfiguration Config(string? value, params string[] subjects)
        {
            var settings = new Dictionary<string, string?>();
            if (value is not null) settings[CommercialReviewAccess.FlagKey] = value;
            for (var i = 0; i < subjects.Length; i++) settings[CommercialReviewAccess.SubjectsKey + ":" + i] = subjects[i];
            return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        }
        Assert.False(CommercialReviewAccess.Enabled(Config(null, "subject-1"), Auth));       // default off
        Assert.False(CommercialReviewAccess.Enabled(Config("false", "subject-1"), Auth));
        Assert.False(CommercialReviewAccess.Enabled(Config("true"), Auth));                  // fail closed: no listed subject
        Assert.False(CommercialReviewAccess.Enabled(Config("true", " ", ""), Auth));
        Assert.True(CommercialReviewAccess.Enabled(Config("true", "subject-1"), Auth));
        Assert.True(CommercialReviewAccess.CanRead(User("bliss.reviewer"), Auth, Config("true", "subject-1")));
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.reviewer"), Auth, Config("true", "subject-2")));
        Assert.False(CommercialReviewAccess.CanRead(User("bliss.reviewer"), Auth, Config("false", "subject-1")));
        Assert.False(CommercialReviewAccess.Enabled(Config("true", "subject-1"), new BlissAuthenticationOptions { Enabled = true, SupabaseEnabled = false }));
        Assert.False(CommercialReviewAccess.Enabled(Config("true", "subject-1"), new BlissAuthenticationOptions { Enabled = false, SupabaseEnabled = true }));
    }

    // Production mode: restricted preview + public-advertiser-registration gate + staff identity provider, the existing
    // staff-preparation switches on (as in production) but no approved-subject lists, and the new switch as given.
    // Listed subjects (the test handler's subject is "test-" + name): every refused identity is listed too, so the refusals
    // below come from the role and scope checks, not from the allowlist.
    private static readonly string[] ListedNames = ["Operator", "Reviewer", "Viewer", "Customer", "Scoped operator", "Signed-in user"];

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Restricted(OidcSecurityApiFactory factory, bool commercialReview,
        bool listSubjects = true) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Authentication:SupabaseEnabled", "true");
            builder.UseSetting("Authentication:AdvertiserRegistrationRequested", "true");
            builder.UseSetting("Authentication:StaffCreativeReadinessRequested", "true");
            builder.UseSetting("Authentication:StaffCreativePreparationRequested", "true");
            builder.UseSetting("Runtime:RestrictedPreview", "true");
            builder.UseSetting("Runtime:PublicAdvertiserRegistrationOnly", "true");
            builder.UseSetting(CommercialReviewAccess.FlagKey, commercialReview ? "true" : "false");
            if (listSubjects)
                for (var i = 0; i < ListedNames.Length; i++)
                    builder.UseSetting(CommercialReviewAccess.SubjectsKey + ":" + i, "test-" + ListedNames[i]);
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
    public async Task With_the_switch_but_no_listed_subject_nothing_opens()
    {
        await using var baseFactory = new OidcSecurityApiFactory();
        await using var app = Restricted(baseFactory, commercialReview: true, listSubjects: false);
        using var staff = Client(app, "bliss.operator", "Operator");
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
        using var unlistedOperator = Client(app, "bliss.operator", "Unlisted operator");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Review + AdvertiserQuery)).StatusCode);
        foreach (var refused in new[] { signedInNoRole, advertiser, operatorWithCustomerScope, viewer, unlistedOperator })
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
        // (An empty body fails model validation before the controller's own staff check; either way nothing is granted.)
        var placement = await Post(staff, "/api/internal/commercial-placement-quote");
        Assert.True(placement is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest, placement.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/internal/creative-preparation/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await staff.GetAsync("/api/internal/commercial-fleet-quote/unlisted")).StatusCode);
    }

    // #575 8088156027 item 2 / review 8088448478: the custom-quote orders readback opens to listed commercial-review staff as a
    // read-only view, at the edge gate and in the controller, with the desk switch off (as in production). Writes stay closed.
    [Fact]
    public async Task Orders_readback_is_read_only_for_listed_review_staff_and_refused_for_everyone_else()
    {
        const string Orders = "/api/internal/custom-quote-desk/orders";
        await using (var baseOff = new OidcSecurityApiFactory())
        await using (var off = Restricted(baseOff, commercialReview: false))
        {
            using var staffOff = Client(off, "bliss.operator", "Operator");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await staffOff.GetAsync(Orders)).StatusCode);   // gate closed without the switch
        }

        await using var baseFactory = new OidcSecurityApiFactory();
        await using var app = Restricted(baseFactory, commercialReview: true);
        using var anonymous = Client(app, null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Orders)).StatusCode);
        foreach (var (role, name, scoped) in new[]
                 {
                     ("", "Signed-in user", false), ("bliss.advertiser", "Customer", true), ("bliss.operator", "Scoped operator", true),
                     ("bliss.viewer", "Viewer", false), ("bliss.operator", "Unlisted operator", false)
                 })
        {
            using var refused = Client(app, role, name, scoped ? Guid.NewGuid() : null);
            Assert.Equal(HttpStatusCode.Forbidden, (await refused.GetAsync(Orders)).StatusCode);
        }
        foreach (var (role, name) in new[] { ("bliss.reviewer", "Reviewer"), ("bliss.operator", "Operator") })
        {
            using var reader = Client(app, role, name);
            var status = (await reader.GetAsync(Orders)).StatusCode;
            Assert.NotEqual(HttpStatusCode.Forbidden, status);       // past the gate and the controller's access check
            Assert.NotEqual(HttpStatusCode.Unauthorized, status);
            // Reading never opens the order actions: the desk switch is off, so they refuse at the gate or the controller.
            foreach (var write in new[] { "/api/internal/custom-quote-desk/reconcile", "/api/internal/custom-quote-desk/production-orders",
                         "/api/internal/custom-quote-desk/issue", Orders })
            {
                var refusedWrite = await Post(reader, write);
                Assert.True(refusedWrite is HttpStatusCode.ServiceUnavailable or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed,
                    write + " " + refusedWrite);
            }
        }
        Assert.Equal(new { reconcile = false, startProduction = false, resolvePaymentReview = false, recordProduction = false }.ToString(),
            Bliss.Api.Controllers.StaffCustomQuoteDeskController.ReadOnlyCapabilities.ToString());
    }
}
