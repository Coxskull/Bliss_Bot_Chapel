using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Bliss.Api.Operations;

// AGM-GEMINI-EXECUTION-015 transport decision (#383 7429301566): repository writes are relayed over the existing
// organizational Bliss -> Factory channel (FACTORY_CHANNEL_TOKEN_BLISS). The Factory side (Devin) binds the
// separately authorized, repository-scoped GitHub App installation; Bliss never holds a GitHub credential.
// Contract alpha.engineering-execution/v1: POST {origin}/owner/engineering-execution/{op} with a JSON body;
// response {schema, op, status: OK|NOT_FOUND|CONFLICT|FORBIDDEN|ERROR, reason, data}. Fails closed.
public sealed class FactoryRepositoryWriter(IConfiguration config, HttpMessageHandler? handler = null) : IGeminiRepositoryWriter
{
    public const string Schema = "alpha.engineering-execution/v1";
    public const string EnabledKey = "Runtime:GeminiMcp:ExecutionRelayEnabled";
    private const string Origin = "https://alpha-hf-factory-engine-staging.up.railway.app/owner/engineering-execution/";
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly Regex Sha = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);
    private readonly HttpClient client = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(30) };

    // Explicit opt-in plus the existing channel token; nothing else enables execution transport.
    public static bool Configured(IConfiguration config) =>
        config.GetValue<bool>(EnabledKey) && config["FACTORY_CHANNEL_TOKEN_BLISS"] is { } t && Regex.IsMatch(t, @"\A[a-f0-9]{64}\z");

    private async Task<JsonObject?> CallAsync(string op, JsonObject body, CancellationToken ct)
    {
        if (!Configured(config)) throw new RepositoryWriterException("EXECUTION_RELAY_NOT_CONFIGURED");
        using var request = new HttpRequestMessage(HttpMethod.Post, Origin + op)
            { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config["FACTORY_CHANNEL_TOKEN_BLISS"]);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        // Distinguish an undeployed relay from denied access and from upstream failure; never guess.
        if (response.StatusCode == HttpStatusCode.NotFound) throw new RepositoryWriterException("EXECUTION_RELAY_NOT_DEPLOYED");
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new RepositoryWriterException("EXECUTION_RELAY_ACCESS_DENIED");
        if (!response.IsSuccessStatusCode) throw new RepositoryWriterException("EXECUTION_RELAY_HTTP_" + (int)response.StatusCode);
        if (response.Content.Headers.ContentLength > MaxResponseBytes) throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_TOO_LARGE");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192]; int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > MaxResponseBytes) throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_TOO_LARGE");
            buffer.Write(chunk, 0, n);
        }
        JsonObject envelope;
        try { envelope = JsonNode.Parse(buffer.ToArray()) as JsonObject ?? throw new JsonException(); }
        catch (JsonException) { throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID"); }
        if (S(envelope, "schema") != Schema || S(envelope, "op") != op) throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID");
        return S(envelope, "status") switch
        {
            "OK" => envelope["data"] as JsonObject ?? throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID"),
            "NOT_FOUND" => null,
            "CONFLICT" => throw new RepositoryWriterException("REPOSITORY_CONFLICT"),
            "FORBIDDEN" => throw new RepositoryWriterException("REPOSITORY_PERMISSION_DENIED"),
            _ => throw new RepositoryWriterException(S(envelope, "reason") is { } r && Regex.IsMatch(r, @"\A[A-Z0-9_]{1,80}\z") ? r : "REPOSITORY_ERROR")
        };
    }

    private static string? S(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    private static string RequireSha(JsonObject o, string key) =>
        S(o, key) is { } s && Sha.IsMatch(s) ? s : throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID");

    public async Task<RepositoryFile?> ReadFileAsync(string repo, string path, string gitRef, CancellationToken ct)
    {
        var d = await CallAsync("read_file", new JsonObject { ["repo"] = repo, ["path"] = path, ["ref"] = gitRef }, ct);
        if (d is null) return null;
        // Only regular UTF-8 files: symlinks, submodules, directories and binaries are refused.
        if (S(d, "type") != "file" || S(d, "encoding") != "utf-8" || S(d, "path") != path || S(d, "content") is not { } content)
            throw new RepositoryWriterException("FILE_NOT_REGULAR_UTF8");
        return new RepositoryFile(path, RequireSha(d, "blob_sha"), content);
    }

    public async Task<string?> BranchHeadAsync(string repo, string branch, CancellationToken ct) =>
        await CallAsync("branch_head", new JsonObject { ["repo"] = repo, ["branch"] = branch }, ct) is { } d ? RequireSha(d, "head_sha") : null;

    public async Task<CommitInfo?> CommitAsync(string repo, string sha, CancellationToken ct)
    {
        var d = await CallAsync("commit_info", new JsonObject { ["repo"] = repo, ["sha"] = sha }, ct);
        if (d is null) return null;
        if (RequireSha(d, "sha") != sha || d["parents"] is not JsonArray parents || S(d, "message") is not { } message)
            throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID");
        return new CommitInfo(sha, parents.Select(p => p is JsonValue v && v.TryGetValue<string>(out var s) && Sha.IsMatch(s) ? s
            : throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID")).ToArray(), message);
    }

    public async Task CreateBranchAsync(string repo, string branch, string baseSha, CancellationToken ct)
    {
        var d = await CallAsync("create_branch", new JsonObject { ["repo"] = repo, ["branch"] = branch, ["base_sha"] = baseSha }, ct)
            ?? throw new RepositoryWriterException("BASE_COMMIT_NOT_FOUND");
        if (RequireSha(d, "head_sha") != baseSha) throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID");
    }

    public async Task<string> CommitFilesAsync(string repo, string branch, string expectedHeadSha, IReadOnlyList<RepositoryChange> changes,
        string message, CancellationToken ct)
    {
        var d = await CallAsync("commit_files", new JsonObject
        {
            ["repo"] = repo, ["branch"] = branch, ["expected_head_sha"] = expectedHeadSha, ["message"] = message, ["force"] = false,
            ["files"] = new JsonArray(changes.Select(c => (JsonNode)new JsonObject
                { ["path"] = c.Path, ["content"] = c.Content, ["expected_blob_sha"] = c.ExpectedBlobSha }).ToArray())
        }, ct) ?? throw new RepositoryWriterException("BRANCH_NOT_FOUND");
        var sha = RequireSha(d, "commit_sha");
        if (RequireSha(d, "parent_sha") != expectedHeadSha) throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID");
        return sha;
    }

    private static PullRequestRef Pr(JsonObject d) =>
        d["number"] is JsonValue n && n.TryGetValue<int>(out var number) && number > 0 && S(d, "url") is { } url
            && url.StartsWith("https://github.com/", StringComparison.Ordinal) && S(d, "base") is { } b && S(d, "body") is { } body
            ? new PullRequestRef(number, url, RequireSha(d, "head_sha"), b, body)
            : throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID");

    public async Task<PullRequestRef?> FindOpenPullRequestAsync(string repo, string head, CancellationToken ct) =>
        await CallAsync("find_pull_request", new JsonObject { ["repo"] = repo, ["head"] = head }, ct) is { } d ? Pr(d) : null;

    public async Task<PullRequestRef> OpenPullRequestAsync(string repo, string head, string baseBranch, string title, string body, CancellationToken ct) =>
        Pr(await CallAsync("open_pull_request", new JsonObject { ["repo"] = repo, ["head"] = head, ["base"] = baseBranch, ["title"] = title, ["body"] = body }, ct)
            ?? throw new RepositoryWriterException("BRANCH_NOT_FOUND"));
}
