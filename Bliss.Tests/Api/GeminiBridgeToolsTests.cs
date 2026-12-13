using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// AGM-GEMINI-BRIDGE-018 (#575 7672722499): branch-head resolution and bridge-thread connectivity tools.
// In-memory writer and a fake relay handler only; not evidence of a live GitHub read/write or a deployed relay op.
public sealed class GeminiBridgeToolsTests
{
    private const string Factory = "Alpha-Galaxy/alpha-shipping-yard-test", Bliss = "Coxskull/Bliss_Bot_Chapel", Owner = "owner-sub";
    private static readonly string Head = new('d', 40);

    private sealed class BridgeWriter : IGeminiRepositoryWriter
    {
        public readonly List<(string Op, JsonObject Args)> Calls = new();
        public JsonObject? Next = new() { ["ok"] = true };
        public Task<RepositoryFile?> ReadFileAsync(string repo, string path, string gitRef, CancellationToken ct) => Task.FromResult<RepositoryFile?>(null);
        public Task<string?> BranchHeadAsync(string repo, string branch, CancellationToken ct) =>
            Task.FromResult(branch is "main" or "gemini/bridge-check" ? Head : null);
        public Task<CommitInfo?> CommitAsync(string repo, string sha, CancellationToken ct) => Task.FromResult<CommitInfo?>(null);
        public Task CreateBranchAsync(string repo, string branch, string baseSha, CancellationToken ct) => throw new InvalidOperationException();
        public Task<string> CommitFilesAsync(string repo, string branch, string expectedHeadSha, IReadOnlyList<RepositoryChange> changes, string message, CancellationToken ct) => throw new InvalidOperationException();
        public Task<PullRequestRef?> FindOpenPullRequestAsync(string repo, string head, CancellationToken ct) => Task.FromResult<PullRequestRef?>(null);
        public Task<PullRequestRef> OpenPullRequestAsync(string repo, string head, string expectedHeadSha, string baseBranch, string title, string body, CancellationToken ct) => throw new InvalidOperationException();
        public Task<JsonObject?> BridgeIssueAsync(string op, JsonObject args, CancellationToken ct)
        { Calls.Add((op, (JsonObject)args.DeepClone())); return Task.FromResult(Next?.DeepClone() as JsonObject); }
    }

    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();
    private static (string, string) Pair(GeminiExecutionTools.Outcome o) => (o.Status, o.Reason);

    [Fact]
    public async Task Branch_head_resolves_review_targets_and_work_branches_only()
    {
        var tools = new GeminiExecutionTools(new BridgeWriter(), Owner);
        var main = await tools.CallAsync(GeminiExecutionTools.BranchHead, J($$"""{"repo":"{{Bliss}}","branch":"main"}"""), default);
        Assert.Equal(("OK", ""), Pair(main));
        Assert.Equal(Head, main.Data!["head_sha"]!.GetValue<string>());
        Assert.Equal(("OK", ""), Pair(await tools.CallAsync(GeminiExecutionTools.BranchHead, J($$"""{"repo":"{{Bliss}}","branch":"gemini/bridge-check"}"""), default)));
        Assert.Equal(("UNAVAILABLE", "BRANCH_NOT_FOUND"), Pair(await tools.CallAsync(GeminiExecutionTools.BranchHead, J($$"""{"repo":"{{Bliss}}","branch":"gemini/missing-one"}"""), default)));
        foreach (var branch in new[] { "release/agm-visual-010-production", "claude/x", "factory/agm016-integrated-bridge" })
            Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.BranchHead,
                J($$"""{"repo":"{{Bliss}}","branch":"{{branch}}"}"""), default)).Reason);
    }

    [Fact]
    public async Task Bridge_reads_are_limited_to_the_allowlisted_threads_and_marked_untrusted()
    {
        var w = new BridgeWriter();
        var tools = new GeminiExecutionTools(w, Owner);
        var read = await tools.CallAsync(GeminiExecutionTools.BridgeIssueRead, J($$"""{"repo":"{{Factory}}","issue":383}"""), default);
        Assert.Equal(("OK", ""), Pair(read));
        Assert.True(read.Data!["untrusted"]!.GetValue<bool>());
        Assert.Equal(("OK", ""), Pair(await tools.CallAsync(GeminiExecutionTools.BridgeIssueComments,
            J($$"""{"repo":"{{Factory}}","issue":575,"since":"2026-12-13T12:00:00Z","page":1}"""), default)));
        Assert.Equal(("OK", ""), Pair(await tools.CallAsync(GeminiExecutionTools.BridgeIssueCommentRead,
            J($$"""{"repo":"{{Bliss}}","issue":575,"comment_id":7672722499}"""), default)));
        Assert.Equal(new[] { "issue_get", "issue_comments", "issue_comment_get" }, w.Calls.Select(c => c.Op).ToArray());
        Assert.Equal(7672722499L, w.Calls[2].Args["comment_id"]!.GetValue<long>());
        foreach (var args in new[]
        {
            $$"""{"repo":"{{Factory}}","issue":600}""", $$"""{"repo":"{{Bliss}}","issue":383}""", $$"""{"repo":"{{Factory}}","issue":"383"}""",
            $$"""{"repo":"{{Factory}}","issue":383.5}""", $$"""{"repo":"Other/repo","issue":383}""", $$"""{"repo":"{{Factory}}","issue":383,"extra":1}"""
        })
            Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.BridgeIssueRead, J(args), default)).Reason);
        foreach (var args in new[]
        {
            $$"""{"repo":"{{Factory}}","issue":575,"since":"yesterday","page":1}""",
            $$"""{"repo":"{{Factory}}","issue":575,"since":"2026-12-13T12:00:00Z","page":11}"""
        })
            Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.BridgeIssueComments, J(args), default)).Reason);
        Assert.Equal(3, w.Calls.Count);
        w.Next = null;
        Assert.Equal(("UNAVAILABLE", "BRIDGE_ITEM_NOT_FOUND"), Pair(await tools.CallAsync(GeminiExecutionTools.BridgeIssueCommentRead,
            J($$"""{"repo":"{{Bliss}}","issue":575,"comment_id":1}"""), default)));
    }

    [Theory]
    [InlineData("ping @alpha7auto please", "COMMENT_MENTION_REFUSED")]
    [InlineData("token ghp_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "COMMENT_SECRET_PATTERN_REFUSED")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----", "COMMENT_SECRET_PATTERN_REFUSED")]
    [InlineData("<!-- gemini-bridge-idempotency key=x -->", "COMMENT_MARKER_RESERVED")]
    [InlineData("   ", "COMMENT_BODY_INVALID")]
    public async Task Comment_create_refuses_mentions_secrets_and_markers_before_any_relay_call(string body, string reason)
    {
        Assert.Equal(reason, GeminiExecutionTools.BridgeCommentRefusal(body));
        var w = new BridgeWriter();
        var args = new JsonObject { ["repo"] = Factory, ["issue"] = 575, ["body"] = body, ["idempotency_key"] = "gemini-018-check" };
        Assert.Equal(("FORBIDDEN", reason), Pair(await new GeminiExecutionTools(w, Owner).CallAsync(GeminiExecutionTools.BridgeIssueCommentCreate, args, default)));
        Assert.Empty(w.Calls);
    }

    [Fact]
    public async Task Comment_create_appends_attribution_and_reports_replay()
    {
        Assert.Null(GeminiExecutionTools.BridgeCommentRefusal("email ops@example.com, see `@decorator`"));
        var w = new BridgeWriter { Next = new JsonObject { ["comment_id"] = 42, ["replay"] = true } };
        var outcome = await new GeminiExecutionTools(w, Owner).CallAsync(GeminiExecutionTools.BridgeIssueCommentCreate,
            J($$"""{"repo":"{{Factory}}","issue":383,"body":"Gemini connectivity receipt.","idempotency_key":"gemini-018-check"}"""), default);
        Assert.Equal(("OK", "REPLAY_COMMENT_EXISTS"), Pair(outcome));
        var sent = w.Calls.Single();
        Assert.Equal("issue_comment_create", sent.Op);
        Assert.Equal("Gemini connectivity receipt." + GeminiExecutionTools.BridgeAttribution, sent.Args["body"]!.GetValue<string>());
        Assert.Equal("gemini-018-check", sent.Args["idempotency_key"]!.GetValue<string>());
    }

    [Fact]
    public async Task Checks_use_the_relay_and_refuse_caller_supplied_refs()
    {
        var w = new BridgeWriter();
        var tools = new GeminiExecutionTools(w, Owner);
        var args = new JsonObject { ["repo"] = Factory, ["pull"] = 600 };
        var result = await tools.CallAsync(GeminiExecutionTools.BridgeChecks, args, default);
        Assert.Equal("OK", result.Status);
        Assert.True(result.Data!["untrusted"]!.GetValue<bool>());
        args["ref"] = "main";
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", (await tools.CallAsync(GeminiExecutionTools.BridgeChecks, args, default)).Reason);
        Assert.Equal("pull_checks", Assert.Single(w.Calls).Op);
    }

    private sealed class Relay(string op, string status, string data, string reason = "") : HttpMessageHandler
    {
        public JsonObject? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var raw = await request.Content!.ReadAsByteArrayAsync(ct);
            Body = JsonNode.Parse(raw)!.AsObject();
            static string H(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
            var envelope = new JsonObject
            {
                ["schema"] = "alpha.engineering-execution/v1", ["op"] = op, ["status"] = status, ["reason"] = reason, ["data"] = JsonNode.Parse(data),
                ["correlation_id"] = Body["correlation_id"]!.GetValue<string>(), ["actor_sha256"] = H(Encoding.UTF8.GetBytes(Body["actor"]!.GetValue<string>())),
                ["request_sha256"] = H(raw)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(envelope.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private static FactoryRepositoryWriter RelayWriter(Relay relay) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        [FactoryRepositoryWriter.EnabledKey] = "true", [FactoryRepositoryWriter.TokenKey] = new string('e', 64),
        ["FACTORY_CHANNEL_TOKEN_BLISS"] = new string('f', 64), ["Runtime:GeminiMcp:OwnerSubject"] = Owner
    }).Build(), Owner, relay);

    [Fact]
    public async Task Relay_client_sends_only_the_allowed_bridge_ops_with_actor_and_maps_key_reuse()
    {
        var relay = new Relay("issue_get", "OK", """{"issue":383,"title":"Bridge"}""");
        var data = await RelayWriter(relay).BridgeIssueAsync("issue_get", new JsonObject { ["repo"] = Factory, ["issue"] = 383 }, default);
        Assert.Equal("Bridge", data!["title"]!.GetValue<string>());
        Assert.Equal(Owner, relay.Body!["actor"]!.GetValue<string>());
        Assert.Equal(383, relay.Body["issue"]!.GetValue<int>());
        Assert.Equal("BRIDGE_OPERATION_REFUSED", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            RelayWriter(relay).BridgeIssueAsync("issue_edit", new JsonObject(), default))).Reason);
        Assert.Equal("BRIDGE_COMMENT_REFUSED_USE_NEW_KEY", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            RelayWriter(new Relay("issue_comment_create", "FORBIDDEN", "null", "BRIDGE_COMMENT_REFUSED_USE_NEW_KEY"))
                .BridgeIssueAsync("issue_comment_create", new JsonObject { ["repo"] = Factory }, default))).Reason);
        Assert.Equal("REPOSITORY_PERMISSION_DENIED", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            RelayWriter(new Relay("issue_get", "FORBIDDEN", "null", "SOMETHING_ELSE"))
                .BridgeIssueAsync("issue_get", new JsonObject { ["repo"] = Factory }, default))).Reason);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await Assert.ThrowsAsync<RepositoryWriterException>(() =>
            RelayWriter(new Relay("issue_comment_create", "CONFLICT", "null", "IDEMPOTENCY_KEY_REUSED"))
                .BridgeIssueAsync("issue_comment_create", new JsonObject { ["repo"] = Factory }, default))).Reason);
    }
}
