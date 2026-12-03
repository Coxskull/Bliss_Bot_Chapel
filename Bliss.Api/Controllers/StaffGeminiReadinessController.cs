using System.Text.Json;
using System.Text.RegularExpressions;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Bliss.Api.Controllers;

// Read-only provider metadata check, not a generation or billing receipt.
// Reuses established staff identity; no public or customer data is sent.
[ApiController]
[Authorize]
[Route("api/internal/gemini-second-opinion")]
public sealed class StaffGeminiReadinessController(BlissAuthenticationOptions auth, IConfiguration configuration) : ControllerBase
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = Timeout.InfiniteTimeSpan };
    private bool Allowed() => StaffCreativeReadinessController.IsStaff(User, auth);
    private string? Key => configuration["GEMINI_API_KEY"];
    private bool PermitConfigured => configuration["GEMINI_SECOND_OPINION_ENABLED"] == "YES"
        && Guid.TryParse(configuration["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"], out var permit) && permit != Guid.Empty
        && GeminiSecondOpinionProvider.PromptForTopic(configuration["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] ?? "") is not null;
    private static bool ValidKey(string? key) => !string.IsNullOrWhiteSpace(key) && key.Length <= 256 &&
        Regex.IsMatch(key, @"\A[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant);
    private void NoStore() { Response.Headers.CacheControl = "private, no-store"; }

    [HttpGet("readiness")]
    public IActionResult Readiness()
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        return Ok(new { credentialConfigured = ValidKey(Key), model = GeminiSecondOpinionProvider.Model,
            generationRequested = PermitConfigured, scope = "INTERNAL_ADVISORY_ONLY", liveGenerationVerifiedByThisCheck = false });
    }

    [HttpGet("model")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    public async Task<IActionResult> Model(CancellationToken ct)
    {
        NoStore();
        if (!Allowed()) return StatusCode(403);
        var key = Key;
        if (!ValidKey(key)) return StatusCode(503, new { error = "GEMINI_NOT_CONFIGURED" });
        try
        {
            var verified = await VerifyModelAsync(Client, key!, ct);
            if (!verified) return StatusCode(503, new { error = "GEMINI_MODEL_METADATA_UNVERIFIED" });
            return Ok(new { model = GeminiSecondOpinionProvider.Model, metadataVerified = true,
                generateContentAdvertised = true, generationRequested = PermitConfigured, liveGenerationVerifiedByThisCheck = false });
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException or InvalidOperationException)
        { return StatusCode(503, new { error = "GEMINI_METADATA_UNAVAILABLE" }); }
    }

    public static async Task<bool> VerifyModelAsync(HttpClient client, string apiKey, CancellationToken ct)
    {
        if (!ValidKey(apiKey)) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var req = new HttpRequestMessage(HttpMethod.Get,
            "https://generativelanguage.googleapis.com/v1beta/models/" + GeminiSecondOpinionProvider.Model);
        req.Headers.Add("x-goog-api-key", apiKey);
        using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!res.IsSuccessStatusCode || res.Content.Headers.ContentLength > 32000) return false;
        await using var stream = await res.Content.ReadAsStreamAsync(deadline.Token);
        using var bytes = new MemoryStream();
        var buffer = new byte[4096];
        int n;
        while ((n = await stream.ReadAsync(buffer, deadline.Token)) > 0)
        {
            if (bytes.Length + n > 32000) return false;
            bytes.Write(buffer, 0, n);
        }
        using var doc = JsonDocument.Parse(bytes.ToArray());
        var root = doc.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
            name.GetString() == "models/" + GeminiSecondOpinionProvider.Model &&
            root.TryGetProperty("supportedGenerationMethods", out var methods) &&
            methods.ValueKind == JsonValueKind.Array &&
            methods.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.GetString() == "generateContent");
    }
}
