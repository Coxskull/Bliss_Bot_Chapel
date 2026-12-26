using System.Security.Claims;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

// UI-first Executive overview in restricted production: exact read-only paths, own default-off switch,
// authenticated issuer-bound staff only. Anonymous, customer and wrong-issuer requests stay denied; writes stay closed.
public sealed class ExecutiveOverviewStaffGateTests
{
    private const string Authority = "https://issuer.example";

    private static BlissAuthenticationOptions Options() => new()
    {
        Enabled = true, SupabaseEnabled = true, Authority = Authority,
        StaffCreativeReadinessRequested = true,
        ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
    };

    private static ClaimsPrincipal Principal(string subject = "staff", string role = "bliss.operator", string issuer = Authority) =>
        new(new ClaimsIdentity(new[] { new Claim("sub", subject),
            new Claim("roles", role, ClaimValueTypes.String, issuer, issuer) }, "test", "name", "roles"));

    private sealed class FixedAuthentication(ClaimsPrincipal? user) : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(user is null ? AuthenticateResult.NoResult()
                : AuthenticateResult.Success(new AuthenticationTicket(user, "test")));
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }

    private static async Task<(int Status, bool Continued)> Invoke(string method, string path, ClaimsPrincipal? user, bool enabled = true)
    {
        var (status, _, continued) = await InvokeWithLocation(method, path, user, enabled);
        return (status, continued);
    }

    private static async Task<(int Status, string? Location, bool Continued)> InvokeWithLocation(string method, string path, ClaimsPrincipal? user, bool enabled = true,
        bool consoleReads = false, bool consoleWrites = false)
    {
        var services = new ServiceCollection()
            .AddSingleton(Options())
            .AddSingleton<IAuthenticationService>(new FixedAuthentication(user))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        var continued = false;
        await PublicAdvertiserRegistrationGate.InvokeAsync(context, () => { continued = true; return Task.CompletedTask; },
            executiveOverviewStaffEnabled: enabled, staffConsoleReadEnabled: consoleReads, staffConsoleWriteEnabled: consoleWrites);
        return (context.Response.StatusCode, context.Response.Headers.Location.ToString(), continued);
    }

    public static TheoryData<string> ExecutivePaths => new()
    {
        "/operations", "/operations/", "/operations/index.html", "/operations/app.js", "/operations/app.css",
        "/operations/alpha-global-media-logo.webp",
        "/operations/executive.js",
        "/api/runtime/status", "/api/operations/metrics", "/api/match-reviews/queue",
        "/api/operations/routes", "/api/wedding-planner/workspaces"
    };

    [Theory]
    [MemberData(nameof(ExecutivePaths))]
    public async Task Staff_can_read_the_executive_overview(string path)
    {
        var (status, continued) = await Invoke("GET", path, Principal());
        Assert.True(continued);
        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.True((await Invoke("HEAD", path, Principal(role: "bliss.admin"))).Continued);
    }

    [Theory]
    [MemberData(nameof(ExecutivePaths))]
    public async Task Anonymous_requests_are_denied(string path)
    {
        var (status, continued) = await Invoke("GET", path, null);
        Assert.False(continued);
        Assert.Equal(PublicAdvertiserRegistrationGate.ExecutiveOverviewEntryPages.Contains(path)
            ? StatusCodes.Status302Found : StatusCodes.Status401Unauthorized, status);
    }

    [Theory]
    [InlineData("GET", "/operations")]
    [InlineData("GET", "/operations/")]
    [InlineData("HEAD", "/operations/index.html")]
    public async Task Signed_out_console_page_goes_to_the_existing_sign_in(string method, string path)
    {
        var (status, location, continued) = await InvokeWithLocation(method, path, null);
        Assert.False(continued);
        Assert.Equal(StatusCodes.Status302Found, status);
        Assert.Equal("/api/auth/login?returnUrl=%2Foperations", location);
        // Assets and data stay 401 (no redirect), and signed-in non-staff keep 403 (no sign-in loop).
        Assert.Equal(StatusCodes.Status401Unauthorized, (await InvokeWithLocation("GET", "/api/runtime/status", null)).Status);
        Assert.Equal(StatusCodes.Status401Unauthorized, (await InvokeWithLocation("GET", "/operations/app.js", null)).Status);
        var customer = await InvokeWithLocation(method, path, Principal(subject: "customer"));
        Assert.Equal(StatusCodes.Status403Forbidden, customer.Status);
        Assert.True(string.IsNullOrEmpty(customer.Location));
    }

    [Theory]
    [MemberData(nameof(ExecutivePaths))]
    public async Task Non_staff_identities_are_forbidden(string path)
    {
        foreach (var user in new[] { Principal(subject: "customer"), Principal(role: "bliss.advertiser"),
            Principal(issuer: "https://other.example") })
        {
            var (status, continued) = await Invoke("GET", path, user);
            Assert.False(continued);
            Assert.Equal(StatusCodes.Status403Forbidden, status);
        }
    }

    [Theory]
    [InlineData("GET", "/operations")]
    [InlineData("GET", "/operations/index.html")]
    public async Task Signed_in_non_staff_console_page_gets_a_readable_access_denied_page(string method, string path)
    {
        var services = new ServiceCollection().AddSingleton(Options())
            .AddSingleton<IAuthenticationService>(new FixedAuthentication(Principal(subject: "unlisted-subject-1234"))).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = method;
        context.Request.Path = path;
        var body = new MemoryStream();
        context.Response.Body = body;
        var continued = false;
        await PublicAdvertiserRegistrationGate.InvokeAsync(context, () => { continued = true; return Task.CompletedTask; },
            executiveOverviewStaffEnabled: true);
        Assert.False(continued);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.StartsWith("text/html", context.Response.ContentType);
        var html = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("Staff access required", html);
        Assert.Contains("unlisted-subject-1234", html);
        Assert.Contains("subject-not-in-approved-test-subjects", html);
        Assert.DoesNotContain("https://issuer.example", html);
        Assert.DoesNotContain("staff\"", html);
    }

    [Fact]
    public void Denial_reason_names_the_first_failed_requirement_without_configuration_values()
    {
        var auth = Options();
        Assert.Equal("staff", PublicAdvertiserRegistrationGate.StaffDenialReason(Principal(), auth));
        Assert.Equal("subject-not-in-approved-test-subjects", PublicAdvertiserRegistrationGate.StaffDenialReason(Principal(subject: "other"), auth));
        var testOnly = Options(); testOnly.ApprovedRegistrationOperatorSubjects = [];
        Assert.Equal("subject-not-in-approved-registration-operators", PublicAdvertiserRegistrationGate.StaffDenialReason(Principal(), testOnly));
        Assert.Equal("role-not-from-configured-issuer", PublicAdvertiserRegistrationGate.StaffDenialReason(Principal(issuer: "https://other.example"), auth));
        Assert.Equal("role-is-not-operator-or-admin", PublicAdvertiserRegistrationGate.StaffDenialReason(Principal(role: "bliss.viewer"), auth));
        var noRole = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff") }, "test"));
        Assert.Equal("no-staff-role", PublicAdvertiserRegistrationGate.StaffDenialReason(noRole, auth));
        var applicant = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
            new Claim(BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType, "true") }, "test"));
        Assert.Equal("customer-or-applicant-identity", PublicAdvertiserRegistrationGate.StaffDenialReason(applicant, auth));
        var customer = Options(); customer.ApprovedAdvertiserSubjects = ["staff"];
        Assert.Equal("subject-is-customer-account", PublicAdvertiserRegistrationGate.StaffDenialReason(Principal(), customer));
        var off = Options(); off.StaffCreativeReadinessRequested = false;
        Assert.Equal("staff-access-not-configured", PublicAdvertiserRegistrationGate.StaffDenialReason(Principal(), off));
        Assert.Equal("not-signed-in", PublicAdvertiserRegistrationGate.StaffDenialReason(new ClaimsPrincipal(new ClaimsIdentity()), auth));
    }

    [Theory]
    [MemberData(nameof(ExecutivePaths))]
    public async Task Default_off_switch_keeps_the_registration_only_503(string path)
    {
        var (status, continued) = await Invoke("GET", path, Principal(), enabled: false);
        Assert.False(continued);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
    }

    [Theory]
    [InlineData("POST", "/api/runtime/status")]
    [InlineData("POST", "/api/operations/routes")]
    [InlineData("POST", "/api/wedding-planner/workspaces")]
    [InlineData("PUT", "/api/operations/metrics")]
    [InlineData("DELETE", "/operations/index.html")]
    [InlineData("GET", "/api/runtime/verification")]
    [InlineData("GET", "/api/campaigns")]
    [InlineData("GET", "/api/operations/metrics/other")]
    [InlineData("GET", "/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb")]
    [InlineData("GET", "/operations/generated/x.mp4")]
    [InlineData("GET", "/operations/financial-review/index.html")]
    [InlineData("GET", "/operations/../appsettings.json")]
    [InlineData("GET", "/operations/APP.JS")]
    public async Task Writes_and_other_routes_stay_closed_even_for_staff(string method, string path)
    {
        Assert.False(PublicAdvertiserRegistrationGate.ExecutiveOverviewPath(method, path));
        var (status, continued) = await Invoke(method, path, Principal());
        Assert.False(continued);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
    }

    [Fact]
    public void Public_allowlist_is_unchanged_by_the_executive_switch()
    {
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/operations")));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/runtime/status")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/advertisers/register")));
        // The console's hero artwork is already public (PublicArtwork), with or without the switch.
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/assets/agx/globe-560.webp")));
    }

    [Theory]
    [InlineData("/api/creators")]
    [InlineData("/api/creators/f63c329c-d45d-421b-a3f5-a02b0f842ccb")]
    [InlineData("/api/bliss/matches/f63c329c-d45d-421b-a3f5-a02b0f842ccb/evaluation-runs")]
    [InlineData("/api/economics/quotes")]
    [InlineData("/api/operations/tempo/fleets")]
    [InlineData("/api/operations/mission-control/evidence")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/sessions")]
    [InlineData("/api/audit/verify")]
    public async Task Console_reads_open_for_staff_only_with_both_switches(string path)
    {
        Assert.True(PublicAdvertiserRegistrationGate.StaffConsoleReadPath("GET", path));
        Assert.True((await InvokeWithLocation("GET", path, Principal(), consoleReads: true)).Continued);
        Assert.True((await InvokeWithLocation("HEAD", path, Principal(role: "bliss.admin"), consoleReads: true)).Continued);
        Assert.Equal(StatusCodes.Status401Unauthorized, (await InvokeWithLocation("GET", path, null, consoleReads: true)).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, (await InvokeWithLocation("GET", path, Principal(subject: "customer"), consoleReads: true)).Status);
        // Read switch off, or Executive switch off: unchanged registration-only 503.
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await InvokeWithLocation("GET", path, Principal())).Status);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await InvokeWithLocation("GET", path, Principal(), enabled: false, consoleReads: true)).Status);
    }

    [Theory]
    [InlineData("POST", "/api/creators")]
    [InlineData("PUT", "/api/campaigns/f63c329c-d45d-421b-a3f5-a02b0f842ccb")]
    [InlineData("DELETE", "/api/rule-versions/f63c329c-d45d-421b-a3f5-a02b0f842ccb")]
    [InlineData("POST", "/api/operations/routes/transmission")]
    [InlineData("POST", "/api/operations/tempo")]
    [InlineData("GET", "/api/audit/export/creators/f63c329c-d45d-421b-a3f5-a02b0f842ccb")]
    [InlineData("GET", "/api/audit")]
    [InlineData("GET", "/api/internal/creative-preparation/queue")]
    [InlineData("GET", "/api/auth/session-admin")]
    [InlineData("GET", "/api/creators/../internal")]
    [InlineData("GET", "/api/Creators")]
    [InlineData("GET", "/api/creators/F63C329C-D45D-421B-A3F5-A02B0F842CCB/runs")]
    [InlineData("GET", "/api/creators/a/b/c/d/e/f/g/h/i")]
    [InlineData("GET", "/api/creatorsx")]
    public async Task Console_writes_exports_and_other_prefixes_stay_closed(string method, string path)
    {
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleReadPath(method, path));
        var (status, _, continued) = await InvokeWithLocation(method, path, Principal(), consoleReads: true);
        Assert.False(continued);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
    }

    [Theory]
    [InlineData("/api/creator-ingestions")]
    [InlineData("/api/bliss/matches")]
    [InlineData("/api/bliss/matches/f63c329c-d45d-421b-a3f5-a02b0f842ccb/evaluate-rules")]
    [InlineData("/api/match-review-decisions")]
    [InlineData("/api/economics/quotes/f63c329c-d45d-421b-a3f5-a02b0f842ccb/approvals")]
    [InlineData("/api/wedding-planner/workspaces")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/sessions")]
    [InlineData("/api/wedding-planner/sessions/f63c329c-d45d-421b-a3f5-a02b0f842ccb/messages")]
    [InlineData("/api/operations/tempo")]
    [InlineData("/api/operations/academy/production-brief")]
    [InlineData("/api/operations/blueprint/ask")]
    [InlineData("/api/operations/blueprint/adapt")]
    public async Task Console_workflows_open_for_staff_only_with_all_three_switches(string path)
    {
        Assert.True(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", path));
        Assert.True((await InvokeWithLocation("POST", path, Principal(), consoleReads: true, consoleWrites: true)).Continued);
        Assert.Equal(StatusCodes.Status401Unauthorized, (await InvokeWithLocation("POST", path, null, consoleReads: true, consoleWrites: true)).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, (await InvokeWithLocation("POST", path, Principal(subject: "customer"), consoleReads: true, consoleWrites: true)).Status);
        // Any one switch off keeps the registration-only 503.
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await InvokeWithLocation("POST", path, Principal(), consoleReads: true)).Status);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await InvokeWithLocation("POST", path, Principal(), consoleWrites: true)).Status);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await InvokeWithLocation("POST", path, Principal(), enabled: false, consoleReads: true, consoleWrites: true)).Status);
    }

    [Theory]
    [InlineData("POST", "/api/operations/routes/transmission")]
    [InlineData("POST", "/api/operations/academy/generate")]
    [InlineData("POST", "/api/operations/blueprint/ask/extra")]
    [InlineData("POST", "/api/economics/research-runs")]
    [InlineData("POST", "/api/runtime/throttle-check")]
    [InlineData("POST", "/api/internal/creative-preparation")]
    [InlineData("POST", "/api/creators")]
    [InlineData("PUT", "/api/creator-ingestions")]
    [InlineData("DELETE", "/api/bliss/matches/f63c329c-d45d-421b-a3f5-a02b0f842ccb")]
    [InlineData("POST", "/api/bliss/matches/F63C329C-D45D-421B-A3F5-A02B0F842CCB/evaluate-rules")]
    [InlineData("POST", "/api/bliss/matches/00000000-0000-0000-0000-000000000000/evaluate-rules")]
    [InlineData("POST", "/api/bliss/matches/not-a-guid/evaluate-rules")]
    [InlineData("POST", "/api/operations/tempo/extra")]
    public async Task Outreach_model_research_and_other_writes_stay_closed(string method, string path)
    {
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath(method, path));
        var (status, _, continued) = await InvokeWithLocation(method, path, Principal(), consoleReads: true, consoleWrites: true);
        Assert.False(continued);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
    }

    [Theory]
    [InlineData("GET", "/ai-workspace.html")]
    [InlineData("GET", "/ai-workspace.js")]
    [InlineData("GET", "/production.css")]
    [InlineData("GET", "/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/ai/runs/a63c329c-d45d-421b-a3f5-a02b0f842ccb/image")]
    [InlineData("POST", "/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/ai/runs")]
    [InlineData("POST", "/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/ai/runs/a63c329c-d45d-421b-a3f5-a02b0f842ccb/cancel")]
    [InlineData("POST", "/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/ai/runs/a63c329c-d45d-421b-a3f5-a02b0f842ccb/attach-candidate")]
    public async Task Controlled_ai_workspace_opens_for_staff_only_with_read_and_write_switches(string method, string path)
    {
        Assert.True(PublicAdvertiserRegistrationGate.StaffControlledAiPath(method, path));
        Assert.True((await InvokeWithLocation(method, path, Principal(), consoleReads: true, consoleWrites: true)).Continued);
        Assert.Equal(StatusCodes.Status401Unauthorized, (await InvokeWithLocation(method, path, null, consoleReads: true, consoleWrites: true)).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, (await InvokeWithLocation(method, path, Principal(subject: "customer"), consoleReads: true, consoleWrites: true)).Status);
        // Writes and the AI page itself need the write switch; the shared stylesheet and the run image are also
        // console/department reads, so read-only staff may load them.
        if (method == "POST" || path.StartsWith("/ai-workspace", StringComparison.Ordinal))
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await InvokeWithLocation(method, path, Principal(), consoleReads: true)).Status);
    }

    [Theory]
    [InlineData("PUT", "/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/ai/runs")]
    [InlineData("POST", "/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/ai/runs/a63c329c-d45d-421b-a3f5-a02b0f842ccb/image")]
    [InlineData("POST", "/api/wedding-planner/workspaces/F63C329C-D45D-421B-A3F5-A02B0F842CCB/ai/runs")]
    [InlineData("POST", "/api/internal/creative-image-reservation")]
    [InlineData("POST", "/ai-workspace.html")]
    public void Controlled_ai_other_shapes_stay_closed(string method, string path) =>
        Assert.False(PublicAdvertiserRegistrationGate.StaffControlledAiPath(method, path));

    [Theory]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/brand-dna")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/brand-dna/confirm")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/production/briefs")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/production/briefs/a63c329c-d45d-421b-a3f5-a02b0f842ccb/candidates")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/production/briefs/a63c329c-d45d-421b-a3f5-a02b0f842ccb/candidates/b63c329c-d45d-421b-a3f5-a02b0f842ccb/reviews")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/handoff/candidates/b63c329c-d45d-421b-a3f5-a02b0f842ccb/approvals")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/handoff/campaigns")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/handoff/plans")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/measurement/observations")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/measurement/proposals")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/measurement/proposals/a63c329c-d45d-421b-a3f5-a02b0f842ccb/reviews")]
    [InlineData("/api/financials/mock-review/notes")]
    public async Task Planner_and_financial_workflows_open_for_staff_with_read_and_write_switches(string path)
    {
        Assert.True(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", path));
        Assert.True((await InvokeWithLocation("POST", path, Principal(), consoleReads: true, consoleWrites: true)).Continued);
        Assert.Equal(StatusCodes.Status401Unauthorized, (await InvokeWithLocation("POST", path, null, consoleReads: true, consoleWrites: true)).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, (await InvokeWithLocation("POST", path, Principal(subject: "customer"), consoleReads: true, consoleWrites: true)).Status);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await InvokeWithLocation("POST", path, Principal(), consoleReads: true)).Status);
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("PUT", path));
    }

    [Theory]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/production/briefs/a63c329c-d45d-421b-a3f5-a02b0f842ccb/geography-evidence")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/handoff/plans/a63c329c-d45d-421b-a3f5-a02b0f842ccb/funding-preflight")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/ai/runs/extra")]
    [InlineData("/api/financials/mock-review/cases")]
    public void Unlisted_planner_and_financial_writes_stay_closed(string path) =>
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", path));

    [Theory]
    [InlineData("/commercial-desk.html")]
    [InlineData("/commercial-quotes.js")]
    [InlineData("/production.html")]
    [InlineData("/brand-intake.html")]
    [InlineData("/campaign-handoff.html")]
    [InlineData("/campaign-measurement.js")]
    [InlineData("/operations/financial-review/")]
    [InlineData("/operations/financial-review/assets/index-Ab12_cD-3.js")]
    [InlineData("/api/financials/mock-review/queue")]
    [InlineData("/api/wedding-planner/workspaces/f63c329c-d45d-421b-a3f5-a02b0f842ccb/production/briefs/a63c329c-d45d-421b-a3f5-a02b0f842ccb/candidates/b63c329c-d45d-421b-a3f5-a02b0f842ccb/image")]
    public async Task Department_pages_open_for_staff_with_the_read_switch(string path)
    {
        Assert.True((await InvokeWithLocation("GET", path, Principal(), consoleReads: true)).Continued);
        Assert.Equal(StatusCodes.Status401Unauthorized, (await InvokeWithLocation("GET", path, null, consoleReads: true)).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, (await InvokeWithLocation("GET", path, Principal(subject: "customer"), consoleReads: true)).Status);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await InvokeWithLocation("GET", path, Principal())).Status);
    }

    [Theory]
    [InlineData("POST", "/commercial-desk.html")]
    [InlineData("GET", "/operations/financial-review/assets/../../appsettings.json")]
    [InlineData("GET", "/operations/financial-review/assets/x.map")]
    [InlineData("GET", "/commercial-desk-private.html")]
    public void Department_page_other_shapes_stay_closed(string method, string path) =>
        Assert.False(PublicAdvertiserRegistrationGate.StaffDepartmentPagePath(method, path));

    [Fact]
    public void Apex_department_redirects_point_only_at_the_application_origin()
    {
        var root = Directory.GetCurrentDirectory();
        while (!File.Exists(Path.Combine(root, "vercel.json"))) root = Path.GetDirectoryName(root)!;
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "vercel.json")));
        var redirects = doc.RootElement.GetProperty("redirects").EnumerateArray().ToArray();
        Assert.True(redirects.Length >= 10);
        foreach (var r in redirects)
        {
            var destination = r.GetProperty("destination").GetString()!;
            Assert.True(destination.StartsWith("https://app.alphacreativecontent.com/", StringComparison.Ordinal)
                || System.Text.RegularExpressions.Regex.IsMatch(destination, "^/#[a-z-]+$"), destination);
            Assert.False(r.GetProperty("permanent").GetBoolean());
            Assert.Matches("^/[a-z-]+$", r.GetProperty("source").GetString()!);
        }
    }
}
