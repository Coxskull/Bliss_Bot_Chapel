using System.Security.Claims;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-COMMERCIAL-BRIDGE-20261218-01 (found by the HTTP checkout end-to-end test): both advertiser identities that the
// custom-quote controller accepts (the registered member's pending-marker identity and the issuer-stamped self-service
// identity) were refused by the advertiser API boundaries before the controller, so no customer could ever list, accept
// or pay a custom quote. Exactly the customer routes (list, accept, checkout, accept-delivery) are now opened, only with the same drafts switch the membership lookup
// already needs; every other path stays refused, and the restricted-preview edge gate still does not expose them.
public sealed class CustomQuoteCustomerRouteBoundaryTests
{
    private const string Issuer = "https://alpha-auth.example.invalid";

    private static BlissAuthenticationOptions Options(bool drafts = true, bool membership = true) => new()
    {
        Enabled = true, SupabaseEnabled = true, Authority = Issuer, ClientId = "synthetic-client",
        AdvertiserRegistrationRequested = true, AdvertiserSelfServiceRequested = true,
        AdvertiserMembershipSelfServiceRequested = membership, AdvertiserCampaignDraftsRequested = drafts,
    };

    private static ClaimsPrincipal Member() => new(new ClaimsIdentity(new[]
    {
        new Claim("sub", "fictional-member"), new Claim("email_verified", "true"),
        new Claim(BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType, "true", ClaimValueTypes.Boolean, Issuer, Issuer),
    }, "test"));

    private static ClaimsPrincipal SelfService() => new(new ClaimsIdentity(new[]
    {
        new Claim("sub", "fictional-self-service"), new Claim("roles", "bliss.advertiser", ClaimValueTypes.String, Issuer, Issuer),
        new Claim("advertiser_id", Guid.NewGuid().ToString("D"), ClaimValueTypes.String, Issuer, Issuer),
        new Claim(BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType, "true", ClaimValueTypes.Boolean, Issuer, Issuer),
    }, "test"));

    private static HttpContext Context(ClaimsPrincipal user, string method, string path)
    {
        var context = new DefaultHttpContext { User = user };
        context.Request.Method = method;
        context.Request.Path = path;
        return context;
    }

    private static readonly (string Method, string Path)[] Opened =
    [
        ("GET", "/api/advertisers/my-custom-quotes"),
        ("POST", "/api/advertisers/my-custom-quotes/accept"),
        ("POST", "/api/advertisers/my-custom-quotes/checkout"),
        ("POST", "/api/advertisers/my-custom-quotes/accept-delivery"),
    ];

    private static readonly (string Method, string Path)[] StillClosed =
    [
        ("POST", "/api/advertisers/my-custom-quotes"),
        ("GET", "/api/advertisers/my-custom-quotes/accept"),
        ("GET", "/api/advertisers/my-custom-quotes/checkout"),
        ("PUT", "/api/advertisers/my-custom-quotes/checkout"),
        ("DELETE", "/api/advertisers/my-custom-quotes"),
        ("POST", "/api/advertisers/my-custom-quotes/reconcile"),
        ("POST", "/api/advertisers/my-custom-quotes/checkout/extra"),
        ("POST", "/api/advertisers/my-custom-quotes/accept/"),
        ("POST", "/api/internal/custom-quote-desk/reconcile"),
        ("POST", "/api/internal/custom-quote-desk/issue"),
        ("GET", "/api/advertisers/my-custom-quotes/accept-delivery"),
        ("POST", "/api/advertisers/my-custom-quotes/accept-delivery/extra"),
        ("GET", "/api/internal/custom-quote-desk/orders"),
        ("POST", "/api/internal/custom-quote-desk/production-orders"),
        ("GET", "/api/campaigns"),
    ];

    [Fact]
    public void Exactly_the_customer_routes_pass_the_member_boundary_and_only_with_the_drafts_switch()
    {
        foreach (var (method, path) in Opened)
        {
            Assert.False(AdvertiserRegistrationBoundary.ShouldDeny(Context(Member(), method, path), Options()), method + " " + path);
            Assert.True(AdvertiserRegistrationBoundary.ShouldDeny(Context(Member(), method, path), Options(drafts: false)), method + " " + path);
            Assert.True(AdvertiserRegistrationBoundary.ShouldDeny(Context(Member(), method, path), Options(membership: false)), method + " " + path);
        }
        foreach (var (method, path) in StillClosed)
            Assert.True(AdvertiserRegistrationBoundary.ShouldDeny(Context(Member(), method, path), Options()), method + " " + path);
    }

    [Fact]
    public void Exactly_the_customer_routes_pass_the_self_service_boundary_and_only_with_the_drafts_switch()
    {
        foreach (var (method, path) in Opened)
        {
            Assert.False(AdvertiserApiBoundary.ShouldDeny(Context(SelfService(), method, path), Options()), method + " " + path);
            Assert.True(AdvertiserApiBoundary.ShouldDeny(Context(SelfService(), method, path), Options(drafts: false)), method + " " + path);
        }
        foreach (var (method, path) in StillClosed)
            Assert.True(AdvertiserApiBoundary.ShouldDeny(Context(SelfService(), method, path), Options()), method + " " + path);
    }

    [Fact]
    public void Restricted_preview_edge_gate_still_does_not_expose_custom_quote_routes()
    {
        foreach (var (method, path) in Opened.Concat(StillClosed.Where(x => x.Path.Contains("custom-quote", StringComparison.Ordinal))))
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), staffCreativePreparationEnabled: true), method + " " + path);
    }
}
