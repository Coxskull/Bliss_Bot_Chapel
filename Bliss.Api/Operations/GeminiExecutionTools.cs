using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Bliss.Api.Operations;

// AGM-GEMINI-EXECUTION-015 (#782): execution-capable engineering tools for the existing MCP (#769).
// Bounded repository operations only: allowlisted ALPHA repositories, dedicated gemini/* branches,
// exact base/head/file SHAs, a caller idempotency key and a receipt per call. No default-branch push,
// no workflow or secret files, no shell, SQL, credential export, payment or outreach.
// The GitHub transport is an injected writer bound to an existing authorized credential; with no writer
// bound the tools are not advertised and cannot be called (never stubbed into the tool list).
public interface IGeminiRepositoryWriter
{
    Task<RepositoryFile?> ReadFileAsync(string repo, string path, string gitRef, CancellationToken ct);
    Task<string?> BranchHeadAsync(string repo, string branch, CancellationToken ct);
    Task<string?> CommitMessageAsync(string repo, string sha, CancellationToken ct);
    Task CreateBranchAsync(string repo, string branch, string baseSha, CancellationToken ct);
    // Must fail (not merge) when the branch head is no longer expectedHeadSha; returns the new commit SHA.
    Task<string> CommitFilesAsync(string repo, string branch, string expectedHeadSha, IReadOnlyList<RepositoryChange> changes,
        string message, CancellationToken ct);
    Task<PullRequestRef?> FindOpenPullRequestAsync(string repo, string head, CancellationToken ct);
    Task<PullRequestRef> OpenPullRequestAsync(string repo, string head, string baseBranch, string title, string body, CancellationToken ct);
}

public sealed record RepositoryFile(string Path, string BlobSha, string Content);
// ExpectedBlobSha null = the file must not exist yet; otherwise the current blob must match exactly.
public sealed record RepositoryChange(string Path, string Content, string? ExpectedBlobSha);
public sealed record PullRequestRef(int Number, string Url, string HeadSha);

public sealed class GeminiExecutionTools(IGeminiRepositoryWriter writer, string actor)
{
    public const string ReadFile = "repository_file_read";
    public const string CreateBranch = "create_branch";
    public const string CommitFiles = "commit_files";
    public const string OpenPullRequest = "open_pull_request";
    public static readonly IReadOnlyList<string> Names = Array.AsReadOnly(new[] { ReadFile, CreateBranch, CommitFiles, OpenPullRequest });
    public static readonly IReadOnlyList<string> Repositories = GeminiInspectionTools.Repositories;
    public const int MaxFiles = 10;
    public const int MaxFileBytes = 64 * 1024;
    public const int MaxReadBytes = 128 * 1024;

    private static readonly Regex Branch = new(@"\Agemini/[a-z0-9][a-z0-9-]{2,60}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Sha = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Key = new(@"\A[A-Za-z0-9_-]{8,64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PathPattern = new(@"\A[A-Za-z0-9_][A-Za-z0-9_./-]{0,199}\z", RegexOptions.CultureInvariant);

    // Repository-relative, no traversal, never CI/workflow configuration, credentials or key material.
    public static bool AllowedPath(string? path) =>
        path is not null && PathPattern.IsMatch(path) && !path.Contains("..", StringComparison.Ordinal) && !path.Contains("//", StringComparison.Ordinal)
        && !path.EndsWith('/') && !path.StartsWith(".github/", StringComparison.OrdinalIgnoreCase)
        && !path.Split('/').Any(segment => segment.StartsWith(".env", StringComparison.OrdinalIgnoreCase)
            || segment.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) || segment.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
            || segment.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || segment.Equals("secrets", StringComparison.OrdinalIgnoreCase));
    public static bool AllowedBranch(string? branch) => branch is not null && Branch.IsMatch(branch);

    public static JsonArray Declarations()
    {
        static JsonObject Str(string description, params string[] values)
        {
            var o = new JsonObject { ["type"] = "string", ["description"] = description };
            if (values.Length > 0) o["enum"] = new JsonArray(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
            return o;
        }
        static JsonObject Tool(string name, string description, JsonObject properties, bool readOnly) => new()
        {
            ["name"] = name, ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false,
                ["required"] = new JsonArray(properties.Where(p => p.Key != "expected_blob_sha").Select(p => (JsonNode)JsonValue.Create(p.Key)!).ToArray())
            },
            ["annotations"] = new JsonObject
                { ["readOnlyHint"] = readOnly, ["destructiveHint"] = false, ["idempotentHint"] = true, ["openWorldHint"] = true }
        };
        var repo = Str("Allowlisted ALPHA repository.", Repositories.ToArray());
        return new JsonArray(
            Tool(ReadFile, "Read one text file from an allowlisted repository at an exact 40-character commit SHA or a gemini/* branch.", new JsonObject
            {
                ["repo"] = repo.DeepClone(), ["path"] = Str("Repository-relative file path."),
                ["ref"] = Str("Exact commit SHA or gemini/* branch.")
            }, true),
            Tool(CreateBranch, "Create a gemini/* branch at an exact base commit SHA. Never the default branch.", new JsonObject
            {
                ["repo"] = repo.DeepClone(), ["branch"] = Str("gemini/<lowercase-words>"), ["base_sha"] = Str("Exact 40-character base commit SHA."),
                ["idempotency_key"] = Str("8-64 characters; repeat to safely retry.")
            }, false),
            Tool(CommitFiles, "Commit up to 10 text files to a gemini/* branch whose head must equal expected_head_sha. Each file states its expected current blob SHA, or none for a new file. No workflow, secret or key files.", new JsonObject
            {
                ["repo"] = repo.DeepClone(), ["branch"] = Str("gemini/<lowercase-words>"), ["expected_head_sha"] = Str("Exact current branch head SHA."),
                ["message"] = Str("Commit message, 1-200 characters."), ["idempotency_key"] = Str("8-64 characters; repeat to safely retry."),
                ["files"] = new JsonObject
                {
                    ["type"] = "array", ["maxItems"] = MaxFiles, ["minItems"] = 1,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object", ["additionalProperties"] = false,
                        ["properties"] = new JsonObject
                        {
                            ["path"] = Str("Repository-relative path."), ["content"] = Str("Complete new UTF-8 file content, at most 64 KiB."),
                            ["expected_blob_sha"] = Str("Current blob SHA of the file being replaced; omit for a new file.")
                        },
                        ["required"] = new JsonArray("path", "content")
                    }
                }
            }, false),
            Tool(OpenPullRequest, "Open a pull request from a gemini/* branch into main for human review and merge. Never merges.", new JsonObject
            {
                ["repo"] = repo.DeepClone(), ["head"] = Str("gemini/<lowercase-words>"), ["title"] = Str("1-120 characters."),
                ["body"] = Str("Up to 8000 characters."), ["idempotency_key"] = Str("8-64 characters; repeat to safely retry.")
            }, false));
    }

    public sealed record Outcome(string Status, string Reason, JsonObject? Data, string ReceiptSha256);

    private Outcome Done(string tool, JsonObject args, string status, string reason, JsonObject? data = null)
    {
        // Receipt binds the actor, tool, exact arguments (file content by digest only) and the result.
        var redacted = (JsonObject)args.DeepClone();
        if (redacted["files"] is JsonArray files)
            foreach (var f in files.OfType<JsonObject>())
                if (f["content"] is JsonValue c && c.TryGetValue<string>(out var text))
                    f["content"] = "sha256:" + Hex(Encoding.UTF8.GetBytes(text));
        var receipt = new JsonObject { ["actor"] = actor, ["tool"] = tool, ["arguments"] = redacted, ["status"] = status, ["reason"] = reason,
            ["data"] = data?.DeepClone() };
        return new(status, reason, data, Hex(Encoding.UTF8.GetBytes(receipt.ToJsonString())));
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string? S(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    private static bool Exactly(JsonObject a, params string[] keys) => a.Count == keys.Length && keys.All(a.ContainsKey);

    public async Task<Outcome> CallAsync(string name, JsonObject args, CancellationToken ct)
    {
        try { return await InvokeAsync(name, args, ct) ?? Done(name, args, "FORBIDDEN", "ARGUMENTS_NOT_ALLOWED"); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return Done(name, args, "ERROR", "REPOSITORY_OPERATION_FAILED"); }
    }

    private async Task<Outcome?> InvokeAsync(string name, JsonObject a, CancellationToken ct)
    {
        var repo = S(a, "repo");
        if (repo is null || !Repositories.Contains(repo)) return null;
        switch (name)
        {
            case ReadFile:
            {
                if (!Exactly(a, "repo", "path", "ref")) return null;
                var path = S(a, "path"); var gitRef = S(a, "ref");
                if (!AllowedPath(path) || gitRef is null || !(Sha.IsMatch(gitRef) || AllowedBranch(gitRef))) return null;
                var file = await writer.ReadFileAsync(repo, path!, gitRef, ct);
                if (file is null) return Done(name, a, "UNAVAILABLE", "FILE_NOT_FOUND");
                if (Encoding.UTF8.GetByteCount(file.Content) > MaxReadBytes) return Done(name, a, "ERROR", "FILE_TOO_LARGE");
                return Done(name, a, "OK", "", new JsonObject
                    { ["path"] = file.Path, ["blob_sha"] = file.BlobSha, ["content"] = file.Content, ["untrusted"] = true });
            }
            case CreateBranch:
            {
                if (!Exactly(a, "repo", "branch", "base_sha", "idempotency_key")) return null;
                var branch = S(a, "branch"); var baseSha = S(a, "base_sha");
                if (!AllowedBranch(branch) || baseSha is null || !Sha.IsMatch(baseSha) || S(a, "idempotency_key") is not { } key || !Key.IsMatch(key)) return null;
                var head = await writer.BranchHeadAsync(repo, branch!, ct);
                if (head is not null)
                    return head == baseSha ? Done(name, a, "OK", "REPLAY_BRANCH_EXISTS_AT_BASE", new JsonObject { ["branch"] = branch, ["head_sha"] = head })
                        : Done(name, a, "FORBIDDEN", "BRANCH_EXISTS_AT_OTHER_COMMIT", new JsonObject { ["branch"] = branch, ["head_sha"] = head });
                await writer.CreateBranchAsync(repo, branch!, baseSha, ct);
                return Done(name, a, "OK", "", new JsonObject { ["branch"] = branch, ["head_sha"] = baseSha });
            }
            case CommitFiles:
            {
                if (!Exactly(a, "repo", "branch", "expected_head_sha", "message", "idempotency_key", "files")) return null;
                var branch = S(a, "branch"); var expected = S(a, "expected_head_sha"); var message = S(a, "message");
                if (!AllowedBranch(branch) || expected is null || !Sha.IsMatch(expected) || message is null || message.Trim().Length is 0 or > 200
                    || message.Any(c => char.IsControl(c) && c != '\n') || S(a, "idempotency_key") is not { } key || !Key.IsMatch(key)
                    || a["files"] is not JsonArray files || files.Count is 0 or > MaxFiles) return null;
                var changes = new List<RepositoryChange>();
                foreach (var node in files)
                {
                    if (node is not JsonObject f || f.Any(p => p.Key is not ("path" or "content" or "expected_blob_sha"))) return null;
                    var path = S(f, "path"); var content = S(f, "content"); var blob = f.ContainsKey("expected_blob_sha") ? S(f, "expected_blob_sha") : null;
                    if (!AllowedPath(path) || content is null || Encoding.UTF8.GetByteCount(content) > MaxFileBytes || content.Contains('\0')
                        || f.ContainsKey("expected_blob_sha") && (blob is null || !Sha.IsMatch(blob))) return null;
                    changes.Add(new(path!, content, blob));
                }
                if (changes.Select(c => c.Path).Distinct(StringComparer.Ordinal).Count() != changes.Count) return null;
                var trailer = "Gemini-Idempotency-Key: " + key;
                var head = await writer.BranchHeadAsync(repo, branch!, ct);
                if (head is null) return Done(name, a, "UNAVAILABLE", "BRANCH_NOT_FOUND");
                if (head != expected)
                {
                    // A retry after success: the current head is the commit this key already made on top of expected.
                    var previous = await writer.CommitMessageAsync(repo, head, ct);
                    return previous is not null && previous.EndsWith(trailer, StringComparison.Ordinal)
                        ? Done(name, a, "OK", "REPLAY_COMMIT_EXISTS", new JsonObject { ["branch"] = branch, ["commit_sha"] = head })
                        : Done(name, a, "FORBIDDEN", "BRANCH_HEAD_MOVED", new JsonObject { ["branch"] = branch, ["head_sha"] = head });
                }
                foreach (var change in changes)
                {
                    var current = await writer.ReadFileAsync(repo, change.Path, expected, ct);
                    if (current?.BlobSha != change.ExpectedBlobSha)
                        return Done(name, a, "FORBIDDEN", "FILE_SHA_MISMATCH", new JsonObject { ["path"] = change.Path, ["blob_sha"] = current?.BlobSha });
                }
                var sha = await writer.CommitFilesAsync(repo, branch!, expected, changes, message.Trim() + "\n\n" + trailer, ct);
                return Done(name, a, "OK", "", new JsonObject { ["branch"] = branch, ["commit_sha"] = sha, ["files"] = changes.Count });
            }
            case OpenPullRequest:
            {
                if (!Exactly(a, "repo", "head", "title", "body", "idempotency_key")) return null;
                var head = S(a, "head"); var title = S(a, "title"); var body = S(a, "body");
                if (!AllowedBranch(head) || title is null || title.Trim().Length is 0 or > 120 || title.Any(char.IsControl)
                    || body is null || body.Length > 8000 || S(a, "idempotency_key") is not { } key || !Key.IsMatch(key)) return null;
                var existing = await writer.FindOpenPullRequestAsync(repo, head!, ct);
                if (existing is not null)
                    return Done(name, a, "OK", "REPLAY_PULL_REQUEST_EXISTS", new JsonObject
                        { ["number"] = existing.Number, ["url"] = existing.Url, ["head_sha"] = existing.HeadSha, ["merged"] = false });
                if (await writer.BranchHeadAsync(repo, head!, ct) is null) return Done(name, a, "UNAVAILABLE", "BRANCH_NOT_FOUND");
                var pr = await writer.OpenPullRequestAsync(repo, head!, "main", title.Trim(),
                    body + "\n\n---\nOpened by Gemini through ALPHA MCP for human review (actor " + actor + "). Not merged.", ct);
                return Done(name, a, "OK", "", new JsonObject { ["number"] = pr.Number, ["url"] = pr.Url, ["head_sha"] = pr.HeadSha, ["merged"] = false });
            }
            default:
                return null;
        }
    }
}
