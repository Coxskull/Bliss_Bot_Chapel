using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Bliss.Api.Operations;

// One explicitly enabled, read-only hosted probe. No credentials, owner subject,
// file content or provider response body are emitted. No repository mutation.
// This runs independently of MCP execution consent (which stays OFF during preflight).
public sealed class GeminiRelayPreflight(IConfiguration config, ILogger<GeminiRelayPreflight> logger) : BackgroundService
{
    public const string EnabledKey = "Runtime:GeminiMcp:ExecutionPreflightEnabled";
    public const string Schema = "alpha.engineering-execution-readiness/v1";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 64 * 1024 };

    public static bool ValidReadiness(JsonNode? node)
    {
        if (node is not JsonObject obj || obj["schema"]?.GetValue<string>() != Schema
            || obj["configured"]?.GetValue<bool>() != true || obj["ready"]?.GetValue<bool>() != true
            || obj["writesPerformed"]?.GetValue<int>() != 0 || obj["forcedRefs"]?.GetValue<bool>() != false
            || obj["merge"]?.GetValue<bool>() != false || obj["repositories"] is not JsonArray repos || repos.Count != 2)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in repos)
        {
            if (item is not JsonObject r || r["repo"]?.GetValue<string>() is not { } name
                || !GeminiExecutionTools.Targets.ContainsKey(name) || !names.Add(name)
                || r["status"]?.GetValue<string>() != "READY"
                || r["permissions"] is not JsonObject p || p.Count != 3
                || p["metadata"]?.GetValue<string>() != "read" || p["contents"]?.GetValue<string>() != "write"
                || p["pull_requests"]?.GetValue<string>() != "write") return false;
        }
        return names.Count == GeminiExecutionTools.Targets.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue<bool>(EnabledKey)) return;
        var state = "NOT_CONFIGURED";
        try
        {
            if (FactoryRepositoryWriter.Configured(config) && config["Runtime:GeminiMcp:OwnerSubject"] is { } actor)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cts.CancelAfter(TimeSpan.FromSeconds(75));
                using var req = new HttpRequestMessage(HttpMethod.Get, FactoryRepositoryWriter.ReadinessUrl);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config[FactoryRepositoryWriter.TokenKey]);
                using var res = await Client.SendAsync(req, cts.Token);
                state = "READINESS_REFUSED";
                if (res.IsSuccessStatusCode)
                {
                    var parsed = JsonNode.Parse(await res.Content.ReadAsByteArrayAsync(cts.Token));
                    if (ValidReadiness(parsed))
                    {
                        state = "ACTOR_OR_REPOSITORY_READ_REFUSED";
                        // The exact authenticated client contract also confirms the owner-subject
                        // equality and both installations' ability to read a real target branch.
                        var writer = new FactoryRepositoryWriter(config, actor);
                        var bliss = await writer.BranchHeadAsync("Coxskull/Bliss_Bot_Chapel", "main", cts.Token);
                        var factory = await writer.BranchHeadAsync("Alpha-Galaxy/alpha-shipping-yard-test", "codex/alpha-504-productivity", cts.Token);
                        if (bliss is not null && factory is not null) state = "READY";
                    }
                    else state = "INSTALLATIONS_NOT_READY";
                }
            }
        }
        catch (OperationCanceledException) { state = "TIMEOUT_OR_CANCELLED"; }
        catch { state = "PROBE_FAILED"; }
        logger.LogInformation("ALPHA_GEMINI_RELAY_PREFLIGHT {State} writesPerformed=0", state);
    }
}
