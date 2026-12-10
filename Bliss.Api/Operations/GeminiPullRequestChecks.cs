using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Bliss.Api.Operations;

// #832 CI result retrieval, aligned with Factory #517: the existing `github_pull_request_status` read (served by
// the Factory's repository-scoped, read-only GitHub App installation token) already carries the check runs of the
// PR head. This tool reuses that exact read (no second Factory endpoint) and turns it into a verified CI verdict.
// Factory data used: number, state, merged, headSha, checks{total, counted, byConclusion, runs[<=40]{name,status,conclusion}}
// (checks null => CHECK_RUNS_NOT_READABLE). Bliss cross-checks byConclusion against the runs whenever every counted
// run is listed, and recomputes `overall` itself, so a summary can never read green on a red, pending or unknown head:
//   FAILURE        any failing conclusion (failure, timed_out, cancelled, action_required, startup_failure, stale)
//   PENDING        otherwise, any run not completed, or fewer runs counted than GitHub's total
//   INDETERMINATE  otherwise, any conclusion that is neither passing nor failing (or unreadable)
//   NONE           otherwise, no check runs at all
//   SUCCESS        otherwise (every run success, neutral or skipped)
public static class GeminiPullRequestChecks
{
    public const string Contract = "alpha.github-checks/v1";
    public const int MaxListedRuns = 40;
    public const int MaxAttentionRuns = 12;
    private static readonly HashSet<string> Passing = new(StringComparer.Ordinal) { "success", "neutral", "skipped" };
    private static readonly HashSet<string> Failing = new(StringComparer.Ordinal)
        { "failure", "timed_out", "cancelled", "action_required", "startup_failure", "stale" };

    public static GeminiInspectionObservation Verify(GeminiFactoryInspectionReads.Observation upstream, string repo, int pull)
    {
        var resource = GeminiInspectionTools.PullRequestChecks + "/" + repo + "/" + pull;
        if (upstream.Status != "OK")
            return GeminiInspectionTools.Observation("github", resource, upstream.Status, upstream.Reason ?? "UNSPECIFIED_GAP");
        if (upstream.EvidenceSha256 is not { Length: 64 } || upstream.Data is not JsonElement data)
            return GeminiInspectionTools.Observation("github", resource, "ERROR", "CHECKS_CONTRACT_INVALID");
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("checks", out var c) && c.ValueKind == JsonValueKind.Null)
            return GeminiInspectionTools.Observation("github", resource, "UNAVAILABLE", "CHECK_RUNS_NOT_READABLE");
        var verdict = Summarize(data, pull);
        if (verdict is null) return GeminiInspectionTools.Observation("github", resource, "ERROR", "CHECKS_CONTRACT_INVALID");
        verdict["contract"] = Contract;
        verdict["repo"] = repo;
        verdict["source_evidence_sha256"] = upstream.EvidenceSha256;
        verdict["source_evidence_ref"] = upstream.EvidenceReference;
        return GeminiInspectionTools.Observation("github", resource, "OK", "CHECKS_FOR_CURRENT_HEAD", verdict);
    }

    // Null when the upstream data does not satisfy the contract.
    public static JsonObject? Summarize(JsonElement data, int pull)
    {
        static string? Text(JsonElement e, string key) =>
            e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("number", out var number) || !number.TryGetInt32(out var n) || n != pull ||
            Text(data, "headSha") is not { } head || !Regex.IsMatch(head, @"\A[0-9a-f]{40}\z") ||
            Text(data, "state") is not ("open" or "closed") ||
            !data.TryGetProperty("merged", out var merged) || merged.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !data.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Object ||
            !checks.TryGetProperty("total", out var t) || !t.TryGetInt32(out var total) ||
            !checks.TryGetProperty("counted", out var k) || !k.TryGetInt32(out var counted) ||
            counted < 0 || total < counted ||
            !checks.TryGetProperty("byConclusion", out var by) || by.ValueKind != JsonValueKind.Object ||
            !checks.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array ||
            runs.GetArrayLength() != Math.Min(counted, MaxListedRuns))
            return null;
        var buckets = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var bucket in by.EnumerateObject())
        {
            if (!bucket.Value.TryGetInt32(out var count) || count < 1 || bucket.Name.Length is < 1 or > 20) return null;
            buckets[bucket.Name] = count;
        }
        if (buckets.Values.Sum() != counted) return null;
        var listed = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var runList = new JsonArray();
        foreach (var run in runs.EnumerateArray())
        {
            if (run.ValueKind != JsonValueKind.Object) return null;
            var status = Text(run, "status");
            var conclusion = Text(run, "conclusion");
            if (status is null) return null;
            var key = status == "completed" ? conclusion ?? "unknown" : "pending";
            listed[key] = listed.GetValueOrDefault(key) + 1;
            // Only runs that need attention are returned (bounded); passing runs are represented by the tally.
            if (!Passing.Contains(key) && runList.Count < MaxAttentionRuns)
                runList.Add(new JsonObject { ["name"] = Text(run, "name"), ["status"] = status, ["conclusion"] = status == "completed" ? conclusion : null });
        }
        // Every counted run listed: the per-conclusion tally must match the runs exactly.
        if (counted <= MaxListedRuns && !listed.SequenceEqual(buckets)) return null;
        var failing = buckets.Where(b => Failing.Contains(b.Key)).Sum(b => b.Value);
        var pending = buckets.GetValueOrDefault("pending") + (total - counted);
        var other = buckets.Where(b => b.Key != "pending" && !Passing.Contains(b.Key) && !Failing.Contains(b.Key)).Sum(b => b.Value);
        var overall = failing > 0 ? "FAILURE" : pending > 0 ? "PENDING" : other > 0 ? "INDETERMINATE" : total == 0 ? "NONE" : "SUCCESS";
        var tally = new JsonObject();
        foreach (var (name, count) in buckets) tally[name] = count;
        return new JsonObject
        {
            ["pull_number"] = n, ["head_sha"] = head, ["pr_state"] = merged.GetBoolean() ? "merged" : Text(data, "state"),
            ["overall"] = overall, ["total"] = total, ["counted"] = counted, ["by_conclusion"] = tally,
            ["attention_runs"] = runList
        };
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
