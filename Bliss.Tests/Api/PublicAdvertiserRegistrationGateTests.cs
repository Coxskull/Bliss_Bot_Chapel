using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

public sealed class PublicAdvertiserRegistrationGateTests
{
    [Theory]
    [InlineData("GET", "/advertiser-registration.html")]
    [InlineData("GET", "/advertiser-registration.js")]
    [InlineData("GET", "/advertiser-account-privacy.html")]
    [InlineData("GET", "/advertiser-account-terms.html")]
    [InlineData("GET", "/alpha-intake.css")]
    [InlineData("GET", "/bliss-ui.css")]
    [InlineData("HEAD", "/bliss-ui.css")]
    [InlineData("GET", "/assets/alpha-global-media-logo.svg")]
    [InlineData("HEAD", "/assets/alpha-global-media-logo.svg")]
    [InlineData("GET", "/favicon.ico")]
    [InlineData("HEAD", "/favicon.ico")]
    [InlineData("GET", "/advertiser-login.html")]
    [InlineData("GET", "/creator-login.html")]
    [InlineData("HEAD", "/creator-login.html")]
    [InlineData("GET", "/login.html")]
    [InlineData("HEAD", "/login.html")]
    [InlineData("GET", "/advertiser-dashboard.html")]
    [InlineData("GET", "/advertiser-dashboard.js")]
    [InlineData("GET", "/creator-dashboard.css")]
    [InlineData("GET", "/api/advertisers/registration-status")]
    [InlineData("GET", "/api/advertisers/me")]
    [InlineData("GET", "/api/advertisers/my-campaign-drafts")]
    [InlineData("POST", "/api/advertisers/my-campaign-drafts")]
    [InlineData("POST", "/api/advertisers/my-campaign-drafts/creative-handoff-preview")]
    [InlineData("GET", "/advertiser-campaign-drafts.js")]
    [InlineData("GET", "/advertiser-operator-review.html")]
    [InlineData("GET", "/advertiser-operator-review.js")]
    [InlineData("GET", "/api/advertisers/operator-review")]
    [InlineData("POST", "/api/advertisers/operator-review")]
    [InlineData("GET", "/api/auth/session")]
    [InlineData("GET", "/api/auth/login")]
    [InlineData("GET", "/api/auth/supabase-config")]
    [InlineData("GET", "/oauth-consent.html")]
    [InlineData("GET", "/oauth-consent.css")]
    [InlineData("GET", "/oauth-consent.bundle.js")]
    [InlineData("GET", "/signin-oidc")]
    [InlineData("POST", "/signin-oidc")]
    [InlineData("POST", "/api/advertisers/register")]
    [InlineData("POST", "/api/auth/logout")]
    [InlineData("GET", "/")]
    [InlineData("GET", "/health/live")]
    [InlineData("GET", "/invitation-entry.js")]
    [InlineData("GET", "/account-setup.html")]
    [InlineData("GET", "/account-setup.bundle.js")]
    public void Only_registration_consent_and_OIDC_routes_are_public(string method, string path) =>
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path)));

    [Theory]
    [InlineData("POST", "/api/creators/register")]
    [InlineData("POST", "/bliss-ui.css")]
    [InlineData("GET", "/bliss-ui.css/other")]
    [InlineData("POST", "/assets/alpha-global-media-logo.svg")]
    [InlineData("GET", "/assets/alpha-global-media-logo.svg/other")]
    [InlineData("GET", "/assets/other.svg")]
    [InlineData("POST", "/favicon.ico")]
    [InlineData("POST", "/api/advertisers/registration-status")]
    [InlineData("GET", "/api/advertisers/registration-status/other")]
    [InlineData("POST", "/api/advertisers/me")]
    [InlineData("DELETE", "/api/advertisers/my-campaign-drafts")]
    [InlineData("GET", "/api/advertisers/my-campaign-drafts/creative-handoff-preview")]
    [InlineData("POST", "/api/advertisers/my-campaign-drafts/creative-handoff-preview/other")]
    [InlineData("GET", "/api/advertisers/my-campaign-drafts/other")]
    [InlineData("DELETE", "/api/advertisers/operator-review")]
    [InlineData("GET", "/api/advertisers/operator-review/other")]
    [InlineData("GET", "/api/advertisers")]
    [InlineData("GET", "/api/advertisers/privacy-requests")]
    [InlineData("POST", "/api/advertisers/privacy-requests")]
    [InlineData("GET", "/api/advertisers/privacy-requests/operator-queue")]
    [InlineData("GET", "/api/campaigns")]
    [InlineData("POST", "/api/operations/trigger")]
    [InlineData("GET", "/swagger/index.html")]
    [InlineData("GET", "/operations/index.html")]
    [InlineData("GET", "/oauth-consent.js")]
    [InlineData("POST", "/oauth-consent.html")]
    [InlineData("GET", "/oauth-consent.html/other")]
    [InlineData("GET", "/api/auth/logout")]
    [InlineData("GET", "/api/advertisers/register")]
    [InlineData("POST", "/api/auth/session")]
    [InlineData("DELETE", "/api/advertisers/register")]
    [InlineData("POST", "/join-advertiser.html")]
    [InlineData("GET", "/api/advertisers/register/foo")]
    [InlineData("POST", "/signin-oidc/bypass")]
    [InlineData("POST", "/account-setup.html")]
    [InlineData("GET", "/account-setup.js")]
    [InlineData("GET", "/account-setup.html/other")]
    [InlineData("POST", "/login.html")]
    [InlineData("POST", "/creator-login.html")]
    [InlineData("GET", "/creator-login.html/other")]
    [InlineData("POST", "/invitation-entry.js")]
    public void Other_business_and_wrong_method_routes_remain_denied(string method, string path) =>
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path)));

    [Theory]
    [InlineData("GET", "/creator-registration.html")]
    [InlineData("HEAD", "/creator-registration.js")]
    [InlineData("GET", "/api/creators/registration")]
    [InlineData("POST", "/api/creators/register")]
    [InlineData("GET", "/alpha-privacy.html")]
    [InlineData("GET", "/alpha-terms.html")]
    [InlineData("GET", "/creator-account-privacy.html")]
    [InlineData("GET", "/creator-account-terms.html")]
    public void Creator_registration_routes_require_a_separate_release_flag(string method, string path)
    {
        var request = new PathString(path);
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, request));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed(method, request, creatorRegistrationEnabled: true));
    }

    [Theory]
    [InlineData("GET", "/api/creators")]
    [InlineData("GET", "/api/creators/me")]
    [InlineData("POST", "/api/creators/registration")]
    [InlineData("GET", "/api/creators/register")]
    [InlineData("POST", "/api/creators/register/other")]
    [InlineData("GET", "/creator-registration-preview.html")]
    [InlineData("GET", "/operations")]
    [InlineData("POST", "/api/campaigns")]
    [InlineData("POST", "/api/payments")]
    public void Creator_release_does_not_open_other_business_or_internal_routes(string method, string path) =>
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method,
            new PathString(path), creatorRegistrationEnabled: true));

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public void Staff_brand_stylesheet_requires_staff_preparation_release(string method)
    {
        var path = new PathString("/alpha-brand-system.css");
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, path));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed(method, path, staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", path, staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString("/alpha-brand-system.css/other"), staffCreativePreparationEnabled: true));
    }

    [Fact]
    public async Task Denied_request_returns_503_without_dispatching_pipeline()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/campaigns";
        context.Response.Body = new MemoryStream();
        var continued = false;
        await PublicAdvertiserRegistrationGate.InvokeAsync(context, () =>
        {
            continued = true;
            return Task.CompletedTask;
        });
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.False(continued);
        Assert.Equal("advertiser-registration-only", context.Response.Headers["X-Bliss-Mode"]);
    }

    [Fact]
    public void Open_pages_are_exactly_the_served_html_subset_of_the_gate()
    {
        var advertiserOnly = PublicAdvertiserRegistrationGate.OpenPages(creatorRegistrationEnabled: false);
        foreach (var page in new[] { "/", "/index.html", "/advertiser-login.html", "/creator-login.html", "/login.html",
                     "/advertiser-registration.html", "/advertiser-dashboard.html", "/services.html", "/contact.html" })
            Assert.Contains(page, advertiserOnly);
        foreach (var closed in new[] { "/production.html", "/brand-intake.html", "/ai-workspace.html", "/join-advertiser.html",
                     "/operations", "/source-media/index.html", "/acquisition/index.html", "/creator-dashboard.html" })
            Assert.DoesNotContain(closed, advertiserOnly);
        Assert.All(advertiserOnly, page => Assert.True(page == "/" || page.EndsWith(".html", StringComparison.Ordinal)));
        Assert.All(advertiserOnly, page => Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", page)));

        var withCreators = PublicAdvertiserRegistrationGate.OpenPages(creatorRegistrationEnabled: true);
        Assert.Contains("/creator-dashboard.html", withCreators);
        Assert.Contains("/creator-registration.html", withCreators);
        Assert.Contains("/join-creator.html", withCreators);
        Assert.All(withCreators, page => Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", page, creatorRegistrationEnabled: true)));
        Assert.DoesNotContain(withCreators, page => page.StartsWith("/api/", StringComparison.Ordinal) || page.EndsWith(".js", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "advertiser-registration-only")]
    [InlineData(true, "advertiser-and-creator-registration")]
    public async Task Preview_status_publishes_release_mode_and_open_pages(bool creators, string mode)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/preview-status";
        context.Response.Body = new MemoryStream();
        await PublicAdvertiserRegistrationGate.InvokeAsync(context, () => Task.CompletedTask, creatorRegistrationEnabled: creators);
        context.Response.Body.Position = 0;
        using var json = await System.Text.Json.JsonDocument.ParseAsync(context.Response.Body);
        var root = json.RootElement;
        Assert.True(root.GetProperty("restrictedPreview").GetBoolean());
        Assert.False(root.GetProperty("operational").GetBoolean());
        Assert.True(root.GetProperty("advertiserRegistrationOpen").GetBoolean());
        Assert.Equal(creators, root.GetProperty("creatorRegistrationOpen").GetBoolean());
        Assert.Equal(mode, root.GetProperty("releaseMode").GetString());
        var pages = root.GetProperty("openPages").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(PublicAdvertiserRegistrationGate.OpenPages(creators), pages);
        Assert.Equal(creators, pages.Contains("/creator-dashboard.html"));
    }

    private static async Task<(int Status, string? Location, bool Continued)> Invoke(string method, string path, string query = "", bool creators = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();
        var continued = false;
        await PublicAdvertiserRegistrationGate.InvokeAsync(context, () => { continued = true; return Task.CompletedTask; },
            creatorRegistrationEnabled: creators);
        return (context.Response.StatusCode, context.Response.Headers.Location.ToString(), continued);
    }

    [Theory]
    [InlineData("GET", "/join-advertiser.html", "?service=starter&market=MADRID")]
    [InlineData("HEAD", "/support.html", "")]
    [InlineData("GET", "/privacy-request.html", "")]
    [InlineData("GET", "/creator-account.html", "")]
    [InlineData("GET", "/advertising-medellin.html", "")]
    public async Task Corporate_only_pages_redirect_to_the_fixed_corporate_origin(string method, string path, string query)
    {
        var (status, location, continued) = await Invoke(method, path, query);
        Assert.Equal(StatusCodes.Status308PermanentRedirect, status);
        Assert.Equal("https://alphacreativecontent.com" + path + query, location);
        Assert.False(continued);
    }

    [Theory]
    [InlineData("POST", "/join-advertiser.html")]
    [InlineData("GET", "/join-advertiser.html/other")]
    [InlineData("GET", "/JOIN-ADVERTISER.HTML")]
    [InlineData("GET", "/production.html")]
    [InlineData("GET", "/operations")]
    public async Task Other_methods_paths_and_closed_pages_are_not_redirected(string method, string path)
    {
        var (status, location, continued) = await Invoke(method, path);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
        Assert.True(string.IsNullOrEmpty(location));
        Assert.False(continued);
    }

    [Fact]
    public async Task App_served_pages_are_never_redirected()
    {
        var (status, location, continued) = await Invoke("GET", "/join-creator.html", "", creators: true);
        Assert.True(continued);
        Assert.True(string.IsNullOrEmpty(location));
        Assert.All(PublicAdvertiserRegistrationGate.OpenPages(true), page => Assert.DoesNotContain(page, PublicAdvertiserRegistrationGate.CorporateOnlyPages.Where(c => c != "/join-creator.html")));
        Assert.All(PublicAdvertiserRegistrationGate.CorporateOnlyPages, page => Assert.StartsWith("/", page));
        Assert.Equal("https://alphacreativecontent.com", PublicAdvertiserRegistrationGate.CorporateOrigin);
        _ = status;
    }
}
