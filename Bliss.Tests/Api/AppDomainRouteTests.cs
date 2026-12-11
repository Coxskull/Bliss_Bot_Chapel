using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Bliss.Tests.Api;

// Real Program pipeline with disposable test authentication, never a hosted login.
public sealed class AppDomainRouteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_serves_login_shells_but_no_anonymous_account_or_internal_data(bool creatorEnabled)
    {
        await using var baseFactory = new OidcSecurityApiFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Authentication:SupabaseEnabled", "true");
            builder.UseSetting("Authentication:AdvertiserRegistrationRequested", "true");
            builder.UseSetting("Authentication:CreatorRegistrationRequested", creatorEnabled.ToString());
            builder.UseSetting("Authentication:StaffCreativeReadinessRequested", "true");
            builder.UseSetting("Authentication:StaffCreativePreparationRequested", "true");
            builder.UseSetting("Runtime:RestrictedPreview", "true");
            builder.UseSetting("Runtime:PublicAdvertiserRegistrationOnly", "true");
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions {
            BaseAddress = new Uri("https://app.alphacreativecontent.com"), AllowAutoRedirect = false
        });
        foreach (var path in new[] { "/", "/index.html", "/advertiser-login.html", "/creator-login.html",
            "/login.html", "/advertiser-dashboard.html", "/oauth-consent.html",
            "/creator-account.html", "/source-media.html", "/acquisition.html", "/workspace-access.html" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("<html", await response.Content.ReadAsStringAsync());
        }
        foreach (var path in new[] { "/creator-registration.html", "/creator-dashboard.html", "/creator-operator-review.html" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(creatorEnabled ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        var session = await client.GetFromJsonAsync<SessionResponse>("/api/auth/session");
        foreach (var path in new[] { "/bliss-ui.css", "/alpha-brand-system.css", "/assets/alpha-global-media-logo.svg", "/favicon.ico", "/launch-navigation.js", "/launch-status.js" }.Concat(Bliss.Api.Runtime.PublicArtwork.Paths))
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.NotEmpty(await response.Content.ReadAsByteArrayAsync());
            if (path.StartsWith("/assets/agx/", StringComparison.Ordinal))
                Assert.Equal(path.EndsWith(".avif", StringComparison.Ordinal) ? "image/avif" : "image/webp", response.Content.Headers.ContentType?.MediaType);
        }
        Assert.NotNull(session);
        Assert.True(session.AuthenticationEnabled);
        Assert.False(session.AccessAllowed);
        Assert.False(session.IsAuthenticated);
        Assert.False(session.CanWrite);
        Assert.False(session.CanReview);
        Assert.Null(session.CsrfToken);
        foreach (var path in new[] { "/api/advertisers/me", "/api/creators/registration",
            "/api/internal/creative-readiness", "/api/advertisers/operator-review", "/api/creators/operator-review" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(!creatorEnabled && path.StartsWith("/api/creators/", StringComparison.Ordinal)
                ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Unauthorized, response.StatusCode);
        }
        foreach (var path in new[] { "/operations", "/production.html", "/api/wedding-planner/workspaces",
            "/internal-academy-assessment.html", "/swagger/index.html", "/source-media/index.html",
            "/acquisition/index.html", "/api/demonstrations/library", "/api/operations/fuel" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/advertisers/me");
        preflight.Headers.Add("Origin", "https://attacker.example.test");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        using var cors = await client.SendAsync(preflight);
        Assert.False(cors.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(cors.Headers.Contains("Access-Control-Allow-Credentials"));
        using var logout = await client.PostAsync("/api/auth/logout", new StringContent(""));
        Assert.Equal(HttpStatusCode.Unauthorized, logout.StatusCode);
    }
}
