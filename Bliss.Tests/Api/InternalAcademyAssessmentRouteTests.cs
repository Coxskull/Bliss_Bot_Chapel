using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-015 T02: restricted production opens only the configured internal workspace's Academy assessment routes.
public sealed class InternalAcademyAssessmentRouteTests
{
    private static readonly Guid Internal = Guid.Parse("6f1d2c3b-4a59-4e6f-8a7b-9c0d1e2f3a4b");
    private static readonly string B = Guid.NewGuid().ToString("D"), C = Guid.NewGuid().ToString("D"), A = Guid.NewGuid().ToString("D");
    private static bool Allowed(string method, string path, Guid? workspace, bool readiness = true, bool preparation = true) =>
        PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), staffCreativeReadinessEnabled: readiness,
            staffCreativePreparationEnabled: preparation, internalAssessmentWorkspace: workspace);

    public static TheoryData<string, string> Open => new()
    {
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/brand-dna" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/brand-dna" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/brand-dna/confirm" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/references" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/briefs" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/production/briefs" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates/{C}/image" },
        { "POST", $"/api/wedding-planner/workspaces/{Internal}/production/briefs/{B}/candidates/{C}/reviews" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/review/briefs/{B}" },
        { "GET", $"/api/wedding-planner/workspaces/{Internal}/production/review/briefs/{B}/candidates/{C}/image" },
        { "POST", $"/api/internal/factory-artwork/{A}/academy-candidate" },
        { "GET", $"/api/internal/factory-artwork/{A}/academy-candidate/{B}" },
    };

    [Theory]
    [MemberData(nameof(Open))]
    public void Internal_workspace_assessment_routes_open_only_with_both_staff_switches_and_the_configured_workspace(string method, string path)
    {
        Assert.True(Allowed(method, path, Internal));
        Assert.False(Allowed(method, path, null));                       // unset: nothing opens
        Assert.False(Allowed(method, path, Internal, readiness: false));
        Assert.False(Allowed(method, path, Internal, preparation: false));
        // Any other workspace stays closed (the Factory import routes carry no workspace in the path; the controller binds it).
        if (path.StartsWith("/api/wedding-planner/", StringComparison.Ordinal))
        {
            Assert.False(Allowed(method, path.Replace(Internal.ToString("D"), Guid.NewGuid().ToString("D")), Internal));
        }
    }

    [Theory]
    [InlineData("DELETE", "/api/wedding-planner/workspaces/{W}/production/briefs")]
    [InlineData("GET", "/api/wedding-planner/workspaces/{W}/production/briefs/{B}/candidates")]          // no such read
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
        Assert.False(Allowed(method, path, Internal));
    }
}
