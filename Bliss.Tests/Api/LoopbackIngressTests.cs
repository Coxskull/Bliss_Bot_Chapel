using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Bliss.Tests.Api;

public sealed class LoopbackIngressTests
{
    private static BlissRuntimeOptions Policy(int publicPort = 18080, int backendPort = 18081) => new() {
        LoopbackIngress = new() { Enabled = true, PublicOrigin = "https://bliss.example.test/",
            PublicPort = publicPort, BackendPort = backendPort } };
    private static IConfiguration Deployment(int publicPort = 18080, string? platformDomain = "bliss.example.test",
        string? railwayServiceId = null) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["RAILWAY_PUBLIC_DOMAIN"] = platformDomain,
            ["RAILWAY_SERVICE_ID"] = railwayServiceId, ["PORT"] = publicPort.ToString() }).Build();
    private const string RailwayOrigin = "https://bliss-bot-production-5eb8.up.railway.app";
    private const string FixtureServiceId = "00000000-0000-4000-8000-000000000001";

    [Theory]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("app.localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("::1")]
    [InlineData("app.example.test:443")]
    [InlineData("app.example.test:8443")]
    [InlineData("APP.EXAMPLE.TEST")]
    [InlineData("app.example.test.")]
    [InlineData("*.example.test")]
    [InlineData("app_other.example.test")]
    [InlineData("-app.example.test")]
    [InlineData("foreign.up.railway.app")]
    [InlineData("http://app.example.test")]
    [InlineData("https://*.example.test")]
    [InlineData("https://localhost")]
    [InlineData("https://192.0.2.1")]
    [InlineData("https://app.example.test:8443")]
    [InlineData("https://user:fixture@app.example.test")]
    [InlineData("https://app.example.test/path")]
    [InlineData("https://app.example.test/?query=fixture")]
    [InlineData("https://app.example.test/#fragment")]
    public void Invalid_additional_host_refuses_startup(string host)
    {
        var runtime = Policy();
        runtime.LoopbackIngress.AdditionalPublicHosts = [host];
        Assert.Throws<InvalidOperationException>(() => LoopbackIngress.IsConfigured(runtime, Deployment()));
    }

    [Fact]
    public void Custom_host_is_explicit_and_cannot_replace_the_Railway_service_origin()
    {
        var runtime = Policy();
        runtime.LoopbackIngress.PublicOrigin = RailwayOrigin;
        var config = new ConfigurationBuilder()
            .AddConfiguration(Deployment(platformDomain: "app.alphacreativecontent.com", railwayServiceId: FixtureServiceId))
            .AddInMemoryCollection(new Dictionary<string, string?> {
                ["Runtime:LoopbackIngress:AdditionalPublicHosts:0"] = "app.alphacreativecontent.com"
            }).Build();
        config.GetSection("Runtime:LoopbackIngress").Bind(runtime.LoopbackIngress);
        Assert.True(LoopbackIngress.IsConfigured(runtime, config));
        runtime.LoopbackIngress.PublicOrigin = "https://app.alphacreativecontent.com";
        runtime.LoopbackIngress.AdditionalPublicHosts = [];
        var refused = Assert.Throws<InvalidOperationException>(() => LoopbackIngress.IsConfigured(runtime, config));
        Assert.Contains("*.up.railway.app domain", refused.Message);
        Assert.DoesNotContain("alphacreativecontent", refused.Message);
    }

    // Railway sets RAILWAY_PUBLIC_DOMAIN to an attached custom domain. That platform
    // change alone previously refused every new container (2026-12-10 outage).
    [Theory]
    [InlineData("app.alphacreativecontent.com", true, "APPROVED")]
    [InlineData("app.alphacreativecontent.com", false, "NOT_APPROVED")]
    [InlineData("bliss-bot-production-5eb8.up.railway.app", false, "APPROVED")]
    [InlineData("bliss-bot-production-5eb8.up.railway.app", true, "APPROVED")]
    [InlineData("unrelated.example.test", true, "NOT_APPROVED")]
    [InlineData(null, true, "ABSENT")]
    [InlineData("", false, "ABSENT")]
    public void Mutable_platform_domain_never_decides_startup(string? platformDomain, bool alias, string marker)
    {
        var runtime = Policy();
        runtime.LoopbackIngress.PublicOrigin = RailwayOrigin;
        if (alias) runtime.LoopbackIngress.AdditionalPublicHosts = ["app.alphacreativecontent.com"];
        var config = Deployment(platformDomain: platformDomain, railwayServiceId: FixtureServiceId);
        Assert.True(LoopbackIngress.IsConfigured(runtime, config));
        Assert.Equal($"LOOPBACK_INGRESS_PLATFORM_DOMAIN {marker}", LoopbackIngress.PlatformDomainMarker(runtime, config));
    }

    [Theory]
    [InlineData("https://app.alphacreativecontent.com")]
    [InlineData("https://bliss.example.test")]
    public void On_Railway_a_non_service_origin_refuses_startup_even_if_the_platform_domain_matches(string origin)
    {
        var runtime = Policy();
        runtime.LoopbackIngress.PublicOrigin = origin;
        var host = new Uri(origin).Host;
        Assert.Throws<InvalidOperationException>(() => LoopbackIngress.IsConfigured(runtime,
            Deployment(platformDomain: host, railwayServiceId: FixtureServiceId)));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("deployment-duplicate")]
    [InlineData("too-many")]
    [InlineData("null")]
    public void Ambiguous_or_unbounded_alias_lists_refuse_startup(string problem)
    {
        var runtime = Policy();
        runtime.LoopbackIngress.AdditionalPublicHosts = problem switch {
            "duplicate" => ["app.example.test", "app.example.test"],
            "deployment-duplicate" => ["bliss.example.test"],
            "too-many" => ["one.example.test", "two.example.test", "three.example.test", "four.example.test"],
            _ => null!
        };
        Assert.Throws<InvalidOperationException>(() => LoopbackIngress.IsConfigured(runtime, Deployment()));
    }

    [Fact]
    public void Only_actual_local_proxy_is_trusted_and_no_network_is_trusted()
    {
        var options = new ForwardedHeadersOptions();
        TrustedForwarding.Configure(options, Policy(), Deployment());
        Assert.Equal(IPAddress.Loopback, Assert.Single(options.KnownProxies));
        Assert.Empty(options.KnownNetworks);
        Assert.Equal(1, options.ForwardLimit);
        Assert.True(options.RequireHeaderSymmetry);
    }

    [Theory]
    [InlineData("http-origin")]
    [InlineData("ip-origin")]
    [InlineData("localhost-origin")]
    [InlineData("origin-port")]
    [InlineData("origin-credentials")]
    [InlineData("origin-path")]
    [InlineData("same-ports")]
    [InlineData("privileged-port")]
    [InlineData("mismatched-port")]
    [InlineData("mixed-policy")]
    [InlineData("wrong-header")]
    public void Unsafe_or_ambiguous_listener_configuration_refuses_startup(string problem)
    {
        var runtime = Policy();
        switch (problem)
        {
            case "http-origin": runtime.LoopbackIngress.PublicOrigin = "http://bliss.example.test"; break;
            case "ip-origin": runtime.LoopbackIngress.PublicOrigin = "https://192.0.2.1"; break;
            case "localhost-origin": runtime.LoopbackIngress.PublicOrigin = "https://app.localhost"; break;
            case "origin-port": runtime.LoopbackIngress.PublicOrigin = "https://bliss.example.test:8443"; break;
            case "origin-credentials": runtime.LoopbackIngress.PublicOrigin = "https://user:synthetic@bliss.example.test"; break;
            case "origin-path": runtime.LoopbackIngress.PublicOrigin = "https://bliss.example.test/path"; break;
            case "same-ports": runtime.LoopbackIngress.BackendPort = runtime.LoopbackIngress.PublicPort; break;
            case "privileged-port": runtime.LoopbackIngress.BackendPort = 80; break;
            case "mismatched-port": runtime.LoopbackIngress.PublicPort = 19090; break;
            case "mixed-policy": runtime.KnownProxies = ["192.0.2.5"]; break;
            case "wrong-header": runtime.ForwardedForHeaderName = "X-Real-IP"; break;
        }
        Assert.Throws<InvalidOperationException>(() => LoopbackIngress.IsConfigured(runtime, Deployment()));
    }

    [Fact]
    public void Retired_environment_wide_trust_is_rejected_even_if_local_profile_is_disabled()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["Runtime:RailwayIngress:Enabled"] = "true" }).Build();
        Assert.Throws<InvalidOperationException>(() => LoopbackIngress.IsConfigured(new(), config));
    }

    [Theory]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true")]
    [InlineData("Kestrel:Endpoints:Unexpected:Url", "http://0.0.0.0:18081")]
    public void Alternate_listener_or_global_forwarding_configuration_is_rejected(string key, string value)
    {
        var config = new ConfigurationBuilder().AddConfiguration(Deployment())
            .AddInMemoryCollection(new Dictionary<string,string?> { [key] = value }).Build();
        Assert.Throws<InvalidOperationException>(() => LoopbackIngress.IsConfigured(Policy(), config));
    }

    [Fact]
    public void Local_ingress_does_not_satisfy_authentication_database_or_backup_requirements()
    {
        var report = ProductionPostureEvaluator.Evaluate(new() { LoopbackIngressConfigured = true });
        Assert.False(report.Document.ProductionGatesApplied);
        Assert.False(report.Document.KnownProxiesConfigured);
        Assert.True(report.Document.LoopbackIngressConfigured);
        Assert.Contains(report.Failures, x => x.Contains("OIDC authentication must be enabled"));
        Assert.Contains(report.Failures, x => x.Contains("ConnectionStrings:DefaultConnection"));
        Assert.Contains(report.Failures, x => x.Contains("Runtime:Backup:Provider"));
    }

    [Theory]
    [InlineData("100.64.0.5")]
    [InlineData("192.0.2.12")]
    [InlineData("fd12::1234")]
    public async Task Nonloopback_network_peers_cannot_supply_trusted_forwarding_headers(string peer)
    {
        var options = new ForwardedHeadersOptions();
        TrustedForwarding.Configure(options, Policy(), Deployment());
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Scheme = "http";
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.99";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        await new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance,
            Options.Create(options)).Invoke(context);
        Assert.Equal(IPAddress.Parse(peer), context.Connection.RemoteIpAddress);
        Assert.Equal("http", context.Request.Scheme);
    }

    [Theory]
    [InlineData("bliss.example.test", false)]
    [InlineData("app.alphacreativecontent.com", true)]
    [InlineData("APP.ALPHACREATIVECONTENT.COM:443", true)]
    public async Task Real_proxy_discards_spoofs_preserves_body_and_rejects_unauthorized_access(string host, bool custom)
    {
        var (publicPort, backendPort) = FreePorts();
        // With the alias, reproduce production: Railway reports the custom domain.
        var runtime = Policy(publicPort, backendPort);
        var config = Deployment(publicPort, custom ? "app.alphacreativecontent.com" : "bliss.example.test");
        if (custom) runtime.LoopbackIngress.AdditionalPublicHosts = ["app.alphacreativecontent.com"];
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => LoopbackIngress.ConfigureBackend(o, runtime.LoopbackIngress));
        builder.Services.Configure<ForwardedHeadersOptions>(o => TrustedForwarding.Configure(o, runtime, config));
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o => {
            o.Cookie.Name = "__Host-Bliss-Session";
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; }; })
            .AddOpenIdConnect(o => {
                o.ClientId = "local-fixture";
                o.ResponseType = "code";
                o.Configuration = new OpenIdConnectConfiguration {
                    Issuer = "https://identity.example.test",
                    AuthorizationEndpoint = "https://identity.example.test/authorize",
                    TokenEndpoint = "https://identity.example.test/token"
                };
            });
        builder.Services.AddAuthorization();
        await using var backend = builder.Build();
        backend.UseForwardedHeaders();
        var frontend = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../frontend/public"));
        backend.Use((context, next) => CreatorRegistrationPreviewIsolation.InvokeAsync(context, next));
        backend.Use((context, next) => context.Request.Path == "/inspect" || context.Request.Path == "/protected"
            ? next() : PublicAdvertiserRegistrationGate.InvokeAsync(context, next,
                creatorRegistrationEnabled: true, staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        backend.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(frontend) });
        backend.UseAuthentication(); backend.UseAuthorization();
        backend.MapPost("/inspect", async (HttpRequest request) => {
            var c = request.HttpContext;
            return Results.Json(new {
            scheme = c.Request.Scheme, host = c.Request.Host.Value,
            peer = c.Connection.RemoteIpAddress?.ToString(),
            forwardedHost = c.Request.Headers["X-Forwarded-Host"].ToString(),
            realIp = c.Request.Headers["X-Real-IP"].ToString(),
            originalHost = c.Request.Headers["X-Original-Host"].ToString(),
            csrf = c.Request.Headers["X-CSRF-TOKEN"].ToString(),
            body = await new StreamReader(c.Request.Body).ReadToEndAsync() });
        }).AllowAnonymous();
        backend.MapGet("/protected", () => Results.Ok()).RequireAuthorization();
        foreach (var feed in new[] { "/api/internal/operations/inspection", "/api/internal/commercial-orders/readback" })
            backend.MapGet(feed, (HttpRequest request) => Results.Json(new { host = request.Host.Value }))
                .RequireAuthorization();
        backend.MapMethods("/health/live", ["GET", "HEAD"], () => Results.Ok()).AllowAnonymous();
        backend.MapGet("/", () => Results.File(Path.Combine(frontend, "index.html"), "text/html")).AllowAnonymous();
        backend.MapGet("/api/auth/login", () => Results.Challenge(
            new AuthenticationProperties { RedirectUri = "/advertiser-dashboard.html" },
            [OpenIdConnectDefaults.AuthenticationScheme])).AllowAnonymous();
        foreach (var path in new[] { "/api/advertisers/me", "/api/creators/registration", "/api/internal/creative-readiness" })
            backend.MapGet(path, () => Results.Ok()).RequireAuthorization();
        await backend.StartAsync();
        await using var proxy = LoopbackIngress.BuildProxy(runtime, config);
        await proxy.StartAsync();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{publicPort}"), Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/inspect") { Content = new StringContent("synthetic body") };
            request.Headers.Host = host;
            foreach (var name in new[] { "X-Forwarded-For", "X-Real-IP", "X-Original-For" })
                request.Headers.TryAddWithoutValidation(name, "198.51.100.99");
            foreach (var name in new[] { "X-Forwarded-Host", "X-Original-Host" })
                request.Headers.TryAddWithoutValidation(name, "attacker.example.test");
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "http");
            request.Headers.TryAddWithoutValidation("Forwarded", "for=198.51.100.99;host=attacker.example.test;proto=http");
            request.Headers.Add("X-CSRF-TOKEN", "synthetic-csrf");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("https", json.GetProperty("scheme").GetString());
            var expectedHost = custom ? "app.alphacreativecontent.com" : "bliss.example.test";
            Assert.Equal(expectedHost, json.GetProperty("host").GetString());
            Assert.DoesNotContain("198.51.100.99", json.GetRawText());
            Assert.DoesNotContain("attacker.example.test", json.GetRawText());
            Assert.Equal("", json.GetProperty("forwardedHost").GetString());
            Assert.Equal("", json.GetProperty("realIp").GetString());
            Assert.Equal("synthetic body", json.GetProperty("body").GetString());
            Assert.Equal("synthetic-csrf", json.GetProperty("csrf").GetString());
            using var denied = new HttpRequestMessage(HttpMethod.Get, "/protected");
            denied.Headers.Host = host;
            denied.Headers.Add("X-Forwarded-User", "admin");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(denied)).StatusCode);
            using var wrongHost = new HttpRequestMessage(HttpMethod.Get, "/protected"); wrongHost.Headers.Host = "attacker.example.test";
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(wrongHost)).StatusCode);
            foreach (var rejectedHost in new[] { "app.alphacreativecontent.com.attacker.test", "alphacreativecontent.com",
                "app.alphacreativecontent.com:8443", "app.alphacreativecontent.com.", "attacker.example.test" })
            {
                using var rejected = new HttpRequestMessage(HttpMethod.Get, "/index.html");
                rejected.Headers.Host = rejectedHost;
                rejected.Headers.TryAddWithoutValidation("X-Forwarded-Host", expectedHost);
                using var result = await client.SendAsync(rejected);
                Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
                Assert.Equal("", await result.Content.ReadAsStringAsync());
            }
            // The canonical deployment origin keeps serving feeds and callers with the
            // Railway Host even while the platform reports the custom domain.
            using var canonical = new HttpRequestMessage(HttpMethod.Post, "/inspect") { Content = new StringContent("canonical") };
            canonical.Headers.Host = "bliss.example.test";
            canonical.Headers.TryAddWithoutValidation("X-Forwarded-Host", "app.alphacreativecontent.com");
            using var canonicalResponse = await client.SendAsync(canonical);
            Assert.Equal(HttpStatusCode.OK, canonicalResponse.StatusCode);
            Assert.Equal("bliss.example.test",
                (await canonicalResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("host").GetString());
            foreach (var feed in new[] { "/api/internal/operations/inspection", "/api/internal/commercial-orders/readback" })
                foreach (var feedHost in new[] { "bliss.example.test", host })
                {
                    using var feedRequest = new HttpRequestMessage(HttpMethod.Get, feed);
                    feedRequest.Headers.Host = feedHost;
                    Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(feedRequest)).StatusCode);
                }
            if (!custom)
            {
                using var unconfigured = new HttpRequestMessage(HttpMethod.Get, "/index.html");
                unconfigured.Headers.Host = "app.alphacreativecontent.com";
                Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(unconfigured)).StatusCode);
            }
            foreach (var path in new[] { "/", "/index.html", "/advertiser-login.html", "/creator-login.html", "/login.html",
                "/oauth-consent.html", "/advertiser-dashboard.html", "/creator-dashboard.html" })
            {
                using var page = new HttpRequestMessage(HttpMethod.Get, path);
                page.Headers.Host = host;
                using var result = await client.SendAsync(page);
                Assert.Equal(HttpStatusCode.OK, result.StatusCode);
                Assert.Equal("text/html", result.Content.Headers.ContentType?.MediaType);
                Assert.Contains("<html", await result.Content.ReadAsStringAsync());
            }
            foreach (var path in new[] { "/api/advertisers/me", "/api/creators/registration", "/api/internal/creative-readiness" })
            {
                using var anonymous = new HttpRequestMessage(HttpMethod.Get, path);
                anonymous.Headers.Host = host;
                anonymous.Headers.TryAddWithoutValidation("X-Forwarded-User", "bliss.admin");
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(anonymous)).StatusCode);
            }
            foreach (var path in new[] { "/operations/", "/api/wedding-planner/workspaces", "/production.html" })
            {
                using var locked = new HttpRequestMessage(HttpMethod.Get, path);
                locked.Headers.Host = host;
                Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(locked)).StatusCode);
            }
            using var login = new HttpRequestMessage(HttpMethod.Get, "/api/auth/login");
            login.Headers.Host = host;
            login.Headers.TryAddWithoutValidation("X-Forwarded-Host", "attacker.example.test");
            using var challenge = await client.SendAsync(login);
            Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
            Assert.Equal($"https://{expectedHost}/signin-oidc", query["redirect_uri"].ToString());
            Assert.Equal("S256", query["code_challenge_method"].ToString());
            foreach (var cookie in challenge.Headers.GetValues("Set-Cookie"))
            {
                Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            using var headProbe = new HttpRequestMessage(HttpMethod.Head, "/health/live");
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(headProbe)).StatusCode);
            using var postProbe = new HttpRequestMessage(HttpMethod.Post, "/health/live");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(postProbe)).StatusCode);
            // The authenticated backend must not be reachable through a container's network address.
            var address = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
            Assert.NotNull(address);
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://{address}:{backendPort}/protected"));
        }
        finally { await proxy.StopAsync(); await backend.StopAsync(); }
    }

    [Fact]
    public async Task Proxy_preserves_certificate_encrypted_persistent_keys_across_fresh_app_instances()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bliss-proxy-key-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // Entirely local, disposable test material; no real keys or credentials.
            const string fixturePassword = "local-disposable-certificate-fixture";
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=Bliss-Local-Proxy-Fixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            var certificatePath = Path.Combine(directory, "fixture.pfx");
            File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Pfx, fixturePassword));

            var (publicPort, backendPort) = FreePorts();
            var runtime = Policy(publicPort, backendPort);
            runtime.DataProtectionKeysPath = Path.Combine(directory, "keys");
            runtime.DataProtectionCertificatePath = certificatePath;
            runtime.DataProtectionCertificatePassword = fixturePassword;
            var config = Deployment(publicPort);
            string protectedFixture;
            await using (var firstProxy = LoopbackIngress.BuildProxy(runtime, config))
            {
                protectedFixture = firstProxy.Services.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("stable-proxy-fixture").Protect("opaque-fixture-data");
            }

            var keyFiles = Directory.GetFiles(runtime.DataProtectionKeysPath, "*.xml");
            Assert.NotEmpty(keyFiles);
            foreach (var file in keyFiles)
            {
                var xml = File.ReadAllText(file);
                Assert.Contains("encryptedSecret", xml, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("opaque-fixture-data", xml);
            }

            // Recreating the public proxy MUST NOT make previously minted
            // protected data unreadable after a Railway container restart.
            await using (var secondProxy = LoopbackIngress.BuildProxy(runtime, config))
            {
                var restored = secondProxy.Services.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("stable-proxy-fixture").Unprotect(protectedFixture);
                Assert.Equal("opaque-fixture-data", restored);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static (int, int) FreePorts()
    {
        var one = new TcpListener(IPAddress.Loopback, 0); var two = new TcpListener(IPAddress.Loopback, 0);
        one.Start(); two.Start();
        try { return (((IPEndPoint)one.LocalEndpoint).Port, ((IPEndPoint)two.LocalEndpoint).Port); }
        finally { one.Stop(); two.Stop(); }
    }
}
