using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

public sealed class GeminiCiAndCredentialToolsTests
{
    private const string Repo = "Coxskull/Bliss_Bot_Chapel";
    private const string Head = "0123456789abcdef0123456789abcdef01234567";

    // Factory #517 github_pull_request_status data shape.
    private static JsonObject Pr(int? total = null, int? counted = null, JsonObject? by = null, string state = "open", bool merged = false,
        params (string Name, string Status, string? Conclusion)[] runs)
    {
        var tally = by;
        if (tally is null)
        {
            tally = new JsonObject();
            foreach (var g in runs.GroupBy(r => r.Status == "completed" ? r.Conclusion ?? "unknown" : "pending"))
                tally[g.Key] = g.Count();
        }
        return new JsonObject
        {
            ["number"] = 831, ["state"] = state, ["merged"] = merged, ["draft"] = false, ["baseRef"] = "main", ["headSha"] = Head,
            ["mergeCommitSha"] = null, ["updatedAt"] = "2026-12-07T19:00:00.000Z",
            ["checks"] = new JsonObject
            {
                ["total"] = total ?? runs.Length, ["counted"] = counted ?? runs.Length, ["byConclusion"] = tally,
                ["runs"] = new JsonArray(runs.Select(r => (JsonNode)new JsonObject
                    { ["name"] = r.Name, ["status"] = r.Status, ["conclusion"] = r.Conclusion }).ToArray())
            }
        };
    }

    private static string? Overall(JsonObject data) =>
        GeminiPullRequestChecks.Summarize(JsonDocument.Parse(data.ToJsonString()).RootElement, 831)?["overall"]?.GetValue<string>();

    [Fact]
    public void Overall_is_recomputed_so_a_summary_cannot_read_green_on_red_pending_or_unknown()
    {
        Assert.Equal("SUCCESS", Overall(Pr(null, null, null, "open", false, ("build", "completed", "success"), ("lint", "completed", "skipped"))));
        Assert.Equal("FAILURE", Overall(Pr(null, null, null, "open", false, ("build", "completed", "failure"), ("e2e", "in_progress", null))));
        Assert.Equal("PENDING", Overall(Pr(null, null, null, "open", false, ("build", "completed", "success"), ("e2e", "queued", null))));
        Assert.Equal("PENDING", Overall(Pr(3, null, null, "open", false, ("build", "completed", "success")))); // GitHub total > counted
        Assert.Equal("INDETERMINATE", Overall(Pr(null, null, null, "open", false, ("build", "completed", null)))); // unreadable conclusion
        Assert.Equal("NONE", Overall(Pr()));
        foreach (var conclusion in new[] { "timed_out", "cancelled", "action_required", "startup_failure", "stale" })
            Assert.Equal("FAILURE", Overall(Pr(null, null, null, "open", false, ("build", "completed", conclusion))));

        // A tally that disagrees with the listed runs is rejected (cannot hide a failure behind a green count).
        Assert.Null(Overall(Pr(null, null, new JsonObject { ["success"] = 1 }, "open", false, ("build", "completed", "failure"))));
        Assert.Null(Overall(Pr(null, 2, new JsonObject { ["success"] = 2 }, "open", false, ("build", "completed", "success")))); // runs != counted
        Assert.Null(Overall(Pr(1, 2, new JsonObject { ["success"] = 2 }, "open", false, ("a", "completed", "success"), ("b", "completed", "success"))));
        var wrongPull = Pr(); wrongPull["number"] = 832; Assert.Null(Overall(wrongPull));
        var badSha = Pr(); badSha["headSha"] = "abc"; Assert.Null(Overall(badSha));
        var noChecks = Pr(); noChecks.Remove("checks"); Assert.Null(Overall(noChecks));

        // More than 40 counted runs: the tally decides (runs list is truncated by the Factory).
        var many = Enumerable.Range(0, GeminiPullRequestChecks.MaxListedRuns).Select(i => ("c" + i, "completed", (string?)"success")).ToArray();
        Assert.Equal("FAILURE", Overall(Pr(41, 41, new JsonObject { ["success"] = 40, ["failure"] = 1 }, "open", false, many)));
        Assert.Equal("SUCCESS", Overall(Pr(41, 41, new JsonObject { ["success"] = 41 }, "open", false, many)));
        Assert.Equal("merged", GeminiPullRequestChecks.Summarize(JsonDocument.Parse(Pr(null, null, null, "closed", true).ToJsonString()).RootElement, 831)!["pr_state"]!.GetValue<string>());
    }

    private static GeminiFactoryInspectionReads.Observation Upstream(string status, JsonObject? data, string? reason = null) =>
        new("github", "github_pull_request_status/" + Repo + "/831", DateTimeOffset.UtcNow, status, reason,
            data is null ? null : JsonDocument.Parse(data.ToJsonString()).RootElement.Clone(),
            "https://github.com/" + Repo + "/pull/831", new string('a', 64));

    [Fact]
    public void Verify_links_the_upstream_evidence_and_maps_gaps_honestly()
    {
        var ok = GeminiPullRequestChecks.Verify(Upstream("OK", Pr(null, null, null, "open", false,
            ("build", "completed", "success"), ("e2e", "completed", "failure"))), Repo, 831);
        Assert.Equal(("OK", "CHECKS_FOR_CURRENT_HEAD"), (ok.Status, ok.Reason));
        Assert.Equal("FAILURE", ok.Data!["overall"]!.GetValue<string>());
        Assert.Equal(new string('a', 64), ok.Data["source_evidence_sha256"]!.GetValue<string>());
        Assert.Equal("e2e", Assert.Single(ok.Data["attention_runs"]!.AsArray())!["name"]!.GetValue<string>());

        var unreadable = Pr(); unreadable["checks"] = null;
        var gap = GeminiPullRequestChecks.Verify(Upstream("OK", unreadable, "CHECK_RUNS_NOT_READABLE"), Repo, 831);
        Assert.Equal(("UNAVAILABLE", "CHECK_RUNS_NOT_READABLE"), (gap.Status, gap.Reason));

        var lie = GeminiPullRequestChecks.Verify(Upstream("OK", Pr(null, null, new JsonObject { ["success"] = 1 }, "open", false,
            ("build", "completed", "failure"))), Repo, 831);
        Assert.Equal(("ERROR", "CHECKS_CONTRACT_INVALID"), (lie.Status, lie.Reason));
        Assert.Null(lie.Data);

        var denied = GeminiPullRequestChecks.Verify(new("github", "x", DateTimeOffset.UtcNow, "FORBIDDEN", "GITHUB_HTTP_404_NO_TOKEN",
            null, null, null), Repo, 831);
        Assert.Equal(("FORBIDDEN", "GITHUB_HTTP_404_NO_TOKEN"), (denied.Status, denied.Reason));
    }

    [Fact]
    public async Task Checks_tool_is_declared_validates_arguments_and_fits_the_observation_bound()
    {
        Assert.Contains(GeminiInspectionTools.PullRequestChecks, GeminiInspectionTools.Names);
        var seen = new List<(string, int)>();
        var realistic = Pr(14, 14, null, "open", false, Enumerable.Range(0, 14)
            .Select(i => ("Full ASP.NET HTTP and EF privacy intake / PostgreSQL 18 #" + i, "completed", (string?)(i < 12 ? "failure" : "success"))).ToArray());
        var tools = new GeminiInspectionTools
        {
            PullRequestCheckResults = (repo, pull, ct) =>
            {
                seen.Add((repo, pull));
                return Task.FromResult(GeminiPullRequestChecks.Verify(Upstream("OK", realistic), repo, pull));
            }
        };
        var result = await tools.CallAsync(GeminiInspectionTools.PullRequestChecks,
            new JsonObject { ["repo"] = Repo, ["pull_number"] = 831.0 }, default);
        Assert.Equal("OK", result.Status); // worst case: 12 attention runs still under the 4 KiB bound
        Assert.Equal((Repo, 831), Assert.Single(seen));

        foreach (var bad in new[]
                 {
                     new JsonObject { ["repo"] = "someone/else", ["pull_number"] = 1 },
                     new JsonObject { ["repo"] = Repo, ["pull_number"] = 1.5 },
                     new JsonObject { ["repo"] = Repo, ["pull_number"] = 1, ["head"] = Head },
                     new JsonObject { ["repo"] = Repo }
                 })
        {
            var rejected = await tools.CallAsync(GeminiInspectionTools.PullRequestChecks, bad, default);
            Assert.Equal(("FORBIDDEN", "ARGUMENTS_NOT_ALLOWED"), (rejected.Status, rejected.Reason));
        }
        Assert.Single(seen);

        var unbound = await new GeminiInspectionTools().CallAsync(GeminiInspectionTools.PullRequestChecks,
            new JsonObject { ["repo"] = Repo, ["pull_number"] = 7.0 }, default);
        Assert.Equal(("UNAVAILABLE", "ADAPTER_NOT_BOUND"), (unbound.Status, unbound.Reason));

        var noChannel = await GeminiInspectionTools.WithExistingReaders(new ConfigurationBuilder().Build())
            .CallAsync(GeminiInspectionTools.PullRequestChecks, new JsonObject { ["repo"] = Repo, ["pull_number"] = 7.0 }, default);
        Assert.Equal(("UNAVAILABLE", "EXISTING_CHANNEL_NOT_CONFIGURED"), (noChannel.Status, noChannel.Reason));
    }

    [Fact]
    public async Task Runtime_credential_contract_reports_presence_and_scope_without_ever_disclosing_values()
    {
        const string railway = "railway-fixture-secret-value-0001";
        const string channel = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ALPHA_GEMINI_RAILWAY_BLISS_READ_TOKEN"] = railway,
            ["ALPHA_GEMINI_VERCEL_READ_TOKEN"] = "has whitespace in it so malformed",
            ["FACTORY_CHANNEL_TOKEN_BLISS"] = channel
        }).Build();
        var tools = GeminiInspectionTools.WithExistingReaders(config);
        var observation = await tools.CallAsync(GeminiInspectionTools.RuntimeCredentials, new JsonObject(), default);
        var text = GeminiInspectionTools.Envelope(observation).ToJsonString();
        Assert.DoesNotContain(railway, text);
        Assert.DoesNotContain(channel, text);
        Assert.DoesNotContain("whitespace", text);
        Assert.True(text.Length < GeminiEngineeringInspection.MaxObservationBytes);
        Assert.Equal(("OK", "PRESENCE_ONLY_GAPS_PRESENT"), (observation.Status, observation.Reason));
        var data = observation.Data!;
        Assert.False(data["values_disclosed"]!.GetValue<bool>());
        Assert.False(data["provider_permission_verified"]!.GetValue<bool>());
        Assert.Equal(2, data["missing_or_malformed"]!.GetValue<int>());
        var byName = data["credentials"]!.AsArray().ToDictionary(c => c!["name"]!.GetValue<string>());
        Assert.Equal(GeminiRuntimeReadCredentials.Requirements.Select(r => r.Name), byName.Keys);
        Assert.True(byName["ALPHA_GEMINI_RAILWAY_BLISS_READ_TOKEN"]!["shape_valid"]!.GetValue<bool>());
        Assert.False(byName["ALPHA_GEMINI_RAILWAY_FACTORY_READ_TOKEN"]!["configured"]!.GetValue<bool>());
        Assert.True(byName["ALPHA_GEMINI_VERCEL_READ_TOKEN"]!["configured"]!.GetValue<bool>());
        Assert.False(byName["ALPHA_GEMINI_VERCEL_READ_TOKEN"]!["shape_valid"]!.GetValue<bool>());
        Assert.True(byName["FACTORY_CHANNEL_TOKEN_BLISS"]!["shape_valid"]!.GetValue<bool>());

        var rejected = await tools.CallAsync(GeminiInspectionTools.RuntimeCredentials, new JsonObject { ["name"] = "x" }, default);
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", rejected.Reason);
        var none = await GeminiInspectionTools.WithExistingReaders(new ConfigurationBuilder().Build())
            .CallAsync(GeminiInspectionTools.RuntimeCredentials, new JsonObject(), default);
        Assert.Equal(4, none.Data!["missing_or_malformed"]!.GetValue<int>());
    }
}
