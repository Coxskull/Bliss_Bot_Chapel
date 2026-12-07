using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

public sealed class GeminiCiAndCredentialToolsTests
{
    private const string Repo = "Coxskull/Bliss_Bot_Chapel";
    private const string Head = "0123456789abcdef0123456789abcdef01234567";

    private static JsonObject Checks(string overall, int? total = null, params (string Name, string Status, string? Conclusion)[] runs) => new()
    {
        ["contract"] = GeminiPullRequestChecks.Contract, ["repo"] = Repo, ["pull_number"] = 831, ["head_sha"] = Head,
        ["pr_state"] = "open", ["total"] = total ?? runs.Length,
        ["runs"] = new JsonArray(runs.Select(r => (JsonNode)new JsonObject
            { ["name"] = r.Name, ["status"] = r.Status, ["conclusion"] = r.Conclusion, ["app"] = "github-actions" }).ToArray()),
        ["overall"] = overall
    };

    private static string? Overall(JsonObject data) =>
        GeminiPullRequestChecks.Overall(JsonDocument.Parse(data.ToJsonString()).RootElement, Repo, "831");

    [Fact]
    public void Overall_is_recomputed_so_a_summary_cannot_claim_green_on_red_or_pending()
    {
        Assert.Equal("SUCCESS", Overall(Checks("SUCCESS", null, ("build", "completed", "success"), ("lint", "completed", "skipped"))));
        Assert.Equal("FAILURE", Overall(Checks("FAILURE", null, ("build", "completed", "failure"), ("e2e", "in_progress", null))));
        Assert.Equal("PENDING", Overall(Checks("PENDING", null, ("build", "completed", "success"), ("e2e", "queued", null))));
        Assert.Equal("PENDING", Overall(Checks("PENDING", 3, ("build", "completed", "success")))); // runs not all listed
        Assert.Equal("NONE", Overall(Checks("NONE")));
        foreach (var conclusion in new[] { "timed_out", "cancelled", "action_required", "startup_failure", "stale" })
            Assert.Equal("FAILURE", Overall(Checks("FAILURE", null, ("build", "completed", conclusion))));

        // Lies and malformed shapes are rejected outright.
        Assert.Null(Overall(Checks("SUCCESS", null, ("build", "completed", "failure"))));
        Assert.Null(Overall(Checks("SUCCESS", null, ("e2e", "in_progress", null))));
        Assert.Null(Overall(Checks("SUCCESS", 2, ("build", "completed", "success"))));
        Assert.Null(Overall(Checks("PENDING", null, ("e2e", "queued", "success")))); // conclusion before completion
        Assert.Null(Overall(Checks("SUCCESS", null, ("build", "completed", null))));
        Assert.Null(Overall(Checks("SUCCESS", null, ("build", "completed", "mystery"))));
        Assert.Null(Overall(Checks("SUCCESS", null, ("build", "teleported", "success"))));
        Assert.Null(Overall(Checks("SUCCESS", 0, ("build", "completed", "success")))); // total < runs
        var extra = Checks("NONE"); extra["note"] = "x"; Assert.Null(Overall(extra));
        var otherRepo = Checks("NONE"); otherRepo["repo"] = "Alpha-Galaxy/alpha-shipping-yard-test"; Assert.Null(Overall(otherRepo));
        var otherPull = Checks("NONE"); otherPull["pull_number"] = 832; Assert.Null(Overall(otherPull));
        var shortSha = Checks("NONE"); shortSha["head_sha"] = "abc"; Assert.Null(Overall(shortSha));
        var tooMany = Checks("SUCCESS", null, Enumerable.Range(0, GeminiPullRequestChecks.MaxRuns + 1)
            .Select(i => ("c" + i, "completed", (string?)"success")).ToArray());
        Assert.Null(Overall(tooMany));
    }

    private static GeminiFactoryInspectionReads.Observation Upstream(string status, JsonObject? data, string? reason = null) =>
        new("github", "github_pull_request_checks/" + Repo + "/831", DateTimeOffset.UtcNow, status, reason,
            data is null ? null : JsonDocument.Parse(data.ToJsonString()).RootElement.Clone(),
            "factory://inspection/fixture", new string('a', 64));

    [Fact]
    public void Verify_keeps_verified_upstream_evidence_and_turns_contract_violations_into_errors()
    {
        var ok = GeminiPullRequestChecks.Verify(Upstream("OK", Checks("SUCCESS", null, ("build", "completed", "success")), "CHECKS_READ"));
        Assert.Equal(("OK", new string('a', 64)), (ok.Status, ok.EvidenceSha256));
        Assert.Equal("SUCCESS", ok.Data!["overall"]!.GetValue<string>());

        var lie = GeminiPullRequestChecks.Verify(Upstream("OK", Checks("SUCCESS", null, ("build", "completed", "failure"))));
        Assert.Equal(("ERROR", "CHECKS_CONTRACT_INVALID"), (lie.Status, lie.Reason));
        Assert.Null(lie.Data);

        var gap = GeminiPullRequestChecks.Verify(new("github", "github_pull_request_checks/" + Repo + "/831", DateTimeOffset.UtcNow,
            "FORBIDDEN", "FACTORY_CHANNEL_ACCESS_DENIED", null, null, null));
        Assert.Equal(("FORBIDDEN", "FACTORY_CHANNEL_ACCESS_DENIED"), (gap.Status, gap.Reason));
    }

    [Fact]
    public async Task Checks_tool_is_declared_validates_arguments_and_fits_the_observation_bound()
    {
        Assert.Contains(GeminiInspectionTools.PullRequestChecks, GeminiInspectionTools.Names);
        var seen = new List<(string, int)>();
        var realistic = Checks("SUCCESS", null, Enumerable.Range(0, 14)
            .Select(i => ("Full ASP.NET HTTP and EF privacy intake / PostgreSQL 18 #" + i, "completed", (string?)"success")).ToArray());
        var tools = new GeminiInspectionTools
        {
            PullRequestCheckResults = (repo, pull, ct) =>
            {
                seen.Add((repo, pull));
                return Task.FromResult(GeminiPullRequestChecks.Verify(Upstream("OK", realistic)));
            }
        };
        var result = await tools.CallAsync(GeminiInspectionTools.PullRequestChecks,
            new JsonObject { ["repo"] = Repo, ["pull_number"] = 831.0 }, default);
        Assert.Equal("OK", result.Status);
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
            new JsonObject { ["repo"] = Repo, ["pull_number"] = 7 }, default);
        Assert.Equal(("UNAVAILABLE", "ADAPTER_NOT_BOUND"), (unbound.Status, unbound.Reason));

        // Without the Factory channel credential, the bound reader answers with the existing actionable gap.
        var noChannel = await GeminiInspectionTools.WithExistingReaders(new ConfigurationBuilder().Build())
            .CallAsync(GeminiInspectionTools.PullRequestChecks, new JsonObject { ["repo"] = Repo, ["pull_number"] = 7 }, default);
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
