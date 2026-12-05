using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// In-memory writer and a fake HTTP handler only: these tests prove the registry and relay-client rules.
// They are not evidence of a live GitHub write or a deployed Factory relay.
public sealed class GeminiExecutionToolsTests
{
    private const string Repo = "Coxskull/Bliss_Bot_Chapel";
    private static readonly string Base = new('a', 40), BlobA = new('b', 40), NewSha = new('c', 40);

    private sealed class FakeWriter : IGeminiRepositoryWriter
    {
        public readonly Dictionary<string, string> Heads = new();
        public readonly Dictionary<string, CommitInfo> Commits = new();
        public readonly Dictionary<(string Ref, string Path), RepositoryFile> Files = new();
        public readonly List<string> Calls = new();
        public PullRequestRef? Open;
        public Task<RepositoryFile?> ReadFileAsync(string repo, string path, string gitRef, CancellationToken ct)
        { Calls.Add("read " + path); return Task.FromResult(Files.TryGetValue((gitRef, path), out var f) ? f : null); }
        public Task<string?> BranchHeadAsync(string repo, string branch, CancellationToken ct) =>
            Task.FromResult(Heads.TryGetValue(branch, out var h) ? h : null);
        public Task<CommitInfo?> CommitAsync(string repo, string sha, CancellationToken ct) =>
            Task.FromResult(Commits.TryGetValue(sha, out var c) ? c : null);
        public Task CreateBranchAsync(string repo, string branch, string baseSha, CancellationToken ct)
        { Calls.Add("branch " + branch); Heads[branch] = baseSha; return Task.CompletedTask; }
        public Task<string> CommitFilesAsync(string repo, string branch, string expectedHeadSha, IReadOnlyList<RepositoryChange> changes, string message, CancellationToken ct)
        {
            Calls.Add("commit " + branch);
            if (Heads[branch] != expectedHeadSha) throw new RepositoryWriterException("REPOSITORY_CONFLICT");
            Heads[branch] = NewSha; Commits[NewSha] = new CommitInfo(NewSha, [expectedHeadSha], message); return Task.FromResult(NewSha);
        }
        public Task<PullRequestRef?> FindOpenPullRequestAsync(string repo, string head, CancellationToken ct) => Task.FromResult(Open);
        public Task<PullRequestRef> OpenPullRequestAsync(string repo, string head, string baseBranch, string title, string body, CancellationToken ct)
        {
            Calls.Add("pr " + head + "->" + baseBranch);
            Open = new PullRequestRef(901, "https://github.com/" + repo + "/pull/901", Heads[head], baseBranch, body);
            return Task.FromResult(Open);
        }
    }

    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();
    private static string CommitArgs(string key, string message = "Fix doc", string expected = "") =>
        $$"""{"repo":"{{Repo}}","branch":"gemini/doc-fix","expected_head_sha":"{{(expected == "" ? Base : expected)}}","message":"{{message}}","idempotency_key":"{{key}}","files":[{"path":"docs/a.md","content":"new","expected_blob_sha":"{{BlobA}}"},{"path":"docs/b.md","content":"added","expected_blob_sha":null}]}""";
    private static string PrArgs(string key, string expected, string title = "Fix doc") =>
        $$"""{"repo":"{{Repo}}","head":"gemini/doc-fix","expected_head_sha":"{{expected}}","base":"main","title":"{{title}}","body":"Harmless change","idempotency_key":"{{key}}"}""";
    private static (string, string) Pair(GeminiExecutionTools.Outcome o) => (o.Status, o.Reason);

    [Theory]
    [InlineData("Bliss.Api/Operations/X.cs", true)]
    [InlineData("docs/readme.md", true)]
    [InlineData(".github/workflows/deploy.yml", false)]
    [InlineData("../etc/passwd", false)]
    [InlineData("/abs/path", false)]
    [InlineData("config/.env.production", false)]
    [InlineData("certs/server.pem", false)]
    [InlineData("secrets/token.txt", false)]
    [InlineData("a//b", false)]
    public void Paths_exclude_workflows_secrets_and_traversal(string path, bool allowed) =>
        Assert.Equal(allowed, GeminiExecutionTools.AllowedPath(path));

    [Fact]
    public async Task Commits_replay_only_the_exact_request_and_pull_requests_are_never_claimed_unless_ours()
    {
        var w = new FakeWriter();
        w.Files[(Base, "docs/a.md")] = new("docs/a.md", BlobA, "old");
        var tools = new GeminiExecutionTools(w, "owner-sub");

        Assert.Equal(("OK", ""), Pair(await tools.CallAsync(GeminiExecutionTools.CreateBranch,
            J($$"""{"repo":"{{Repo}}","branch":"gemini/doc-fix","base_sha":"{{Base}}","idempotency_key":"key-0001"}"""), default)));
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.CreateBranch,
            J($$"""{"repo":"{{Repo}}","branch":"main","base_sha":"{{Base}}","idempotency_key":"key-0001"}"""), default)).Reason);

        // Injected trailers and wrong blob SHAs are refused before any write.
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.CommitFiles,
            J(CommitArgs("key-0002", "Fix\\nGemini-Idempotency-Key: key-9999")), default)).Reason);
        Assert.Equal("FILE_SHA_MISMATCH", (await tools.CallAsync(GeminiExecutionTools.CommitFiles,
            J(CommitArgs("key-0002").Replace(BlobA, new string('d', 40))), default)).Reason);
        Assert.DoesNotContain("commit gemini/doc-fix", w.Calls);

        var commit = await tools.CallAsync(GeminiExecutionTools.CommitFiles, J(CommitArgs("key-0002")), default);
        Assert.Equal(("OK", NewSha), (commit.Status, commit.Data!["commit_sha"]!.GetValue<string>()));
        var digest = commit.Data!["request_sha256"]!.GetValue<string>();
        Assert.Contains("Gemini-Request-Sha256: " + digest, w.Commits[NewSha].Message);
        // Same key + identical request replays; same key + changed message is refused; another key: head moved.
        Assert.Equal("REPLAY_COMMIT_EXISTS", (await tools.CallAsync(GeminiExecutionTools.CommitFiles, J(CommitArgs("key-0002")), default)).Reason);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await tools.CallAsync(GeminiExecutionTools.CommitFiles, J(CommitArgs("key-0002", "Other")), default)).Reason);
        Assert.Equal("BRANCH_HEAD_MOVED", (await tools.CallAsync(GeminiExecutionTools.CommitFiles, J(CommitArgs("key-0003")), default)).Reason);
        // A trailer match on a commit with another parent is not a replay.
        var original = w.Commits[NewSha];
        w.Commits[NewSha] = original with { Parents = [new string('e', 40)] };
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await tools.CallAsync(GeminiExecutionTools.CommitFiles, J(CommitArgs("key-0002")), default)).Reason);
        w.Commits[NewSha] = original;
        Assert.Single(w.Calls, c => c == "commit gemini/doc-fix");

        // Pull request: base must be the repository's target; stale head refused; exact replay only.
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.OpenPullRequest,
            J(PrArgs("key-0005", NewSha).Replace("\"base\":\"main\"", "\"base\":\"codex/alpha-504-productivity\"")), default)).Reason);
        Assert.Equal("BRANCH_HEAD_MOVED", (await tools.CallAsync(GeminiExecutionTools.OpenPullRequest, J(PrArgs("key-0005", Base)), default)).Reason);
        var pr = await tools.CallAsync(GeminiExecutionTools.OpenPullRequest, J(PrArgs("key-0005", NewSha)), default);
        Assert.Equal(("OK", 901, false), (pr.Status, pr.Data!["number"]!.GetValue<int>(), pr.Data!["merged"]!.GetValue<bool>()));
        Assert.Contains("pr gemini/doc-fix->main", w.Calls);
        Assert.Equal("REPLAY_PULL_REQUEST_EXISTS", (await tools.CallAsync(GeminiExecutionTools.OpenPullRequest, J(PrArgs("key-0005", NewSha)), default)).Reason);
        Assert.Equal("PRE_EXISTING_PULL_REQUEST", (await tools.CallAsync(GeminiExecutionTools.OpenPullRequest, J(PrArgs("key-0005", NewSha, "Other title")), default)).Reason);
        Assert.Single(w.Calls, c => c.StartsWith("pr ", StringComparison.Ordinal));

        // Aggregate content bound and repository allowlist.
        var big = new string('x', GeminiExecutionTools.MaxTotalContentBytes + 1);
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.CommitFiles,
            J(CommitArgs("key-0006", expected: NewSha).Replace("\"content\":\"new\"", "\"content\":\"" + big + "\"")), default)).Reason);
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.ReadFile,
            J($$"""{"repo":"other/repo","path":"docs/a.md","ref":"{{Base}}"}"""), default)).Reason);
    }

    private sealed class Handler(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Last = request; return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") }); }
    }

    private static IConfiguration Relay(bool enabled = true) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        [FactoryRepositoryWriter.EnabledKey] = enabled ? "true" : "false", ["FACTORY_CHANNEL_TOKEN_BLISS"] = new string('f', 64)
    }).Build();
    private static string Envelope(string op, string status, string data) =>
        $$"""{"schema":"alpha.engineering-execution/v1","op":"{{op}}","status":"{{status}}","reason":"","data":{{data}}}""";

    [Fact]
    public async Task Relay_client_fails_closed_and_accepts_only_regular_utf8_files()
    {
        Assert.False(FactoryRepositoryWriter.Configured(Relay(false)));
        Assert.Equal("EXECUTION_RELAY_NOT_CONFIGURED", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            new FactoryRepositoryWriter(Relay(false)).BranchHeadAsync(Repo, "gemini/x-y-z", default))).Reason);
        foreach (var (code, reason) in new[] { (HttpStatusCode.NotFound, "EXECUTION_RELAY_NOT_DEPLOYED"), (HttpStatusCode.Forbidden, "EXECUTION_RELAY_ACCESS_DENIED"),
                     (HttpStatusCode.BadGateway, "EXECUTION_RELAY_HTTP_502") })
            Assert.Equal(reason, (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
                new FactoryRepositoryWriter(Relay(), new Handler(code, "{}")).BranchHeadAsync(Repo, "gemini/x-y-z", default))).Reason);

        var handler = new Handler(HttpStatusCode.OK, Envelope("read_file", "OK", $$"""{"type":"symlink","encoding":"utf-8","path":"docs/a.md","blob_sha":"{{BlobA}}","content":"x"}"""));
        Assert.Equal("FILE_NOT_REGULAR_UTF8", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            new FactoryRepositoryWriter(Relay(), handler).ReadFileAsync(Repo, "docs/a.md", Base, default))).Reason);
        Assert.Equal("https://alpha-hf-factory-engine-staging.up.railway.app/owner/engineering-execution/read_file", handler.Last!.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", handler.Last.Headers.Authorization!.Scheme);
        var file = await new FactoryRepositoryWriter(Relay(), new Handler(HttpStatusCode.OK,
            Envelope("read_file", "OK", $$"""{"type":"file","encoding":"utf-8","path":"docs/a.md","blob_sha":"{{BlobA}}","content":"old"}"""))).ReadFileAsync(Repo, "docs/a.md", Base, default);
        Assert.Equal(("old", BlobA), (file!.Content, file.BlobSha));
        Assert.Null(await new FactoryRepositoryWriter(Relay(), new Handler(HttpStatusCode.OK, Envelope("read_file", "NOT_FOUND", "null")))
            .ReadFileAsync(Repo, "docs/missing.md", Base, default));
        Assert.Equal("REPOSITORY_PERMISSION_DENIED", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            new FactoryRepositoryWriter(Relay(), new Handler(HttpStatusCode.OK, Envelope("branch_head", "FORBIDDEN", "null"))).BranchHeadAsync(Repo, "gemini/x-y-z", default))).Reason);
        // A response for another operation is never trusted.
        Assert.Equal("EXECUTION_RELAY_RESPONSE_INVALID", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            new FactoryRepositoryWriter(Relay(), new Handler(HttpStatusCode.OK, Envelope("read_file", "OK", $$"""{"head_sha":"{{Base}}"}"""))).BranchHeadAsync(Repo, "gemini/x-y-z", default))).Reason);
        // Commit must report the expected parent (compare-and-swap, never forced).
        Assert.Equal("EXECUTION_RELAY_RESPONSE_INVALID", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            new FactoryRepositoryWriter(Relay(), new Handler(HttpStatusCode.OK, Envelope("commit_files", "OK", $$"""{"commit_sha":"{{NewSha}}","parent_sha":"{{BlobA}}"}""")))
                .CommitFilesAsync(Repo, "gemini/x-y-z", Base, [new("docs/a.md", "x", BlobA)], "m", default))).Reason);
    }

    [Fact]
    public async Task Mcp_enforces_the_grant_per_operation()
    {
        var inspection = GeminiInspectionTools.WithExistingReaders(new ConfigurationBuilder().Build());
        var list = JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        static string[] Names(JsonObject r) => r["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToArray();
        // Read-only grant (legacy default): inspection only; execution not listed or callable.
        Assert.Equal(GeminiInspectionTools.Names, Names((await GeminiMcpServer.HandleAsync(list, inspection, default))!));
        var call = JsonNode.Parse("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"create_branch","arguments":{}}}""");
        Assert.Equal(-32602, (await GeminiMcpServer.HandleAsync(call, inspection, default))!["error"]!["code"]!.GetValue<int>());
        // Execution-only grant: execution tools only; inspection is neither listed nor callable.
        var execution = new GeminiExecutionTools(new FakeWriter(), "owner-sub");
        Assert.Equal(GeminiExecutionTools.Names, Names((await GeminiMcpServer.HandleAsync(list, inspection, default, execution, inspectionAllowed: false))!));
        var inspect = JsonNode.Parse("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"mission_control_status"}}""");
        Assert.Equal(-32602, (await GeminiMcpServer.HandleAsync(inspect, inspection, default, execution, inspectionAllowed: false))!["error"]!["code"]!.GetValue<int>());
        // Combined grant: both; annotations accurate; initialize describes the actual tools.
        var both = (await GeminiMcpServer.HandleAsync(list, inspection, default, execution))!["result"]!["tools"]!.AsArray();
        Assert.Equal(GeminiInspectionTools.Names.Count + GeminiExecutionTools.Names.Count, both.Count);
        Assert.False(both.Single(t => t!["name"]!.GetValue<string>() == "commit_files")!["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        var init = JsonNode.Parse("""{"jsonrpc":"2.0","id":4,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        Assert.Contains("never merge", (await GeminiMcpServer.HandleAsync(init, inspection, default, execution))!["result"]!["instructions"]!.GetValue<string>());
        Assert.DoesNotContain("Repository tools", (await GeminiMcpServer.HandleAsync(init, inspection, default))!["result"]!["instructions"]!.GetValue<string>());
    }
}
