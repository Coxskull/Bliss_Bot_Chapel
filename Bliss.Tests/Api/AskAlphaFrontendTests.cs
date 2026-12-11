using System.Net;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
        Assert.Equal("unmodified", AskAlphaFrontend.Render("unmodified", true));
    }

    [Fact]
    public async Task Missing_controls_serve_guided_html_without_gateway_permission_and_log_once()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            const string source = "<html><body data-ask-alpha-ai=\"false\">Guided help</body></html>";
            await File.WriteAllTextAsync(Path.Combine(directory, "index.html"), source);
            var logger = new RecordingLogger();
            using var services = new ServiceCollection().AddLogging(builder => builder.AddProvider(logger)).BuildServiceProvider();
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Method = HttpMethods.Get;
            context.Response.Body = new MemoryStream();
            await AskAlphaFrontend.ServeAsync(context, directory, true);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Equal("no-store", context.Response.Headers.CacheControl);
            Assert.False(AskAlphaFrontend.HasEnabledResponse(context));
            context.Response.Body.Position = 0;
            Assert.Equal(source, await new StreamReader(context.Response.Body).ReadToEndAsync());
            Assert.Equal("ASK_ALPHA_FRONTEND_CONTROLS_MISSING", Assert.Single(logger.Errors));
        }
        finally { Directory.Delete(directory, true); }
    }

    private sealed class RecordingLogger : ILoggerProvider, ILogger
    {
        public List<string> Errors { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errors.Add(formatter(state, exception));
        }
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
