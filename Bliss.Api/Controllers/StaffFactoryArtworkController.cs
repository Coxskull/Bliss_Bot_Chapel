using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    private string? Token => configuration["FactoryOwnerGallery:ReadToken"];
    private static string? Field(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static bool InternalHeld(JsonElement e) => Field(e, "release") == "HELD" && Field(e, "delivery") == "NOT_SENT";
    private void NoStore() { Response.Headers.CacheControl = "private, no-store"; Response.Headers["X-Content-Type-Options"] = "nosniff"; }
    private async Task<JsonDocument> Read(string path, int maximum, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        ct = deadline.Token;
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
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
    [HttpGet("{assetId:guid}/{variant}")]
    public async Task<IActionResult> Image(Guid assetId, string variant, CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        if (Token is not { } token || !Hex.IsMatch(token)) return StatusCode(503);
        if (assetId == Guid.Empty || variant is not ("artwork" or "branded")) return BadRequest();
        try
        {
            string id = assetId.ToString("D");
            using var doc = await Read("owner/ad-jobs/" + id + "/files?which=" + variant, 16 * 1024 * 1024, ct);
            var r = doc.RootElement;
            if (Field(r, "jobId") != id || !InternalHeld(r) || Field(r, "status") != "COMPLETED"
                || !r.TryGetProperty("filesAvailable", out var available) || available.ValueKind != JsonValueKind.True) return NotFound();
            var files = r.GetProperty("openaiFileResponse");
            var expected = variant == "artwork" ? Field(r, "artworkSha256") :
                r.TryGetProperty("branded", out var branded) ? Field(branded, "artworkSha256") : null;
            if (expected is null || !Hex.IsMatch(expected) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 1) return StatusCode(503);
            var f = files[0];
            if (Field(f, "name") != id + "-" + variant + ".png" || Field(f, "mime_type") != "image/png") return StatusCode(503);
            var encoded = Field(f, "content");
            if (encoded is null || encoded.Length > (MaxPng + 2) / 3 * 4) return StatusCode(503);
            var png = Convert.FromBase64String(encoded);
            if (png.Length < 33 || png.Length > MaxPng || !png.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10})
                || Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant() != expected) return StatusCode(503);
            Response.Headers["X-Alpha-Artwork-Sha256"] = expected;
            return File(png, "image/png");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException or FormatException)
        { return StatusCode(503, new { error = "Verified artwork unavailable." }); }
    }
}
