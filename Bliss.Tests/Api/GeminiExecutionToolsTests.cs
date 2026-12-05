using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// In-memory writer only: no GitHub call, credential or repository change.
public sealed class GeminiExecutionToolsTests
{
    private const string Repo = "Coxskull/Bliss_Bot_Chapel";
    private static readonly string Base = new('a', 40), BlobA = new('b', 40);

    private sealed class FakeWriter : IGeminiRepositoryWriter
    {
        public readonly Dictionary<string, string> Heads = new();
        public readonly Dictionary<string, string> Messages = new();
        public readonly Dictionary<(string Ref, string Path), RepositoryFile> Files = new();
        public readonly List<string> Calls = new();
        public PullRequestRef? Open;
        public Task<RepositoryFile?> ReadFileAsync(string repo, string path, string gitRef, CancellationToken ct)
        { Calls.Add("read " + path); return Task.FromResult(Files.TryGetValue((gitRef, path), out var f) ? f : null); }
        public Task<string?> BranchHeadAsync(string repo, string branch, CancellationToken ct) =>
            Task.FromResult(Heads.TryGetValue(branch, out var h) ? h : null);
        public Task<string?> CommitMessageAsync(string repo, string sha, CancellationToken ct) =>
            Task.FromResult(Messages.TryGetValue(sha, out var m) ? m : null);
        public Task CreateBranchAsync(string repo, string branch, string baseSha, CancellationToken ct)
        { Calls.Add("branch " + branch); Heads[branch] = baseSha; return Task.CompletedTask; }
        public Task<string> CommitFilesAsync(string repo, string branch, string expectedHeadSha, IReadOnlyList<RepositoryChange> changes, string message, CancellationToken ct)
        {
            Calls.Add("commit " + branch);
            if (Heads[branch] != expectedHeadSha) throw new InvalidOperationException("moved");
            var sha = new string('c', 40); Heads[branch] = sha; Messages[sha] = message; return Task.FromResult(sha);
        }
        public Task<PullRequestRef?> FindOpenPullRequestAsync(string repo, string head, CancellationToken ct) => Task.FromResult(Open);
        public Task<PullRequestRef> OpenPullRequestAsync(string repo, string head, string baseBranch, string title, string body, CancellationToken ct)
        {
            Calls.Add("pr " + head + "->" + baseBranch);
            Open = new PullRequestRef(901, "https://github.com/" + repo + "/pull/901", Heads[head]);
            return Task.FromResult(Open);
        }
    }

    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();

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

    [Theory]
    [InlineData("gemini/fix-typo", true)]
    [InlineData("main", false)]
    [InlineData("gemini/Main", false)]
    [InlineData("feature/x", false)]
    [InlineData("gemini/", false)]
    public void Only_gemini_branches(string branch, bool allowed) => Assert.Equal(allowed, GeminiExecutionTools.AllowedBranch(branch));

    [Fact]
    public async Task Branch_commit_and_pull_request_are_exact_idempotent_and_never_touch_main()
    {
        var w = new FakeWriter();
        w.Files[(Base, "docs/a.md")] = new("docs/a.md", BlobA, "old");
        var tools = new GeminiExecutionTools(w, "owner-sub");

        var branch = await tools.CallAsync(GeminiExecutionTools.CreateBranch,
            J($$"""{"repo":"{{Repo}}","branch":"gemini/doc-fix","base_sha":"{{Base}}","idempotency_key":"key-0001"}"""), default);
        Assert.Equal(("OK", ""), (branch.Status, branch.Reason));
        var replay = await tools.CallAsync(GeminiExecutionTools.CreateBranch,
            J($$"""{"repo":"{{Repo}}","branch":"gemini/doc-fix","base_sha":"{{Base}}","idempotency_key":"key-0001"}"""), default);
        Assert.Equal("REPLAY_BRANCH_EXISTS_AT_BASE", replay.Reason);
        Assert.Equal("FORBIDDEN", (await tools.CallAsync(GeminiExecutionTools.CreateBranch,
            J($$"""{"repo":"{{Repo}}","branch":"main","base_sha":"{{Base}}","idempotency_key":"key-0001"}"""), default)).Status);

        // Wrong expected blob is refused before any write.
        var mismatch = await tools.CallAsync(GeminiExecutionTools.CommitFiles, J($$"""{"repo":"{{Repo}}","branch":"gemini/doc-fix","expected_head_sha":"{{Base}}","message":"Fix doc","idempotency_key":"key-0002", "files":[{"path":"docs/a.md","content":"new","expected_blob_sha":"{{new string('d', 40)}}"}]}"""), default);
        Assert.Equal("FILE_SHA_MISMATCH", mismatch.Reason);
        Assert.DoesNotContain("commit gemini/doc-fix", w.Calls);
        // Creating a file that already exists needs its blob SHA.
        Assert.Equal("FILE_SHA_MISMATCH", (await tools.CallAsync(GeminiExecutionTools.CommitFiles, J($$"""{"repo":"{{Repo}}","branch":"gemini/doc-fix","expected_head_sha":"{{Base}}","message":"Fix doc","idempotency_key":"key-0002", "files":[{"path":"docs/a.md","content":"new"}]}"""), default)).Reason);

        var commitArgs = $$"""{"repo":"{{Repo}}","branch":"gemini/doc-fix","expected_head_sha":"{{Base}}","message":"Fix doc","idempotency_key":"key-0002", "files":[{"path":"docs/a.md","content":"new","expected_blob_sha":"{{BlobA}}"},{"path":"docs/b.md","content":"added"}]}""";
        var commit = await tools.CallAsync(GeminiExecutionTools.CommitFiles, J(commitArgs), default);
        Assert.Equal(("OK", new string('c', 40)), (commit.Status, commit.Data!["commit_sha"]!.GetValue<string>()));
        Assert.EndsWith("Gemini-Idempotency-Key: key-0002", w.Messages[new string('c', 40)]);
        // Retry of the same key after success replays; another key against a moved head is refused.
        Assert.Equal("REPLAY_COMMIT_EXISTS", (await tools.CallAsync(GeminiExecutionTools.CommitFiles, J(commitArgs), default)).Reason);
        Assert.Equal("BRANCH_HEAD_MOVED", (await tools.CallAsync(GeminiExecutionTools.CommitFiles, J(commitArgs.Replace("key-0002", "key-0003")), default)).Reason);
        Assert.Single(w.Calls, c => c == "commit gemini/doc-fix");

        // Forbidden paths never reach the writer.
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.CommitFiles, J($$"""{"repo":"{{Repo}}","branch":"gemini/doc-fix","expected_head_sha":"{{new string('c', 40)}}","message":"x","idempotency_key":"key-0004", "files":[{"path":".github/workflows/x.yml","content":"on: push"}]}"""), default)).Reason);

        var pr = await tools.CallAsync(GeminiExecutionTools.OpenPullRequest,
            J($$"""{"repo":"{{Repo}}","head":"gemini/doc-fix","title":"Fix doc","body":"Harmless change","idempotency_key":"key-0005"}"""), default);
        Assert.Equal(("OK", 901, false), (pr.Status, pr.Data!["number"]!.GetValue<int>(), pr.Data!["merged"]!.GetValue<bool>()));
        Assert.Contains("pr gemini/doc-fix->main", w.Calls);
        Assert.Equal("REPLAY_PULL_REQUEST_EXISTS", (await tools.CallAsync(GeminiExecutionTools.OpenPullRequest,
            J($$"""{"repo":"{{Repo}}","head":"gemini/doc-fix","title":"Fix doc","body":"Harmless change","idempotency_key":"key-0005"}"""), default)).Reason);
        Assert.Single(w.Calls, c => c.StartsWith("pr ", StringComparison.Ordinal));

        // Unallowlisted repository and extra arguments are refused.
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.ReadFile,
            J($$"""{"repo":"other/repo","path":"docs/a.md","ref":"{{Base}}"}"""), default)).Reason);
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.ReadFile,
            J($$"""{"repo":"{{Repo}}","path":"docs/a.md","ref":"{{Base}}","token":"x"}"""), default)).Reason);
        var read = await tools.CallAsync(GeminiExecutionTools.ReadFile, J($$"""{"repo":"{{Repo}}","path":"docs/a.md","ref":"{{Base}}"}"""), default);
        Assert.Equal(("OK", "old", true), (read.Status, read.Data!["content"]!.GetValue<string>(), read.Data!["untrusted"]!.GetValue<bool>()));
        Assert.Matches("^[0-9a-f]{64}$", read.ReceiptSha256);
    }

    [Fact]
    public async Task Mcp_lists_and_routes_execution_tools_only_when_bound()
    {
        var inspection = GeminiInspectionTools.WithExistingReaders(new ConfigurationBuilder().Build());
        var list = JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        var readOnly = (await GeminiMcpServer.HandleAsync(list, inspection, default))!["result"]!["tools"]!.AsArray();
        Assert.DoesNotContain(readOnly, t => GeminiExecutionTools.Names.Contains(t!["name"]!.GetValue<string>()));
        var call = JsonNode.Parse("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"create_branch","arguments":{}}}""");
        Assert.Equal(-32602, (await GeminiMcpServer.HandleAsync(call, inspection, default))!["error"]!["code"]!.GetValue<int>());

        var execution = new GeminiExecutionTools(new FakeWriter(), "owner-sub");
        var withExecution = (await GeminiMcpServer.HandleAsync(list, inspection, default, execution))!["result"]!["tools"]!.AsArray();
        Assert.Equal(GeminiInspectionTools.Names.Count + GeminiExecutionTools.Names.Count, withExecution.Count);
        var commit = withExecution.Single(t => t!["name"]!.GetValue<string>() == "commit_files")!;
        Assert.False(commit["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(commit["annotations"]!["destructiveHint"]!.GetValue<bool>());
        var refused = (await GeminiMcpServer.HandleAsync(call, inspection, default, execution))!["result"]!;
        Assert.True(refused["isError"]!.GetValue<bool>());
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", refused["structuredContent"]!["reason"]!.GetValue<string>());
    }
}
