using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Bliss.Api.Operations;

// AGM-MCIOI-013-15: model-selectable, read-only deployment metadata adapters.
// No model-supplied endpoint, credential, project ID, GraphQL or raw response.
// Instantiate only within the authorized Gemini inspection host; not a public route.
public sealed class GeminiInfrastructureDeploymentReads(IConfiguration config)
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15) };
    private const string RailwayQuery = "query($input: DeploymentListInput!) { deployments(first: 1, input: $input) { edges { node { id status createdAt } } } }";
    private const string VercelProject = "prj_bWOvwDWg3zDXoduS1utRwKnYautF";
    private const string VercelTeam = "team_4nXgqkPwMj08hNzngvRdcVMJ";
    private const int MaxBody = 128 * 1024;
    public sealed record Deployment(string Id, string State, DateTimeOffset CreatedAt);
    public sealed record Observation(string Source, string Resource, DateTimeOffset ObservedAtUtc,
        string Status, string Reason, Deployment? Data, string EvidenceSha256);
    private sealed record RailwayTarget(string Project, string Service, string Environment, string TokenConfig);
    private static RailwayTarget? Target(string alias, string environment) => (alias, environment) switch
    {
        ("bliss-bot", "production") => new("fb33c1b7-03fb-42c8-89b1-081951a738fd",
            "8b22ff53-ccf5-4341-a473-ff146ca497f1","b67a9836-36bf-4083-93f7-00c867b13f39","ALPHA_GEMINI_RAILWAY_BLISS_READ_TOKEN"),
        ("factory", "staging") => new("4ca140b9-cda8-4606-b353-490f3e105d63",
            "2951ea80-f6df-48ad-ac03-77ee56464bca","1a99c400-5dae-458a-b233-2264f095a59d","ALPHA_GEMINI_RAILWAY_FACTORY_READ_TOKEN"),
        _ => null
    };
    private static Observation Result(string source, string resource, string status, string reason, Deployment? data = null)
    {
        var observed = DateTimeOffset.UtcNow;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { source, resource, observedAtUtc = observed, status, reason, data });
        return new(source, resource, observed, status, reason, data, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }
    public async Task<Observation> RailwayAsync(string serviceAlias, string environment, CancellationToken ct)
    {
        var target = Target(serviceAlias, environment);
        if (target is null) return Result("railway", "unrecognized", "FORBIDDEN", "RESOURCE_NOT_ALLOWED");
        var resource = serviceAlias + "/" + environment;
        var token = config[target.TokenConfig];
        if (string.IsNullOrWhiteSpace(token)) return Result("railway",resource,"UNAVAILABLE","RUNTIME_CREDENTIAL_NOT_CONFIGURED");
        using var request = new HttpRequestMessage(HttpMethod.Post,"https://backboard.railway.com/graphql/v2");
        // The existing approved project token must be scoped to this environment.
        request.Headers.Add("Project-Access-Token", token);
        request.Content = JsonContent.Create(new { query = RailwayQuery, variables = new { input = new {
            projectId = target.Project, serviceId = target.Service, environmentId = target.Environment } } });
        return await ReadAsync("railway",resource,request,ParseRailway,ct);
    }
    public async Task<Observation> VercelAsync(string projectAlias, CancellationToken ct)
    {
        if (projectAlias != "bliss-bot") return Result("vercel","unrecognized","FORBIDDEN","RESOURCE_NOT_ALLOWED");
        const string resource = "bliss-bot/production";
        var token = config["ALPHA_GEMINI_VERCEL_READ_TOKEN"];
        if (string.IsNullOrWhiteSpace(token)) return Result("vercel",resource,"UNAVAILABLE","RUNTIME_CREDENTIAL_NOT_CONFIGURED");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://api.vercel.com/v6/deployments?projectId=" + VercelProject + "&teamId=" + VercelTeam + "&target=production&limit=1");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",token);
        return await ReadAsync("vercel",resource,request,ParseVercel,ct);
    }
    private static async Task<Observation> ReadAsync(string source,string resource,HttpRequestMessage request,
        Func<JsonElement,Deployment?> parse,CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await Client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Result(source,resource,"FORBIDDEN","PROVIDER_ACCESS_DENIED");
            if (!response.IsSuccessStatusCode)
                return Result(source,resource,"ERROR","PROVIDER_HTTP_"+(int)response.StatusCode);
            if (response.Content.Headers.ContentLength > MaxBody)
                return Result(source,resource,"ERROR","RESPONSE_TOO_LARGE");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int n;
            while ((n = await stream.ReadAsync(chunk.AsMemory(),timeout.Token)) != 0)
            {
                if (buffer.Length+n > MaxBody) return Result(source,resource,"ERROR","RESPONSE_TOO_LARGE");
                buffer.Write(chunk,0,n);
            }
            using var doc = JsonDocument.Parse(buffer.ToArray(),new JsonDocumentOptions{MaxDepth=24});
            var data = parse(doc.RootElement);
            return data is null ? Result(source,resource,"UNAVAILABLE","NO_VALID_DEPLOYMENT_OBSERVATION")
                : Result(source,resource,"OK","LATEST_ATTEMPT_NOT_ACTIVE_PROOF",data);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Result(source,resource,"ERROR","PROVIDER_TIMEOUT"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        { return Result(source,resource,"ERROR","PROVIDER_READ_FAILED"); }
    }
    private static string? S(JsonElement e,string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key,out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool ValidId(string? id,string pattern) => id is not null && Regex.IsMatch(id,pattern,RegexOptions.CultureInvariant);
    public static Deployment? ParseRailway(JsonElement root)
    {
        if (root.TryGetProperty("errors",out _)) return null;
        if (!root.TryGetProperty("data",out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("deployments",out var ds) || ds.ValueKind != JsonValueKind.Object ||
            !ds.TryGetProperty("edges",out var edges) || edges.ValueKind != JsonValueKind.Array || edges.GetArrayLength()!=1 ||
            !edges[0].TryGetProperty("node",out var node)) return null;
        var id = S(node,"id"); var state = S(node,"status");
        if (!Guid.TryParseExact(id,"D",out _) ||
            state is not ("WAITING" or "NEEDS_APPROVAL" or "QUEUED" or "INITIALIZING" or "SKIPPED" or "BUILDING" or "DEPLOYING" or "SUCCESS" or "FAILED" or "REMOVED" or "CRASHED" or "REMOVING" or "SLEEPING") ||
            !DateTimeOffset.TryParse(S(node,"createdAt"),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out var created)) return null;
        return new(id!,state,created.ToUniversalTime());
    }
    public static Deployment? ParseVercel(JsonElement root)
    {
        if (!root.TryGetProperty("deployments",out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength()!=1) return null;
        var row = rows[0]; var id = S(row,"uid"); var state = S(row,"state");
        if (!ValidId(id,@"\Adpl_[A-Za-z0-9]{1,100}\z") || S(row,"target")!="production" ||
            state is not ("BUILDING" or "ERROR" or "INITIALIZING" or "QUEUED" or "READY" or "CANCELED" or "BLOCKED") ||
            !row.TryGetProperty("created",out var time) || !time.TryGetInt64(out var ms) || ms < 0 || ms > 253402300799999L) return null;
        return new(id!,state,DateTimeOffset.FromUnixTimeMilliseconds(ms));
    }
}
