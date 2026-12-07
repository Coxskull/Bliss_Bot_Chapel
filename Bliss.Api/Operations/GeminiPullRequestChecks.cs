using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Bliss.Api.Operations;

// #832 CI result retrieval. The Factory channel serves `github_pull_request_checks` (Factory owns the
// repository-scoped GitHub App read: checks:read + pull_requests:read on the two approved repositories only).
// Bliss accepts the upstream observation only when its data matches this exact contract and the declared
// `overall` equals the value recomputed from the runs, so a summary can never claim green on red or pending.
//
// alpha.github-checks/v1 data:
//   contract     "alpha.github-checks/v1"
//   repo         approved repository (must equal the request)
//   pull_number  integer (must equal the request)
//   head_sha     40 lowercase hex: the PR head the runs belong to
//   pr_state     "open" | "closed" | "merged"
//   total        integer >= runs.length (GitHub's total_count for that head)
//   runs         0..30 of { name (1..200 chars), status, conclusion (null unless completed), app (1..100 chars) }
//   overall      FAILURE if any completed run failed; else PENDING if any run is incomplete or total > runs.length;
//                else NONE when total = 0; else SUCCESS
public static class GeminiPullRequestChecks
{
    public const string Contract = "alpha.github-checks/v1";
    public const int MaxRuns = 30;
    private static readonly string[] Keys = ["contract", "repo", "pull_number", "head_sha", "pr_state", "total", "runs", "overall"];
    private static readonly string[] RunKeys = ["name", "status", "conclusion", "app"];
    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
        { "queued", "in_progress", "completed", "waiting", "requested", "pending" };
    private static readonly HashSet<string> Passing = new(StringComparer.Ordinal) { "success", "neutral", "skipped" };
    private static readonly HashSet<string> Failing = new(StringComparer.Ordinal)
        { "failure", "timed_out", "cancelled", "action_required", "startup_failure", "stale" };

    public static GeminiInspectionObservation Verify(GeminiFactoryInspectionReads.Observation upstream)
    {
        var mapped = GeminiInspectionTools.FromFactory(upstream);
        if (upstream.Status != "OK") return mapped;
        var parts = upstream.Resource.Split('/');
        // Resource is "github_pull_request_checks/<owner>/<repo>/<pull>".
        if (parts.Length != 4 || upstream.Data is not JsonElement data ||
            Overall(data, parts[1] + "/" + parts[2], parts[3]) is null)
            return GeminiInspectionTools.Observation("github", upstream.Resource, "ERROR", "CHECKS_CONTRACT_INVALID");
        return mapped;
    }

    // Returns the verified overall value, or null when the data does not satisfy the contract.
    public static string? Overall(JsonElement data, string repo, string pull)
    {
        static string? Text(JsonElement e, string key) =>
            e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (data.ValueKind != JsonValueKind.Object ||
            !data.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(Keys.Order(StringComparer.Ordinal)) ||
            Text(data, "contract") != Contract || Text(data, "repo") != repo ||
            !data.GetProperty("pull_number").TryGetInt32(out var number) ||
            number.ToString(System.Globalization.CultureInfo.InvariantCulture) != pull ||
            Text(data, "head_sha") is not { } head || !Regex.IsMatch(head, @"\A[0-9a-f]{40}\z") ||
            Text(data, "pr_state") is not ("open" or "closed" or "merged") ||
            !data.GetProperty("total").TryGetInt32(out var total) || total < 0 ||
            data.GetProperty("runs") is not { ValueKind: JsonValueKind.Array } runs ||
            runs.GetArrayLength() > MaxRuns || total < runs.GetArrayLength())
            return null;
        bool failed = false, incomplete = total > runs.GetArrayLength();
        foreach (var run in runs.EnumerateArray())
        {
            if (run.ValueKind != JsonValueKind.Object ||
                !run.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(RunKeys.Order(StringComparer.Ordinal)) ||
                Text(run, "name") is not { Length: >= 1 and <= 200 } ||
                Text(run, "app") is not { Length: >= 1 and <= 100 } ||
                Text(run, "status") is not { } status || !Statuses.Contains(status))
                return null;
            var conclusion = run.GetProperty("conclusion");
            if (status != "completed")
            {
                if (conclusion.ValueKind != JsonValueKind.Null) return null;
                incomplete = true;
                continue;
            }
            if (conclusion.ValueKind != JsonValueKind.String) return null;
            var value = conclusion.GetString()!;
            if (Failing.Contains(value)) failed = true;
            else if (!Passing.Contains(value)) return null;
        }
        var expected = failed ? "FAILURE" : incomplete ? "PENDING" : total == 0 ? "NONE" : "SUCCESS";
        return Text(data, "overall") == expected ? expected : null;
    }
}

// #832 runtime read credentials contract: presence and shape only, never values, no network.
// Each entry names the exact secret, where it must be provisioned, its least-privilege scope and the tool
// that needs it, so a missing credential is an actionable, auditable gap instead of an opaque UNAVAILABLE.
public static class GeminiRuntimeReadCredentials
{
    public const string Contract = "alpha.gemini-runtime-read-credentials/v1";

    public sealed record Requirement(string Name, string Provider, string Scope, string UsedBy, Func<string, bool> Shape);

    public static readonly IReadOnlyList<Requirement> Requirements = Array.AsReadOnly(new Requirement[]
    {
        new("ALPHA_GEMINI_RAILWAY_BLISS_READ_TOKEN", "railway",
            "Railway project token for project bliss-bot, environment production only (sent as Project-Access-Token); used only for the deployments read query.",
            GeminiInspectionTools.Railway + "(bliss-bot, production)", v => v.Length is >= 16 and <= 512 && !v.Any(char.IsWhiteSpace)),
        new("ALPHA_GEMINI_RAILWAY_FACTORY_READ_TOKEN", "railway",
            "Railway project token for project alpha-henry-ford-factory-staging, environment staging only (sent as Project-Access-Token); used only for the deployments read query.",
            GeminiInspectionTools.Railway + "(factory, staging)", v => v.Length is >= 16 and <= 512 && !v.Any(char.IsWhiteSpace)),
        new("ALPHA_GEMINI_VERCEL_READ_TOKEN", "vercel",
            "Vercel access token scoped to the team that owns project bliss-bot (team_4nXgqkPwMj08hNzngvRdcVMJ), with an expiration; used only for GET /v6/deployments of that project.",
            GeminiInspectionTools.Vercel + "(bliss-bot)", v => v.Length is >= 16 and <= 512 && !v.Any(char.IsWhiteSpace)),
        new("FACTORY_CHANNEL_TOKEN_BLISS", "factory-channel",
            "Existing Bliss -> Factory channel bearer (64 lowercase hex); Factory serves GitHub, Supabase, receipt and research reads with its own scoped identities.",
            string.Join(", ", GeminiInspectionTools.GitHubPullRequest, GeminiInspectionTools.PullRequestChecks, GeminiInspectionTools.Supabase,
                GeminiInspectionTools.FactoryReceipt, GeminiInspectionTools.MissionControl, GeminiInspectionTools.CommercialResearch),
            v => Regex.IsMatch(v, @"\A[a-f0-9]{64}\z"))
    });

    public static GeminiInspectionObservation Observe(Microsoft.Extensions.Configuration.IConfiguration config)
    {
        var entries = new JsonArray();
        var missing = 0;
        foreach (var r in Requirements)
        {
            var value = config[r.Name];
            var configured = !string.IsNullOrWhiteSpace(value);
            var shapeValid = configured && r.Shape(value!);
            if (!shapeValid) missing++;
            entries.Add(new JsonObject
            {
                ["name"] = r.Name, ["provider"] = r.Provider, ["configured"] = configured, ["shape_valid"] = shapeValid,
                ["scope_required"] = r.Scope, ["used_by"] = r.UsedBy
            });
        }
        return GeminiInspectionTools.Observation("bliss-runtime", GeminiInspectionTools.RuntimeCredentials, "OK",
            missing == 0 ? "PRESENCE_ONLY_ALL_CONFIGURED" : "PRESENCE_ONLY_GAPS_PRESENT", new JsonObject
            {
                ["contract"] = Contract,
                ["values_disclosed"] = false,
                ["provider_permission_verified"] = false,
                ["missing_or_malformed"] = missing,
                ["credentials"] = entries,
                ["provisioning"] = "Owner-approved organizational credentials only, set as Railway variables on service bliss-bot (production). Never personal connector tokens; never pasted into chat, bridge or logs."
            });
    }
}
