using System.Net;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

public sealed class AskAlphaFrontendTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("TRUE", false)]
    [InlineData("1", false)]
    [InlineData("true", true)]
    public void Only_explicit_release_flag_enables_frontend(string? value, bool enabled)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["ALPHA_ASK_ALPHA_FRONTEND_ENABLED"] = value
        }).Build();
        Assert.Equal(enabled, AskAlphaFrontend.IsEnabled(config));
        Assert.Equal("unmodified", AskAlphaFrontend.Render("unmodified", false));
        Assert.Throws<InvalidOperationException>(() => AskAlphaFrontend.Render("unmodified", true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Both_homepage_routes_have_matching_consent_and_csp_without_opening_workspaces(bool enabled, bool supabaseEnabled)
    {
        await using var baseFactory = new OidcSecurityApiFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ALPHA_ASK_ALPHA_FRONTEND_ENABLED", enabled ? "true" : "false");
            builder.UseSetting("Authentication:SupabaseEnabled", supabaseEnabled.ToString());
            builder.UseSetting("Authentication:AdvertiserRegistrationRequested", supabaseEnabled.ToString());
            builder.UseSetting("Runtime:RestrictedPreview", "true");
            builder.UseSetting("Runtime:PublicAdvertiserRegistrationOnly", supabaseEnabled.ToString());
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions {
            BaseAddress = new Uri("https://app.alphacreativecontent.com"), AllowAutoRedirect = false
        });
        string? first = null;
        foreach (var path in new[] { "/", "/index.html", "/INDEX.HTML" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains($"data-ask-alpha-ai=\"{(enabled ? "true" : "false")}\"", html);
            Assert.Contains("id=\"ask-alpha-ai-consent-panel\" hidden", html);
            Assert.DoesNotContain("id=\"ask-alpha-ai-consent\" type=\"checkbox\" checked", html);
            Assert.Contains("/alpha-privacy.html#ask-alpha-ai", html);
            Assert.Equal(!enabled, html.Contains("Messages stay in this tab and are not submitted.", StringComparison.Ordinal));
            var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
            Assert.Equal(enabled, csp.Contains(AskAlphaFrontend.GatewayOrigin, StringComparison.Ordinal));
            Assert.DoesNotContain("connect-src *", csp);
            if (first is null) first = html;
            else Assert.Equal(first, html);
        }
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/index.html"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        foreach (var path in new[] { "/operations", "/production.html", "/api/operations/fuel" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain(AskAlphaFrontend.GatewayOrigin, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        }
    }
}
