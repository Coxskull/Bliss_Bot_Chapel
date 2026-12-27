using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bliss.Api.Operations;

// Read-only Factory console readings for Mission Control (#983). A fixed allowlist of Factory owner GET routes that the
// existing Bliss `read` channel scope already reaches; never a proxy (no caller-supplied path or query), never a write.
// Responses are size-capped, must be a JSON object, must not carry credential-shaped fields, and are never stored.
public sealed class FactoryConsoleReader(HttpClient client)
{
    public const int MaximumBytes = 256 * 1024;
    public static readonly IReadOnlyDictionary<string, string> Readings = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["productivity"] = "owner/mission-productivity",
        ["missions-preview"] = "owner/missions/preview",
        ["commercial-desk"] = "owner/commercial-desk",
    };
    private static readonly Regex Receipt = new(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex SecretKey = new(@"(token|secret|password|passwd|credential|credentials|authorization|api[-_]?key|private[-_]?key|signature|cookie)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SignedUrl = new(@"[?&](x-amz-|sig=|signature=|token=|key=)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string? RouteFor(string reading) => Readings.TryGetValue(reading, out var route) ? route : null;
    public static string? ReceiptRoute(string id) => Receipt.IsMatch(id) ? "owner/mission-receipts/" + id : null;

    public sealed record Result(int Status, JsonElement? Payload, string Error);

    // #575 8114144213 (root cause from the Factory log, 8114319892): each Factory owner read opens its own monitor database
    // connection and the console asks for its readings in parallel, so one can fail transiently (SAILOR_REGISTRY_UNAVAILABLE).
    // A 502/503/504 or connection failure is retried once after a short pause; these are read-only GETs, so a retry changes
    // nothing. A not-found, refused, invalid or oversized reading is never retried.
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(600);

    public async Task<Result> ReadAsync(string route, string token, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        for (var attempt = 1; ; attempt++)
        {
            var (result, transient) = await AttemptAsync(route, token, ct, deadline.Token);
            if (!transient || attempt == 2) return result;
            try { await Task.Delay(RetryDelay, deadline.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return result; }
        }
    }

    private static bool Transient(int status) => status is 502 or 503 or 504;

    private async Task<(Result Result, bool Transient)> AttemptAsync(string route, string token, CancellationToken ct, CancellationToken deadline)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline);
            if ((int)response.StatusCode == 404) return (new(404, null, "FACTORY_READING_NOT_FOUND"), false);
            if (!response.IsSuccessStatusCode)
            {
                var reason = await FactoryReasonAsync(response, deadline);
                // A deterministic refusal (disabled route, auth, scope, invalid id) is never retried, even as a 503.
                var transient = Transient((int)response.StatusCode) && (reason is null || !DeterministicReasons.Contains(reason));
                return (new(503, null, reason ?? "FACTORY_READING_UNAVAILABLE"), transient);
            }
            if (response.Content.Headers.ContentLength > MaximumBytes)
                return (new(503, null, "FACTORY_READING_TOO_LARGE"), false);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(chunk.AsMemory(), deadline)) > 0)
            {
                if (buffer.Length + n > MaximumBytes) return (new(503, null, "FACTORY_READING_TOO_LARGE"), false);
                buffer.Write(chunk, 0, n);
            }
            return (Validate(buffer.ToArray()), false);
        }
        catch (HttpRequestException)
        {
            return (new(503, null, "FACTORY_READING_UNAVAILABLE"), true);
        }
        catch (Exception e) when (e is TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (new(503, null, "FACTORY_READING_UNAVAILABLE"), false);
        }
    }

    // #575 8114144213: a refused reading used to show only "unavailable". The Factory answers these owner routes with fixed
    // reason codes; pass one through only when it is on this list. Any other body text is ignored and never shown.
    public static readonly IReadOnlySet<string> FactoryReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        "OWNER_AUTH_REQUIRED", "OWNER_SCOPE_REQUIRED",
        "OWNER_MISSIONS_DISABLED", "OWNER_MISSIONS_PREVIEW_UNAVAILABLE",
        "OWNER_MISSION_PRODUCTIVITY_DISABLED", "OWNER_MISSION_PRODUCTIVITY_UNAVAILABLE",
        "OWNER_COMMERCIAL_DESK_DISABLED", "OWNER_COMMERCIAL_DESK_UNAVAILABLE",
        "OWNER_MISSION_RECEIPTS_DISABLED", "OWNER_MISSION_RECEIPTS_UNAVAILABLE", "MISSION_RECEIPT_ID_INVALID"
    };

    public static readonly IReadOnlySet<string> DeterministicReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        "OWNER_AUTH_REQUIRED", "OWNER_SCOPE_REQUIRED", "MISSION_RECEIPT_ID_INVALID",
        "OWNER_MISSIONS_DISABLED", "OWNER_MISSION_PRODUCTIVITY_DISABLED", "OWNER_COMMERCIAL_DESK_DISABLED", "OWNER_MISSION_RECEIPTS_DISABLED"
    };

    public const int MaximumReasonBytes = 1024;

    // Reads at most MaximumReasonBytes + 1 bytes of a refusal body, whether or not Content-Length is sent (a chunked body
    // is never buffered whole); a longer body is ignored. The caller's deadline still applies.
    private static async Task<string?> FactoryReasonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            if (response.Content.Headers.ContentLength is > MaximumReasonBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaximumReasonBytes + 1];
            var total = 0;
            int n;
            while (total < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct)) > 0)
                total += n;
            return total > MaximumReasonBytes ? null : FactoryReason(buffer.AsSpan(0, total).ToArray());
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { return null; }
    }

    public static string? FactoryReason(byte[] body)
    {
        if (body.Length is 0 or > MaximumReasonBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                && FactoryReasons.Contains(error.GetString()!) ? error.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    public static Result Validate(byte[] body)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException) { return new(503, null, "FACTORY_READING_INVALID"); }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new(503, null, "FACTORY_READING_INVALID");
            if (!Safe(document.RootElement)) return new(503, null, "FACTORY_READING_REFUSED");
            return new(200, document.RootElement.Clone(), "");
        }
    }

    // Fail closed if anything credential-shaped is present: a secret-like property name, a bearer value or a signed URL.
    private static bool Safe(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    if (SecretKey.IsMatch(property.Name) || !Safe(property.Value)) return false;
                return true;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) if (!Safe(item)) return false;
                return true;
            case JsonValueKind.String:
                var text = element.GetString() ?? "";
                return !text.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && !SignedUrl.IsMatch(text);
            default:
                return true;
        }
    }
}
