using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Bliss.Api.Operations;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bliss.Tests.Api;

// Regression for the hosted P0 (AGM-MCP-OWNER-UX-004): POST /oauth/authorize/approve threw because
// [ValidateAntiForgeryToken] needs MVC view-feature services that AddControllers() does not register.
// This runs the real Program pipeline (routing, authentication, antiforgery, controllers) end to end.
public sealed class GeminiMcpConsentPipelineTests : IClassFixture<GeminiMcpConsentFactory>
{
    private const string Relay = "https://oauth-redirect.googleusercontent.com/r/user_bound_custom-mcp-fixture";
    private const string Verifier = "fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";
    private readonly GeminiMcpConsentFactory factory;

    public GeminiMcpConsentPipelineTests(GeminiMcpConsentFactory factory) => this.factory = factory;

    private HttpClient Client(string? subject = GeminiMcpConsentFactory.Owner)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = true, AllowAutoRedirect = false
        });
        if (subject is not null) client.DefaultRequestHeaders.Add(ConsentTestAuthenticationHandler.SubjectHeader, subject);
        return client;
    }

    private static async Task<(string Ticket, string CsrfField, string CsrfToken)> ConsentPage(HttpClient client)
    {
        using var register = await client.PostAsync("/oauth/register",
            JsonContent.Create(new { redirect_uris = new[] { Relay } }));
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
        var clientId = (await register.Content.ReadFromJsonAsync<Dictionary<string, object>>())!["client_id"].ToString()!;
        var query = "response_type=code&client_id=" + Uri.EscapeDataString(clientId)
            + "&redirect_uri=" + Uri.EscapeDataString(Relay)
            + "&code_challenge=" + GeminiMcpAuthority.ChallengeOf(Verifier) + "&code_challenge_method=S256"
            + "&state=fixture-state&resource=" + Uri.EscapeDataString(GeminiMcpConsentFactory.Origin + "/mcp");
        using var page = await client.GetAsync("/oauth/authorize?" + query);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        var inputs = Regex.Matches(html, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">")
            .ToDictionary(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value), m => System.Net.WebUtility.HtmlDecode(m.Groups[2].Value));
        var csrf = inputs.Single(i => i.Key != "ticket");
        return (inputs["ticket"], csrf.Key, csrf.Value);
    }

    [Fact]
    public async Task Owner_consent_post_with_valid_csrf_redirects_to_the_relay_with_a_code()
    {
        using var client = Client();
        var (ticket, field, token) = await ConsentPage(client);
        using var approve = await client.PostAsync("/oauth/authorize/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["ticket"] = ticket, [field] = token }));
        // 200 page that navigates by meta refresh (not a 302 subject to the consent page's form-action).
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Null(approve.Headers.Location);
        Assert.Equal("no-store", approve.Headers.CacheControl?.ToString());
        Assert.Equal("no-referrer", approve.Headers.GetValues("Referrer-Policy").Single());
        var body = await approve.Content.ReadAsStringAsync();
        var refresh = Regex.Match(body, "<meta http-equiv=\"refresh\" content=\"0;url=([^\"]+)\">");
        Assert.True(refresh.Success);
        var location = System.Net.WebUtility.HtmlDecode(refresh.Groups[1].Value);
        Assert.StartsWith(Relay + "?code=", location, StringComparison.Ordinal);
        Assert.Contains("&state=fixture-state", location, StringComparison.Ordinal);
        Assert.Contains("&iss=" + Uri.EscapeDataString(GeminiMcpConsentFactory.Origin), location, StringComparison.Ordinal);
        Assert.Contains("href=\"" + refresh.Groups[1].Value + "\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Consent_post_without_or_with_invalid_csrf_is_rejected_without_a_code()
    {
        using var client = Client();
        var (ticket, field, token) = await ConsentPage(client);
        foreach (var form in new[]
                 {
                     new Dictionary<string, string> { ["ticket"] = ticket },
                     new Dictionary<string, string> { ["ticket"] = ticket, [field] = token + "x" },
                     new Dictionary<string, string> { ["ticket"] = ticket, [field] = "" }
                 })
        {
            using var approve = await client.PostAsync("/oauth/authorize/approve", new FormUrlEncodedContent(form));
            Assert.Equal(HttpStatusCode.BadRequest, approve.StatusCode);
            Assert.Null(approve.Headers.Location);
            Assert.DoesNotContain("code=", await approve.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // A token issued to the owner's browser is not valid from another browser (no CSRF cookie).
        using var other = Client();
        using var crossSite = await other.PostAsync("/oauth/authorize/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["ticket"] = ticket, [field] = token }));
        Assert.Equal(HttpStatusCode.BadRequest, crossSite.StatusCode);
        Assert.Null(crossSite.Headers.Location);
    }

    [Fact]
    public async Task Another_signed_in_subject_with_its_own_valid_csrf_is_refused_as_not_owner()
    {
        using var owner = Client();
        var (ticket, field, _) = await ConsentPage(owner);
        using var intruder = Client(GeminiMcpConsentFactory.Other);
        using var session = await intruder.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        var csrf = (await session.Content.ReadFromJsonAsync<Dictionary<string, object?>>())!["csrfToken"]?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(csrf)); // the intruder holds a genuinely valid CSRF pair for itself

        // Configured form field.
        using var viaForm = await intruder.PostAsync("/oauth/authorize/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["ticket"] = ticket, [field] = csrf! }));
        Assert.Equal(HttpStatusCode.Forbidden, viaForm.StatusCode); // CSRF passed; owner check refused
        Assert.Null(viaForm.Headers.Location);
        Assert.DoesNotContain("code=", await viaForm.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Configured header (X-CSRF-TOKEN).
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/authorize/approve")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["ticket"] = ticket })
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        using var viaHeader = await intruder.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, viaHeader.StatusCode);
        Assert.Null(viaHeader.Headers.Location);
    }

    [Fact]
    public async Task Owner_csrf_cookie_and_token_replayed_under_a_switched_principal_is_rejected()
    {
        // Same browser (owner's CSRF cookie and form token), but the session now belongs to another subject:
        // the antiforgery pair is bound to the owner's identity, so validation fails before any owner check.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = true, AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Add(ConsentTestAuthenticationHandler.SubjectHeader, GeminiMcpConsentFactory.Owner);
        var (ticket, field, token) = await ConsentPage(client);
        client.DefaultRequestHeaders.Remove(ConsentTestAuthenticationHandler.SubjectHeader);
        client.DefaultRequestHeaders.Add(ConsentTestAuthenticationHandler.SubjectHeader, GeminiMcpConsentFactory.Other);
        using var approve = await client.PostAsync("/oauth/authorize/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["ticket"] = ticket, [field] = token }));
        Assert.Equal(HttpStatusCode.BadRequest, approve.StatusCode);
        Assert.Null(approve.Headers.Location);
        Assert.DoesNotContain("code=", await approve.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        client.Dispose();
    }
}

public sealed class GeminiMcpConsentFactory : WebApplicationFactory<Program>
{
    public const string Owner = "11111111-1111-4111-8111-111111111111";
    public const string Other = "22222222-2222-4222-8222-222222222222";
    public const string Issuer = "https://issuer.example.test/auth/v1";
    public const string Origin = "https://bliss.example.test";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Authentication:Enabled", "true");
        builder.UseSetting("Authentication:SupabaseEnabled", "true");
        builder.UseSetting("Authentication:StaffCreativeReadinessRequested", "true");
        builder.UseSetting("Authentication:Authority", Issuer);
        builder.UseSetting("Authentication:ClientId", "bliss-tests");
        builder.UseSetting("Authentication:ApprovedTestSubjects:0", Owner);
        builder.UseSetting("Authentication:ApprovedTestSubjects:1", Other);
        builder.UseSetting("Runtime:AuthenticationRateLimitPermitLimit", "1000");
        builder.UseSetting("Runtime:GeminiMcp:Enabled", "true");
        builder.UseSetting("Runtime:GeminiMcp:PublicOrigin", Origin);
        builder.UseSetting("Runtime:GeminiMcp:OwnerSubject", Owner);
        builder.ConfigureServices(services =>
        {
            foreach (var descriptor in services.Where(d =>
                         d.ServiceType == typeof(DbContextOptions<BlissDbContext>)
                         || d.ServiceType == typeof(Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<BlissDbContext>)
                         || d.ServiceType == typeof(BlissDbContext)).ToList())
                services.Remove(descriptor);
            services.AddDbContext<BlissDbContext>(options => options.UseInMemoryDatabase($"mcp-consent-{Guid.NewGuid()}"));
            services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = ConsentTestAuthenticationHandler.SchemeName;
                    options.DefaultChallengeScheme = ConsentTestAuthenticationHandler.SchemeName;
                    options.DefaultForbidScheme = ConsentTestAuthenticationHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, ConsentTestAuthenticationHandler>(
                    ConsentTestAuthenticationHandler.SchemeName, _ => { });
        });
    }
}

// Test-only: simulates an issuer-verified Supabase operator session (issuer-bound role claim).
public sealed class ConsentTestAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpConsentTest";
    public const string SubjectHeader = "X-Test-Subject";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(SubjectHeader, out var subject))
            return Task.FromResult(AuthenticateResult.NoResult());
        var auth = Context.RequestServices.GetRequiredService<Bliss.Api.Security.BlissAuthenticationOptions>();
        var claims = new List<Claim>
        {
            new("sub", subject.ToString()),
            new("email_verified", "true"),
            new(auth.RoleClaimType, auth.OperatorRole, ClaimValueTypes.String, auth.Authority, auth.Authority)
        };
        var identity = new ClaimsIdentity(claims, SchemeName, auth.NameClaimType, auth.RoleClaimType);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
