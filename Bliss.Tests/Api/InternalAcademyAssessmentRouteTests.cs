using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bliss.Tests.Api;

// AGM-015 T02: restricted production opens only the configured internal workspace's Academy assessment routes, and only to
// an authenticated, verified, authorized principal (issuer-bound staff; or, for review routes, an assigned reviewer).
public sealed class InternalAcademyAssessmentRouteTests
{
    private const string Issuer = "https://identity.example.test";
    private static readonly Guid Internal = Guid.Parse("6f1d2c3b-4a59-4e6f-8a7b-9c0d1e2f3a4b");
    private static readonly string B = Guid.NewGuid().ToString("D"), C = Guid.NewGuid().ToString("D"), A = Guid.NewGuid().ToString("D");
    private const string StaffSub = "5a1e0c4d-1111-4222-8333-944455566677", ReviewerSub = "7b2f1d5e-2222-4333-8444-a55566677788";

    public static TheoryData<string, string, string> Open => new()
    {
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/brand-dna", "Staff" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/brand-dna", "Staff" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/brand-dna/confirm", "Staff" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/references", "Staff" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/briefs", "Staff" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/production/briefs", "Staff" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}", "Staff" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates", "Staff" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates/{C}/image", "Staff" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates/{C}/reviews", "Review" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/review/briefs/{B}", "Review" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/review/briefs/{B}/candidates/{C}/image", "Review" },
        { "POST", $"/api/internal/factory-artwork/{A}/academy-candidate", "Staff" },
        { "GET", $"/api/internal/factory-artwork/{A}/academy-candidate/{B}", "Staff" },
    };

    [Theory]
    [MemberData(nameof(Open))]
    public void Route_shapes_open_only_for_the_configured_workspace_and_never_by_path_alone(string method, string path, string kind)
    {
        Assert.Equal(Enum.Parse<PublicAdvertiserRegistrationGate.InternalAcademyRoute>(kind),
            PublicAdvertiserRegistrationGate.InternalAcademyRouteKind(method, path, Internal));
        Assert.Equal(PublicAdvertiserRegistrationGate.InternalAcademyRoute.None, PublicAdvertiserRegistrationGate.InternalAcademyRouteKind(method, path, null));
        // The ordinary allowlist never opens them: a principal decision is always required.
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        if (path.StartsWith("/api/wedding-planner/", StringComparison.Ordinal))
            Assert.Equal(PublicAdvertiserRegistrationGate.InternalAcademyRoute.None, PublicAdvertiserRegistrationGate.InternalAcademyRouteKind(method,
                path.Replace(Internal.ToString("D"), Guid.NewGuid().ToString("D")), Internal));
    }

    [Theory]
    [InlineData("DELETE", "/api/wedding-planner/workspaces/{W}/production/briefs")]
    [InlineData("GET", "/api/wedding-planner/workspaces/{W}/production/briefs/{B}/candidates")]
    [InlineData("GET", "/api/wedding-planner/workspaces/{W}/production/briefs/{B}/candidates/{C}/reviews")]
    [InlineData("POST", "/api/wedding-planner/workspaces/{W}/production/briefs/{B}/candidates/{C}/image")]
    [InlineData("GET", "/api/wedding-planner/workspaces/{W}/brand-dna/confirm")]
    [InlineData("POST", "/api/wedding-planner/workspaces/{W}/ai/runs")]
    [InlineData("POST", "/api/wedding-planner/workspaces/{W}/handoff/candidates/{C}/decisions")]
    [InlineData("GET", "/api/wedding-planner/workspaces/{W}/measurement")]
    [InlineData("POST", "/api/wedding-planner/workspaces")]
    [InlineData("GET", "/api/wedding-planner/workspaces/{W}")]
    [InlineData("GET", "/api/wedding-planner/workspaces/{W}/production/briefs/not-a-guid")]
    [InlineData("GET", "/api/wedding-planner/workspaces/{W}/production/briefs/{B}/extra")]
    [InlineData("GET", "/api/internal/factory-artwork/{A}/academy-candidate")]
    [InlineData("POST", "/api/internal/factory-artwork/{A}/academy-candidate/{B}")]
    [InlineData("POST", "/api/internal/factory-artwork/00000000-0000-0000-0000-000000000000/academy-candidate")]
    public void Everything_else_stays_closed(string method, string template)
    {
        var path = template.Replace("{W}", Internal.ToString("D")).Replace("{B}", B).Replace("{C}", C).Replace("{A}", A);
        Assert.Equal(PublicAdvertiserRegistrationGate.InternalAcademyRoute.None, PublicAdvertiserRegistrationGate.InternalAcademyRouteKind(method, path, Internal));
    }

    // ---- Real HTTP pipeline through the restricted-mode gate (it authenticates the request itself) ----
    private static BlissAuthenticationOptions Options() => new()
    {
        Enabled = true, SupabaseEnabled = true, Authority = Issuer, RoleClaimType = "roles",
        StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
        ApprovedTestSubjects = [StaffSub], ApprovedRegistrationOperatorSubjects = [StaffSub]
    };

    private sealed class Identities(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Sub", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("sub", sub.ToString(), ClaimValueTypes.String, Request.Headers["X-Sub-Issuer"].FirstOrDefault() ?? Issuer) };
            foreach (var role in Request.Headers["X-Roles"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
                claims.Add(new Claim("roles", role, ClaimValueTypes.String, Issuer, Issuer));
            if (Request.Headers.TryGetValue("X-Advertiser", out var adv)) claims.Add(new Claim("advertiser_id", adv.ToString(), ClaimValueTypes.String, Issuer, Issuer));
            if (Request.Headers.TryGetValue("X-Creator", out var cr)) claims.Add(new Claim("bliss_creator_id", cr.ToString(), ClaimValueTypes.String, Issuer, Issuer));
            if (Request.Headers.TryGetValue("X-Review-Workspace", out var ws)) claims.Add(new Claim("bliss_review_workspace_id", ws.ToString(), ClaimValueTypes.String, Issuer, Issuer));
            var identity = new ClaimsIdentity(claims, "Fixture", "name", "roles");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Fixture")));
        }
    }

    private static async Task<(WebApplication App, HttpClient Client)> Gate(Guid? internalWorkspace, params (string Key, string Value)[] settings)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)));
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Options());
        builder.Services.AddAuthentication("Fixture").AddScheme<AuthenticationSchemeOptions, Identities>("Fixture", _ => { });
        var app = builder.Build();
        app.Use((context, next) => PublicAdvertiserRegistrationGate.InvokeAsync(context, next, false, true, true, false, false, internalWorkspace));
        app.Run(context => { context.Response.StatusCode = 200; return context.Response.WriteAsync("reached"); });
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static async Task<HttpStatusCode> Send(HttpClient client, string method, string path, params (string, string)[] headers)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        foreach (var (k, v) in headers) request.Headers.Add(k, v);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task Only_verified_staff_or_an_assigned_verified_reviewer_pass_the_restricted_gate()
    {
        var (app, client) = await Gate(Internal);
        await using var _ = app;
        var staffRoute = $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates/{C}/image";
        var brandRoute = $"/api/wedding-planner/workspaces/{Internal}/brand-dna/confirm";
        var importRoute = $"/api/internal/factory-artwork/{A}/academy-candidate";
        var reviewRoute = $"/api/wedding-planner/workspaces/{Internal}/production/review/briefs/{B}";
        var reviewPost = $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates/{C}/reviews";
        (string, string)[] staff = [("X-Sub", StaffSub), ("X-Roles", "bliss.admin")];
        (string, string)[] reviewer = [("X-Sub", ReviewerSub), ("X-Roles", "bliss.reviewer"), ("X-Review-Workspace", Internal.ToString("D"))];

        // Anonymous.
        foreach (var (m, p) in new[] { ("GET", staffRoute), ("POST", brandRoute), ("POST", importRoute), ("GET", reviewRoute), ("POST", reviewPost) })
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(client, m, p));
        // Valid staff: every opened route.
        foreach (var (m, p) in new[] { ("GET", staffRoute), ("POST", brandRoute), ("POST", importRoute), ("GET", reviewRoute), ("POST", reviewPost) })
            Assert.Equal(HttpStatusCode.OK, await Send(client, m, p, staff));
        // Valid assigned reviewer: review routes only.
        Assert.Equal(HttpStatusCode.OK, await Send(client, "GET", reviewRoute, reviewer));
        Assert.Equal(HttpStatusCode.OK, await Send(client, "POST", reviewPost, reviewer));
        foreach (var (m, p) in new[] { ("GET", staffRoute), ("POST", brandRoute), ("POST", importRoute) })
            Assert.Equal(HttpStatusCode.Forbidden, await Send(client, m, p, reviewer));
        // Reviewer assigned to another workspace.
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", reviewRoute, ("X-Sub", ReviewerSub), ("X-Roles", "bliss.reviewer"), ("X-Review-Workspace", Guid.NewGuid().ToString("D"))));
        // Advertiser, including one bound to the internal workspace's tenant and carrying a reviewer assignment.
        (string, string)[] advertiser = [("X-Sub", ReviewerSub), ("X-Roles", "bliss.advertiser"), ("X-Advertiser", Guid.NewGuid().ToString("D"))];
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", staffRoute, advertiser));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", reviewRoute, advertiser));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", reviewRoute, ("X-Sub", ReviewerSub), ("X-Roles", "bliss.reviewer"),
            ("X-Review-Workspace", Internal.ToString("D")), ("X-Advertiser", Guid.NewGuid().ToString("D"))));
        // Creator.
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", reviewRoute, ("X-Sub", ReviewerSub), ("X-Roles", "bliss.reviewer"),
            ("X-Review-Workspace", Internal.ToString("D")), ("X-Creator", Guid.NewGuid().ToString("D"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", staffRoute, ("X-Sub", StaffSub), ("X-Roles", "bliss.creator"), ("X-Creator", Guid.NewGuid().ToString("D"))));
        // Staff role without a verified principal (subject from another issuer) or not on the approved staff lists.
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", staffRoute, ("X-Sub", StaffSub), ("X-Roles", "bliss.admin"), ("X-Sub-Issuer", "https://other.example.test")));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", staffRoute, ("X-Sub", Guid.NewGuid().ToString("D")), ("X-Roles", "bliss.admin")));
        // Another workspace and unrelated routes stay closed (503) whatever the identity.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Send(client, "GET", staffRoute.Replace(Internal.ToString("D"), Guid.NewGuid().ToString("D")), staff));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Send(client, "POST", $"/api/wedding-planner/workspaces/{Internal}/ai/runs", staff));
        // Existing public registration surface is unchanged.
        Assert.Equal(HttpStatusCode.OK, await Send(client, "GET", "/"));
    }

    [Fact]
    public async Task Without_a_configured_internal_workspace_nothing_opens_even_for_staff()
    {
        var (app, client) = await Gate(null);
        await using var _ = app;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Send(client, "GET",
            $"/api/wedding-planner/workspaces/{Internal}/production/review/briefs/{B}", ("X-Sub", StaffSub), ("X-Roles", "bliss.admin")));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Send(client, "POST", $"/api/internal/factory-artwork/{A}/academy-candidate", ("X-Sub", StaffSub), ("X-Roles", "bliss.admin")));
    }

    [Fact]
    public async Task An_owner_designated_reviewer_subject_reaches_only_the_internal_review_routes_without_any_role_change()
    {
        // The designated subject keeps its sole operator role and no review-workspace claim (e.g. the Gemini MCP owner).
        const string Designated = "92c88a99-0000-4000-8000-000000000002";
        var (app, client) = await Gate(Internal, ("ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID", Internal.ToString("D")),
            ("ACADEMY_INTERNAL_ASSESSMENT_REVIEWER_SUBJECTS", Designated));
        await using var _ = app;
        (string, string)[] designated = [("X-Sub", Designated), ("X-Roles", "bliss.operator")];
        var reviewRoute = $"/api/wedding-planner/workspaces/{Internal}/production/review/briefs/{B}";
        var reviewPost = $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates/{C}/reviews";
        Assert.Equal(HttpStatusCode.OK, await Send(client, "GET", reviewRoute, designated));
        Assert.Equal(HttpStatusCode.OK, await Send(client, "POST", reviewPost, designated));
        // Nothing else: staff routes, Factory import and other workspaces stay closed to it.
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "POST", $"/api/wedding-planner/workspaces/{Internal}/brand-dna", designated));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "POST", $"/api/internal/factory-artwork/{A}/academy-candidate", designated));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Send(client, "GET", reviewRoute.Replace(Internal.ToString("D"), Guid.NewGuid().ToString("D")), designated));
        // Not designated, foreign issuer, or a tenant context: refused.
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", reviewRoute, ("X-Sub", Guid.NewGuid().ToString("D")), ("X-Roles", "bliss.operator")));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", reviewRoute, ("X-Sub", Designated), ("X-Roles", "bliss.operator"), ("X-Sub-Issuer", "https://other.example.test")));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", reviewRoute, ("X-Sub", Designated), ("X-Roles", "bliss.operator"), ("X-Advertiser", Guid.NewGuid().ToString("D"))));
    }

    [Fact]
    public async Task Without_the_designation_setting_an_operator_cannot_review()
    {
        var (app, client) = await Gate(Internal, ("ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID", Internal.ToString("D")));
        await using var _ = app;
        Assert.Equal(HttpStatusCode.Forbidden, await Send(client, "GET", $"/api/wedding-planner/workspaces/{Internal}/production/review/briefs/{B}",
            ("X-Sub", "92c88a99-0000-4000-8000-000000000002"), ("X-Roles", "bliss.operator")));
    }

    [Fact]
    public async Task The_internal_console_is_served_only_while_the_internal_workspace_is_configured()
    {
        var (app, client) = await Gate(Internal);
        await using (app)
        {
            Assert.Equal(HttpStatusCode.OK, await Send(client, "GET", "/internal-academy-assessment.html"));
            Assert.Equal(HttpStatusCode.OK, await Send(client, "GET", "/internal-academy-assessment.js"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Send(client, "POST", "/internal-academy-assessment.html"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Send(client, "GET", "/production.html"));
        }
        var (closed, closedClient) = await Gate(null);
        await using (closed)
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Send(closedClient, "GET", "/internal-academy-assessment.html"));
    }

    [Fact]
    public void The_console_calls_only_routes_the_gate_opens()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "frontend", "public", "internal-academy-assessment.js"))) dir = Path.GetDirectoryName(dir);
        var js = File.ReadAllText(Path.Combine(dir!, "frontend", "public", "internal-academy-assessment.js"));
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(js, @"`(\$\{base\(\)\}[^`]*|/api/[^`]*)`"))
        {
            var path = m.Groups[1].Value.Replace("${base()}", $"/api/wedding-planner/workspaces/{Internal}")
                .Replace("${id}", B).Replace("${history.brief.id}", B).Replace("${latest.id}", C).Replace("${candidate.id}", C).Replace("${asset}", A);
            if (path.Contains("${")) continue;
            Assert.True(PublicAdvertiserRegistrationGate.InternalAcademyRouteKind("GET", path, Internal) != PublicAdvertiserRegistrationGate.InternalAcademyRoute.None
                || PublicAdvertiserRegistrationGate.InternalAcademyRouteKind("POST", path, Internal) != PublicAdvertiserRegistrationGate.InternalAcademyRoute.None
                || path == "/api/auth/session", path);
        }
    }
}
