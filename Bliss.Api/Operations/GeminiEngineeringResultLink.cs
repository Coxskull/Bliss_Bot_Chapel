using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bliss.Api.Operations;

// Read the link from the server-authorized, digest-bound evidence packet.
// The controller compares every link field with the existing durable receipt.
public sealed record GeminiEngineeringResultLink(Guid ReceiptId, string EvidenceSha256,
    string ProviderResponseId, string Advice)
{
    public static GeminiEngineeringResultLink? Parse(string? evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence) || System.Text.Encoding.UTF8.GetByteCount(evidence) > 4000)
            return null;
        try
        {
            using var document = JsonDocument.Parse(evidence);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("recommendation", out var link) || link.ValueKind != JsonValueKind.Object
                || root.EnumerateObject().Count(p => p.Name == "recommendation") != 1)
                return null;
            string? Text(string name)
            {
                var properties = link.EnumerateObject().Where(p => p.Name == name).ToArray();
                return properties.Length == 1 && properties[0].Value.ValueKind == JsonValueKind.String
                    ? properties[0].Value.GetString() : null;
            }
            var digest = Text("evidenceSha256");
            var response = Text("providerResponseId");
            var advice = Text("advice");
            if (!Guid.TryParseExact(Text("receiptId"), "D", out var receiptId) || receiptId == Guid.Empty
                || digest is null || !Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z")
                || string.IsNullOrWhiteSpace(response) || response.Length > 512
                || string.IsNullOrWhiteSpace(advice))
                return null;
            return new(receiptId, digest, response, advice);
        }
        catch (JsonException) { return null; }
    }
}
