using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Bliss.Api.Operations;

// AGM-GEMINI-EXECUTION-015 transport (#383 7429301566, Factory #487): repository writes are relayed to the Factory,
// which holds the repository-scoped GitHub App (6067213) installation authority; Bliss never holds a GitHub credential.
// Authentication is a DEDICATED relay bearer, FACTORY_GEMINI_EXECUTION_RELAY_TOKEN (same name on both services),
// never the read-only channel token. Every operation carries the OAuth-validated owner subject as `actor` (the
// Factory accepts only FACTORY_GEMINI_EXECUTION_OWNER_SUBJECT = Bliss Runtime:GeminiMcp:OwnerSubject) and a fresh
// correlation_id; the envelope must echo correlation_id, actor_sha256 and request_sha256 of the exact bytes sent.
// Contract alpha.engineering-execution/v1: POST {origin}/owner/engineering-execution/{op}; response
// {schema, op, status: OK|NOT_FOUND|CONFLICT|FORBIDDEN|ERROR, reason, data, correlation_id, actor_sha256, request_sha256}.
public sealed class FactoryRepositoryWriter(IConfiguration config, string actor, HttpMessageHandler? handler = null) : IGeminiRepositoryWriter
{
    public const string Schema = "alpha.engineering-execution/v1";
    public const string EnabledKey = "Runtime:GeminiMcp:ExecutionRelayEnabled";
    public const string TokenKey = "FACTORY_GEMINI_EXECUTION_RELAY_TOKEN";
    public const string ReadinessUrl = "https://alpha-hf-factory-engine-staging.up.railway.app/owner/engineering-execution/readiness";
    private static readonly string[] EnvelopeKeys = ["actor_sha256", "correlation_id", "data", "op", "reason", "request_sha256", "schema", "status"];
    private const string Origin = "https://alpha-hf-factory-engine-staging.up.railway.app/owner/engineering-execution/";
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly Regex Sha = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);
    private readonly HttpClient client = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(30) };

    // Explicit opt-in plus the dedicated relay token, which must differ from the read-only channel token.
    public static bool Configured(IConfiguration config) =>
        config.GetValue<bool>(EnabledKey) && config[TokenKey] is { } t && Regex.IsMatch(t, @"\A[a-f0-9]{64}\z")
        && !string.Equals(t, config["FACTORY_CHANNEL_TOKEN_BLISS"], StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(config["Runtime:GeminiMcp:OwnerSubject"]);

    private static string Hex(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    private async Task<JsonObject?> CallAsync(string op, JsonObject body, CancellationToken ct)
    {
        if (!Configured(config)) throw new RepositoryWriterException("EXECUTION_RELAY_NOT_CONFIGURED");
        // The actor is always the configured owner subject the OAuth grant was validated against.
        if (actor.Length is 0 or > 200 || actor != config["Runtime:GeminiMcp:OwnerSubject"]) throw new RepositoryWriterException("EXECUTION_ACTOR_REFUSED");
        var correlation = Guid.NewGuid().ToString("N");
        body["actor"] = actor; body["correlation_id"] = correlation;
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        using var request = new HttpRequestMessage(HttpMethod.Post, Origin + op) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config[TokenKey]);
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
        // Strict envelope: exact keys, our op and correlation, our actor and the digest of the exact bytes we sent.
        if (!envelope.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(EnvelopeKeys)
            || S(envelope, "schema") != Schema || S(envelope, "op") != op || S(envelope, "correlation_id") != correlation
            || S(envelope, "actor_sha256") != Hex(Encoding.UTF8.GetBytes(actor)) || S(envelope, "request_sha256") != Hex(bytes))
            throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID");
        LastReceipt = new RelayReceipt(op, correlation, Hex(bytes), S(envelope, "status")!);
        return S(envelope, "status") switch
        {
            "OK" => envelope["data"] as JsonObject ?? throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID"),
            "NOT_FOUND" => null,
            "CONFLICT" => throw new RepositoryWriterException(S(envelope, "reason") is "BRANCH_HEAD_MOVED" or "PULL_REQUEST_HEAD_MOVED" or "IDEMPOTENCY_KEY_REUSED" ? S(envelope, "reason")! : "REPOSITORY_CONFLICT"),
            "FORBIDDEN" => throw new RepositoryWriterException(S(envelope, "reason") is { } fr && BridgeForbiddenReasons.Contains(fr) ? fr : "REPOSITORY_PERMISSION_DENIED"),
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
        // The Factory reports symlink, submodule, dir, blocked-parent or other with encoding "none": never readable.
        if (S(d, "type") != "file" || S(d, "encoding") != "utf-8" || S(d, "path") != path || S(d, "content") is not { } content)
            throw new RepositoryWriterException("FILE_NOT_REGULAR_UTF8");
        var commit = RequireSha(d, "commit_sha");
        if (Sha.IsMatch(gitRef) && commit != gitRef) throw new RepositoryWriterException("EXECUTION_RELAY_RESPONSE_INVALID");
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

    public async Task<PullRequestRef> OpenPullRequestAsync(string repo, string head, string expectedHeadSha, string baseBranch, string title, string body, CancellationToken ct)
    {
        var pr = Pr(await CallAsync("open_pull_request", new JsonObject { ["repo"] = repo, ["head"] = head, ["expected_head_sha"] = expectedHeadSha,
            ["base"] = baseBranch, ["title"] = title, ["body"] = body }, ct) ?? throw new RepositoryWriterException("BRANCH_NOT_FOUND"));
        if (pr.HeadSha != expectedHeadSha || pr.BaseBranch != baseBranch) throw new RepositoryWriterException("PULL_REQUEST_HEAD_MOVED");
        return pr;
    }

    // AGM-GEMINI-BRIDGE-018: the bridge relay ops (Factory gemini-bridge-issue-ops.mjs). Arguments are
    // already validated by GeminiExecutionTools; the Factory validates them again because it holds the credential.
    public static readonly IReadOnlyList<string> BridgeIssueOps = ["pull_checks", "issue_get", "issue_comments", "issue_comment_get", "issue_comment_create"];
    // Exact relay refusals that mean "nothing was posted" and are safe to report to Gemini as-is.
    private static readonly HashSet<string> BridgeForbiddenReasons = new(StringComparer.Ordinal)
        { "BRIDGE_COMMENT_REFUSED_USE_NEW_KEY", "COMMENT_MENTION_REFUSED", "COMMENT_SECRET_PATTERN_REFUSED", "COMMENT_MARKER_RESERVED", "COMMENT_BODY_INVALID" };
    public Task<JsonObject?> BridgeIssueAsync(string op, JsonObject args, CancellationToken ct) =>
        BridgeIssueOps.Contains(op) ? CallAsync(op, (JsonObject)args.DeepClone(), ct) : throw new RepositoryWriterException("BRIDGE_OPERATION_REFUSED");

    public sealed record RelayReceipt(string Op, string CorrelationId, string RequestSha256, string Status);
    public RelayReceipt? LastReceipt { get; private set; }
}
