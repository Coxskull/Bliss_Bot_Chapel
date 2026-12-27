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

    // #575 8114144213: each Factory owner read opens its own monitor database connection, and the console asks for its
    // readings in parallel. A transient 502/503/504 or connection failure is retried once after a short pause; these are
    // read-only GETs, so a retry changes nothing. A refused, invalid, oversized or not-found reading is never retried.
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
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumBytes)
                return (new(503, null, "FACTORY_READING_UNAVAILABLE"), Transient((int)response.StatusCode));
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
