using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bliss.Api.Operations;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Bliss.Api.Controllers;

// Internal ALPHA concepts only. Existing staff authorization; never expose
// provider credentials, signed URLs, raw prompts or other tenant records.
[ApiController]
[Authorize]
[Route("api/internal/factory-artwork")]
public sealed class StaffFactoryArtworkController(BlissAuthenticationOptions auth, IConfiguration configuration) : ControllerBase
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { BaseAddress = new Uri("https://alpha-hf-factory-engine-staging.up.railway.app/"), Timeout = TimeSpan.FromSeconds(30) };
    private static readonly Regex Hex = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
    private const int MaxPng = 10 * 1024 * 1024;
    private bool Allowed() => auth.StaffCreativePreparationRequested && StaffCreativeReadinessController.IsStaff(User, auth);
    private string? Token => configuration["FACTORY_CHANNEL_TOKEN_BLISS"];
    private static string? Field(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static bool InternalHeld(JsonElement e) => Field(e, "release") == "HELD" && Field(e, "delivery") == "NOT_SENT";
    private void NoStore() { Response.Headers.CacheControl = "private, no-store"; Response.Headers["X-Content-Type-Options"] = "nosniff"; }
    private Task<JsonDocument> Read(string path, int maximum, CancellationToken ct) => ReadChannel(Token!, path, maximum, ct);
    // The existing dedicated Bliss read channel (FACTORY_CHANNEL_TOKEN_BLISS, read scope). Shared with the Academy import.
    internal static async Task<JsonDocument> ReadChannel(string token, string path, int maximum, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        ct = deadline.Token;
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode || res.Content.Headers.ContentLength > maximum) throw new HttpRequestException();
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (data.Length + n > maximum) throw new HttpRequestException();
            data.Write(buffer, 0, n);
        }
        return JsonDocument.Parse(data.ToArray());
    }
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? q, [FromQuery] Guid? cursor, CancellationToken ct, [FromQuery] string? campaign = null, [FromQuery] string? rights = null)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503, new { error = "Private gallery not configured." });
        if (q?.Length > 120 || cursor == Guid.Empty || campaign?.Length > 60 ||
            (rights is not null && rights is not ("UNREVIEWED" or "INTERNAL_ONLY" or "CLEARED_FOR_CLIENT" or "RESTRICTED"))) return BadRequest();
        try
        {
            using var doc = await Read("owner/ad-jobs?limit=12&q=" + Uri.EscapeDataString(q ?? "") +
                (cursor.HasValue ? "&cursor=" + cursor.Value.ToString("D") : "") +
                (string.IsNullOrEmpty(campaign) ? "" : "&campaign=" + Uri.EscapeDataString(campaign)) +
                (rights is null ? "" : "&rights=" + Uri.EscapeDataString(rights)), 256 * 1024, ct);
            var root = doc.RootElement;
            var rows = root.GetProperty("jobs");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 12) return StatusCode(503);
            var assets = new List<object>();
            foreach (var row in rows.EnumerateArray())
            {
                if (Field(row, "tenant") != "ALPHA_INTERNAL" || !InternalHeld(row)
                    || !Guid.TryParseExact(Field(row, "assetId"), "D", out var id) || id == Guid.Empty
                    || Field(row, "assetId") != Field(row, "jobId")) return StatusCode(503);
                var asset = row.TryGetProperty("asset", out var metadata) ? metadata : default;
                int? version = asset.ValueKind == JsonValueKind.Object && asset.TryGetProperty("version", out var v) && v.TryGetInt32(out var num) ? num : null;
                assets.Add(new { assetId = id, brand = Field(row, "brand"), headline = Field(row, "headline"),
                    campaign = Field(asset, "campaign"), version,
                    createdAt = Field(row, "createdAt"), rights = Field(row, "rights"), release = "HELD", delivery = "NOT_SENT" });
            }
            var next = Field(root, "nextCursor");
            if (next != null && !Guid.TryParseExact(next, "D", out _)) return StatusCode(503);
            return Ok(new { assets, nextCursor = next });
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException)
        { return StatusCode(503, new { error = "Private Factory library unavailable." }); }
    }
    // AGM-019 Task 4: Factory #485 internal Treatment C previews of an existing held asset (read scope only: the Bliss
    // channel is fixed to read by the Factory's channel configuration, so a preview is requested through the existing
    // owner illustrate channel, never from Bliss). Never an order deliverable: HELD, NOT_SENT, no provider call.
    public const int MaxPreviewBytes = 8 * 1024 * 1024;
    public const int MaxPreviews = 50;
    private static readonly string[] ListKeys = ["effectiveRights", "failed", "jobId", "previews", "providerCalls", "purpose", "release",
        "rendering", "schema", "transmission", "treatmentSha256"];
    private static readonly string[] RecordKeys = ["custody", "customerDeliverable", "orderFulfillment", "parentJobId", "providerCalls",
        "purpose", "release", "renderedAt", "requestedBy", "schema", "sourceKind", "sourceSha256", "treatmentSha256", "video"];
    private static readonly string[] VideoKeys = ["audio", "bytes", "codec", "durationMilliseconds", "frameCount", "framesPerSecond",
        "height", "mediaType", "pixelFormat", "sha256", "width"];
    public sealed record Preview(string SourceSha256, string SourceKind, string VideoSha256, int Bytes, string RenderedAt, string RequestedBy);
    public sealed record PreviewList(string EffectiveRights, IReadOnlyList<Preview> Previews, IReadOnlyList<string> Rendering, IReadOnlyList<string> Failed);
    private static bool Keys(JsonElement e, string[] expected) => e.ValueKind == JsonValueKind.Object
        && e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(expected);
    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : null;
    private static bool? Bool(JsonElement e, string name) => e.TryGetProperty(name, out var p)
        ? p.ValueKind == JsonValueKind.True ? true : p.ValueKind == JsonValueKind.False ? false : null : null;
    private static IReadOnlyList<string>? Digests(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > MaxPreviews) return null;
        var list = new List<string>();
        foreach (var x in a.EnumerateArray())
            if (x.ValueKind != JsonValueKind.String || x.GetString() is not { } d || !Hex.IsMatch(d) || list.Contains(d)) return null; else list.Add(d);
        return list;
    }

    // Exact alpha.owner-asset-previews/v1 with every record the exact Treatment C QA (1080x1920, 10 s, 24 fps, 240 frames,
    // h264/yuv420p, no audio) and every non-deliverable marker; anything else is refused as a whole.
    public static PreviewList? ParsePreviews(JsonElement root, Guid assetId)
    {
        var id = assetId.ToString("D");
        if (!Keys(root, ListKeys) || Field(root, "schema") != "alpha.owner-asset-previews/v1" || Field(root, "jobId") != id
            || Field(root, "treatmentSha256") != StarterVideoRenderAuthorization.TreatmentSha256 || Field(root, "purpose") != "INTERNAL_PREVIEW"
            || Field(root, "release") != "HELD" || Field(root, "transmission") != "NOT_AUTHORIZED" || Int(root, "providerCalls") != 0
            || Field(root, "effectiveRights") is not ("UNREVIEWED" or "INTERNAL_ONLY" or "CLEARED_FOR_CLIENT" or "RESTRICTED")
            || Digests(root, "rendering") is not { } rendering || Digests(root, "failed") is not { } failed
            || !root.TryGetProperty("previews", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > MaxPreviews)
            return null;
        var previews = new List<Preview>();
        foreach (var r in items.EnumerateArray())
        {
            if (!Keys(r, RecordKeys) || Field(r, "schema") != "alpha.owner-asset-preview/v1" || Field(r, "parentJobId") != id
                || Field(r, "sourceKind") is not ("PARENT_ARTWORK" or "CORRECTED_DERIVATIVE") || Field(r, "sourceSha256") is not { } source
                || !Hex.IsMatch(source) || previews.Any(x => x.SourceSha256 == source)
                || Field(r, "treatmentSha256") != StarterVideoRenderAuthorization.TreatmentSha256
                || Field(r, "purpose") != "INTERNAL_PREVIEW" || Bool(r, "orderFulfillment") != false || Bool(r, "customerDeliverable") != false
                || Field(r, "custody") != "PRIVATE" || Field(r, "release") != "HELD" || Int(r, "providerCalls") != 0
                || Field(r, "requestedBy") is not { Length: > 0 and <= 20 } by || !by.All(char.IsAsciiLetterLower)
                || Field(r, "renderedAt") is not { } at || !DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out _)
                || !r.TryGetProperty("video", out var v) || !Keys(v, VideoKeys) || Field(v, "sha256") is not { } video || !Hex.IsMatch(video)
                || Int(v, "bytes") is not (> 0 and <= MaxPreviewBytes) || Field(v, "mediaType") != "video/mp4"
                || Int(v, "width") != 1080 || Int(v, "height") != 1920 || Field(v, "codec") != "h264" || Field(v, "pixelFormat") != "yuv420p"
                || Int(v, "frameCount") != 240 || Int(v, "durationMilliseconds") != 10000 || Int(v, "framesPerSecond") != 24 || Field(v, "audio") != "NONE")
                return null;
            previews.Add(new(source, Field(r, "sourceKind")!, video, Int(v, "bytes")!.Value, at, by));
        }
        // A completed preview is never also pending.
        if (previews.Any(p => rendering.Contains(p.SourceSha256) || failed.Contains(p.SourceSha256))) return null;
        return new(Field(root, "effectiveRights")!, previews, rendering, failed);
    }

    [HttpGet("{assetId:guid}/previews")]
    public async Task<IActionResult> Previews(Guid assetId, CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503);
        if (assetId == Guid.Empty) return BadRequest();
        try
        {
            using var doc = await Read("owner/ad-jobs/" + assetId.ToString("D") + "/previews", 256 * 1024, ct);
            if (ParsePreviews(doc.RootElement, assetId) is not { } list) return StatusCode(503, new { error = "Preview record invalid." });
            return Ok(new
            {
                assetId, effectiveRights = list.EffectiveRights, playable = PlayableRights(list.EffectiveRights), treatmentSha256 = StarterVideoRenderAuthorization.TreatmentSha256,
                previews = list.Previews.Select(p => new { sourceSha256 = p.SourceSha256, sourceKind = p.SourceKind, videoSha256 = p.VideoSha256,
                    bytes = p.Bytes, width = 1080, height = 1920, durationMilliseconds = 10000, framesPerSecond = 24, frameCount = 240,
                    codec = "h264", pixelFormat = "yuv420p", audio = "NONE", renderedAt = p.RenderedAt }),
                rendering = list.Rendering, failed = list.Failed,
                purpose = "INTERNAL_PREVIEW", release = "HELD", delivery = "NOT_SENT", customerDeliverable = false, orderFulfillment = false,
                providerCalls = 0, requestFromBliss = false, requestChannel = "EXISTING_OWNER_ILLUSTRATE_CHANNEL"
            });
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException)
        { return StatusCode(503, new { error = "Private previews unavailable." }); }
    }

    // The MP4 is served only when its exact bytes match the validated record (size, SHA-256, ISO BMFF header).
    [HttpGet("{assetId:guid}/previews/{file}")]
    public async Task<IActionResult> PreviewVideo(Guid assetId, string file, CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503);
        if (assetId == Guid.Empty || file is not { Length: 68 } || !file.EndsWith(".mp4", StringComparison.Ordinal) || !Hex.IsMatch(file[..64])) return BadRequest();
        var source = file[..64];
        try
        {
            var id = assetId.ToString("D");
            Preview record;
            using (var doc = await Read("owner/ad-jobs/" + id + "/previews", 256 * 1024, ct))
            {
                if (ParsePreviews(doc.RootElement, assetId) is not { } list) return StatusCode(503, new { error = "Preview record invalid." });
                // Current rights decide: a parent later restricted or returned to unreviewed plays nothing (Factory renders only these two).
                if (!PlayableRights(list.EffectiveRights)) return Conflict(new { error = "Asset rights no longer permit internal preview." });
                if (list.Previews.SingleOrDefault(p => p.SourceSha256 == source) is not { } found) return NotFound();
                record = found;
            }
            var (bytes, header, type) = await ReadBytes("owner/ad-jobs/" + id + "/previews/" + source + ".mp4", MaxPreviewBytes, ct);
            if (!VerifyVideo(bytes, header, type, source, record)) return StatusCode(503, new { error = "Preview integrity verification failed." });
            Response.Headers["X-Alpha-Video-Sha256"] = record.VideoSha256;
            Response.Headers["X-Alpha-Preview-Source-Sha256"] = source;
            Response.Headers["X-Alpha-Treatment-Sha256"] = StarterVideoRenderAuthorization.TreatmentSha256;
            return File(bytes, "video/mp4");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException)
        { return StatusCode(503, new { error = "Private preview unavailable." }); }
    }

    public static bool PlayableRights(string rights) => rights is "INTERNAL_ONLY" or "CLEARED_FOR_CLIENT";

    public static bool VerifyVideo(byte[] bytes, string? sourceHeader, string? mediaType, string source, Preview record) =>
        mediaType == "video/mp4" && sourceHeader == source && bytes.Length == record.Bytes && bytes.Length >= 12
        && bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8)
        && Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() == record.VideoSha256;

    private async Task<(byte[] Bytes, string? SourceHeader, string? MediaType)> ReadBytes(string path, int maximum, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        ct = deadline.Token;
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var res = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var length = res.Content.Headers.ContentLength;
        if (!res.IsSuccessStatusCode || length is null || length <= 0 || length > maximum) throw new HttpRequestException();
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (data.Length + n > maximum) throw new HttpRequestException();
            data.Write(buffer, 0, n);
        }
        var header = res.Headers.TryGetValues("x-alpha-preview-source-sha256", out var values) ? values.SingleOrDefault() : null;
        return (data.ToArray(), header, res.Content.Headers.ContentType?.MediaType);
    }

    // AGM-019 Task 5: read-only projection of Factory #507 owner quality reviews (alpha.owner-asset-quality/v1) for a held
    // asset. Reviews are owner-channel assertions (reviewer UNKNOWN, not independently verified, no pixel inspection) and
    // Brand DNA is NOT_VERIFIED; Bliss never upgrades either. Rationale and evidence digests are owner-only: a response that
    // carries them to this channel is refused. Any inconsistency is unavailable, never NOT_REVIEWED or PASS.
    private static readonly string[] QualityKeys = ["academyReference", "brandDnaBinding", "independentVerification", "jobId", "nextSequence",
        "providerCalls", "release", "reviewAuthority", "reviewVerifiedByFactory", "reviews", "schema", "subjects", "taxonomy", "transmission"];
    private static readonly string[] QualityReviewKeys = ["assertion", "at", "criticalDefect", "customization", "decision", "geographicAuthenticity",
        "independentVerification", "originality", "parentJobId", "providerCalls", "qualityParity", "release", "reviewVerifiedByFactory",
        "reviewedBy", "reviewerPrincipal", "schema", "sequence", "subjectKind", "subjectSha256"];
    public sealed record QualityReview(int Sequence, string SubjectSha256, string SubjectKind, string Decision, string Customization,
        string QualityParity, string Originality, string GeographicAuthenticity, bool CriticalDefect, string[] RejectionCodes, string At);
    public sealed record QualitySubject(string Sha256, string Kind, string Decision, int Reviews, int? CorrectsReview);
    public sealed record QualityView(string? AcademyReferenceId, IReadOnlyList<QualitySubject> Subjects, IReadOnlyList<QualityReview> Reviews, string TaxonomyCommit);
    // The Factory copies the ACA-6 codes from Bliss and publishes their digest (SHA-256 of the codes joined by "\n").
    // Bliss recomputes it from its own list: a different taxonomy is refused. The commit is reported as stated, not verified.
    public static string TaxonomyCodesSha256 => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        string.Join("\n", Bliss.Domain.CreativeAcademy.ReferenceLibrary.DoNotProduce)))).ToLowerInvariant();
    private static readonly string[] TaxonomyKeys = ["codesSha256", "commit", "member", "path", "repository"];

    public static QualityView? ParseQuality(JsonElement root, Guid assetId)
    {
        var id = assetId.ToString("D");
        if (!Keys(root, QualityKeys) || Field(root, "schema") != "alpha.owner-asset-quality/v1" || Field(root, "jobId") != id
            || Field(root, "brandDnaBinding") != "NOT_VERIFIED" || Field(root, "reviewAuthority") != "OWNER_CHANNEL_ASSERTION"
            || Bool(root, "independentVerification") != false || Bool(root, "reviewVerifiedByFactory") != false || Field(root, "release") != "HELD"
            || Field(root, "transmission") != "NOT_AUTHORIZED" || Int(root, "providerCalls") != 0
            || !root.TryGetProperty("reviews", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 40
            || !root.TryGetProperty("subjects", out var subjectsJson) || subjectsJson.ValueKind != JsonValueKind.Array
            || subjectsJson.GetArrayLength() is < 1 or > 21 || Int(root, "nextSequence") != items.GetArrayLength() + 1)
            return null;
        var t = root.GetProperty("taxonomy");
        if (!Keys(t, TaxonomyKeys) || Field(t, "repository") != "Coxskull/Bliss_Bot_Chapel" || Field(t, "path") != "Bliss.Domain/CreativeAcademy/ReferenceLibrary.cs"
            || Field(t, "member") != "DoNotProduce" || Field(t, "codesSha256") != TaxonomyCodesSha256
            || Field(t, "commit") is not { Length: 40 } commit || !commit.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return null;
        string? reference = null;
        var a = root.GetProperty("academyReference");
        if (a.ValueKind == JsonValueKind.Object)
        {
            reference = Field(a, "referenceId");
            if (reference is not { Length: > 0 and <= 40 } || reference.Any(char.IsControl)) return null;
        }
        else if (a.ValueKind != JsonValueKind.Null) return null;
        var reviews = new List<QualityReview>();
        string? previousAt = null;
        foreach (var r in items.EnumerateArray())
        {
            // Owner-only fields must never reach this channel.
            if (r.ValueKind != JsonValueKind.Object || r.TryGetProperty("rationale", out _) || r.TryGetProperty("evidenceSha256", out _)) return null;
            var hasCodes = r.TryGetProperty("rejectionCodes", out var codesJson);
            var keys = hasCodes ? QualityReviewKeys.Append("rejectionCodes").Order(StringComparer.Ordinal).ToArray() : QualityReviewKeys;
            string[] codes = hasCodes && codesJson.ValueKind == JsonValueKind.Array
                ? codesJson.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString()! : "").ToArray() : [];
            var gates = new[] { Field(r, "customization"), Field(r, "qualityParity"), Field(r, "originality"), Field(r, "geographicAuthenticity") };
            var decision = Field(r, "decision");
            if (!Keys(r, keys) || Field(r, "schema") != "alpha.owner-asset-quality-review/v1" || Int(r, "sequence") != reviews.Count + 1
                || Field(r, "parentJobId") != id || Field(r, "subjectKind") is not ("PARENT_ARTWORK" or "CORRECTED_DERIVATIVE") || Field(r, "subjectSha256") is not { } subject
                || !Hex.IsMatch(subject) || decision is not ("PASS" or "REVISE" or "FAIL") || gates.Any(g => g is not ("PASS" or "FAIL"))
                || Bool(r, "criticalDefect") is not bool critical || Field(r, "reviewedBy") != "owner" || Field(r, "assertion") != "OWNER_CHANNEL_ASSERTION"
                || Field(r, "reviewerPrincipal") != "UNKNOWN" || Bool(r, "independentVerification") != false || Bool(r, "reviewVerifiedByFactory") != false
                || Field(r, "release") != "HELD" || Int(r, "providerCalls") != 0
                || Field(r, "at") is not { } at || !DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out _)
                || previousAt is not null && string.CompareOrdinal(at, previousAt) < 0
                // Same rule as the Academy and Bliss QA: PASS is all gates PASS, nothing critical and no codes; otherwise 1-6 known codes.
                || (decision == "PASS" ? hasCodes || critical || gates.Any(g => g != "PASS")
                    : !hasCodes || codes.Length is < 1 or > 6 || codes.Distinct(StringComparer.Ordinal).Count() != codes.Length
                      || codes.Any(c => !Bliss.Domain.CreativeAcademy.ReferenceLibrary.DoNotProduce.Contains(c, StringComparer.Ordinal))))
                return null;
            previousAt = at;
            reviews.Add(new(reviews.Count + 1, subject, Field(r, "subjectKind")!, decision, gates[0]!, gates[1]!, gates[2]!, gates[3]!, critical, codes, at));
        }
        var subjects = new List<QualitySubject>();
        foreach (var x in subjectsJson.EnumerateArray())
        {
            var kind = Field(x, "kind");
            var expected = kind == "CORRECTED_DERIVATIVE" ? new[] { "correctsReview", "decision", "kind", "reviews", "sha256" } : new[] { "decision", "kind", "reviews", "sha256" };
            if (!Keys(x, expected) || kind is not ("PARENT_ARTWORK" or "CORRECTED_DERIVATIVE") || (kind == "PARENT_ARTWORK") != (subjects.Count == 0)
                || Field(x, "sha256") is not { } sha || !Hex.IsMatch(sha) || subjects.Any(s => s.Sha256 == sha) || Int(x, "reviews") is not int count)
                return null;
            var mine = reviews.Where(r => r.SubjectSha256 == sha).ToArray();
            // The standing decision is the newest review of the subject, or NOT_REVIEWED when it has none.
            var standing = mine.Length == 0 ? "NOT_REVIEWED" : mine[^1].Decision;
            int? corrects = null;
            if (kind == "CORRECTED_DERIVATIVE" && x.GetProperty("correctsReview").ValueKind != JsonValueKind.Null)
            {
                corrects = Int(x, "correctsReview");
                if (corrects is not int c || c < 1 || c > reviews.Count || reviews[c - 1].SubjectKind != "PARENT_ARTWORK" || reviews[c - 1].Decision == "PASS") return null;
            }
            if (count != mine.Length || Field(x, "decision") != standing || mine.Any(r => r.SubjectKind != kind)) return null;
            subjects.Add(new(sha, kind!, standing, count, corrects));
        }
        // Every review is about a listed subject.
        if (reviews.Any(r => subjects.All(s => s.Sha256 != r.SubjectSha256))) return null;
        return new(reference, subjects, reviews, commit);
    }

    // AGM-019 Task 6: read-only parity of the Factory's rendering geometry (#508) with the owner geometry file and catalog.
    [HttpGet("real-estate-geometry")]
    public async Task<IActionResult> GeometryParityRead([FromServices] BlueprintPhaseService blueprint, CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503);
        Bliss.Domain.AdvertisingRealEstate.GeometryParity.Result result;
        try
        {
            using var doc = await Read("owner/ad-jobs/real-estate-geometry", 16 * 1024, ct);
            result = Bliss.Domain.AdvertisingRealEstate.GeometryParity.Compare(doc.RootElement, blueprint.OwnerGeometryBytes());
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException)
        { return StatusCode(503, new { status = "FACTORY_UNAVAILABLE", error = "Factory geometry unavailable; parity unknown, not matched." }); }
        return Ok(new
        {
            status = result.Status, differences = result.Differences, comparedSlots = result.ComparedSlots, factoryVersion = result.FactoryVersion,
            localFileSha256 = result.LocalFileSha256, factoryFileSha256 = result.FactoryFileSha256,
            statedSourceCommit = result.StatedCommit, sourceCommitVerified = false,
            scope = "GEOMETRY_ONLY", stock = "NOT_IMPLIED", availability = "NOT_IMPLIED", pricing = "NOT_IMPLIED", providerCalls = 0
        });
    }

    [HttpGet("{assetId:guid}/quality")]
    public async Task<IActionResult> Quality(Guid assetId, CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503);
        if (assetId == Guid.Empty) return BadRequest();
        try
        {
            using var doc = await Read("owner/ad-jobs/" + assetId.ToString("D") + "/quality-reviews", 128 * 1024, ct);
            if (ParseQuality(doc.RootElement, assetId) is not { } view) return StatusCode(503, new { error = "Quality records invalid; unknown, not NOT_REVIEWED." });
            return Ok(new
            {
                assetId, academyReferenceId = view.AcademyReferenceId,
                taxonomy = new { codesSha256 = TaxonomyCodesSha256, codesMatchBliss = true, statedCommit = view.TaxonomyCommit, commitVerified = false },
                subjects = view.Subjects.Select(x => new { sha256 = x.Sha256, kind = x.Kind, decision = x.Decision, reviews = x.Reviews, correctsReview = x.CorrectsReview }),
                reviews = view.Reviews.Select(r => new { sequence = r.Sequence, subjectSha256 = r.SubjectSha256, subjectKind = r.SubjectKind, decision = r.Decision,
                    customization = r.Customization, qualityParity = r.QualityParity, originality = r.Originality, geographicAuthenticity = r.GeographicAuthenticity,
                    criticalDefect = r.CriticalDefect, rejectionCodes = r.RejectionCodes, at = r.At }),
                brandDnaBinding = "NOT_VERIFIED", reviewAuthority = "OWNER_CHANNEL_ASSERTION", reviewerPrincipal = "UNKNOWN",
                independentVerification = false, observations = "HUMAN_OWNER_ASSERTION_NO_PIXEL_INSPECTION",
                rationale = "OWNER_ONLY_NOT_EXPOSED", release = "HELD", delivery = "NOT_SENT", providerCalls = 0
            });
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException)
        { return StatusCode(503, new { error = "Quality records unavailable; unknown, not NOT_REVIEWED." }); }
    }

    // Exact bytes of a held, completed asset from the Factory files response, re-hashed against the recorded digest, with the
    // asset's current rights and version from the same response. NotFound: not this job, not held, not completed or no files.
    public sealed record VerifiedArtwork(byte[] Png, string Sha256, string? Rights, int? RightsVersion, string? ReceiptAcademyReferenceId = null);
    public static (VerifiedArtwork? Artwork, bool NotFound) ParseArtworkFile(JsonElement r, Guid assetId, string variant)
    {
        var id = assetId.ToString("D");
        if (Field(r, "jobId") != id || !InternalHeld(r) || Field(r, "status") != "COMPLETED"
            || !r.TryGetProperty("filesAvailable", out var available) || available.ValueKind != JsonValueKind.True) return (null, true);
        var files = r.GetProperty("openaiFileResponse");
        var expected = variant == "artwork" ? Field(r, "artworkSha256") :
            r.TryGetProperty("branded", out var branded) ? Field(branded, "artworkSha256") : null;
        if (expected is null || !Hex.IsMatch(expected) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 1) return (null, false);
        var f = files[0];
        if (Field(f, "name") != id + "-" + variant + ".png" || Field(f, "mime_type") != "image/png") return (null, false);
        var encoded = Field(f, "content");
        if (encoded is null || encoded.Length > (MaxPng + 2) / 3 * 4) return (null, false);
        var png = Convert.FromBase64String(encoded);
        if (png.Length < 33 || png.Length > MaxPng || !png.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10})
            || Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant() != expected) return (null, false);
        var asset = r.TryGetProperty("asset", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
        int? version = asset.ValueKind == JsonValueKind.Object && asset.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
        // The generation receipt's own Academy reference (receipt.academy.referenceId), compared by the import with the quality record.
        var receipt = r.TryGetProperty("receipt", out var rc) && rc.ValueKind == JsonValueKind.Object ? rc : default;
        var academy = receipt.ValueKind == JsonValueKind.Object && receipt.TryGetProperty("academy", out var ac) && ac.ValueKind == JsonValueKind.Object ? ac : default;
        return (new VerifiedArtwork(png, expected, Field(asset, "rights"), version, Field(academy, "referenceId")), false);
    }

    [HttpGet("{assetId:guid}/{variant}")]
    public async Task<IActionResult> Image(Guid assetId, string variant, CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503);
        if (assetId == Guid.Empty || variant is not ("artwork" or "branded")) return BadRequest();
        try
        {
            using var doc = await Read("owner/ad-jobs/" + assetId.ToString("D") + "/files?which=" + variant, 16 * 1024 * 1024, ct);
            var (artwork, notFound) = ParseArtworkFile(doc.RootElement, assetId, variant);
            if (notFound) return NotFound();
            if (artwork is null) return StatusCode(503);
            var (png, expected) = (artwork.Png, artwork.Sha256);
            Response.Headers["X-Alpha-Artwork-Sha256"] = expected;
            return File(png, "image/png");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException or FormatException)
        { return StatusCode(503, new { error = "Verified artwork unavailable." }); }
    }
}
