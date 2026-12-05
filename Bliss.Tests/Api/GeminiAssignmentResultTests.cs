using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// Issue #383 assignment result: read-only, Factory-evidenced, COMMENT_ONLY proof, never a delivery claim.
public sealed class GeminiAssignmentResultTests
{
    private static byte[] Envelope(string body)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        return Encoding.UTF8.GetBytes(body[..^1] + ",\"evidence_sha256\":\"" + hash + "\"}");
    }

    private static string Body(string excerpt) => "{\"schema\":\"alpha.engineering-inspection/v1\",\"tool\":\"issue383_assignment_result\",\"source\":\"github\"," +
        "\"resource\":{\"comment_id\":\"7431976709\"},\"observed_at_utc\":\"2026-12-06T00:00:00.000Z\",\"status\":\"OK\",\"reason\":null," +
        "\"data\":{\"schema\":\"alpha.issue383-assignment-result/v1\",\"dispatchCommentId\":7431976709,\"dispatchActor\":\"Coxskull\",\"targetAgent\":\"claude[bot]\"," +
        "\"dispatchProof\":\"COMMENT_ONLY\",\"state\":\"RESULT_POSTED\",\"resultCommentId\":7432000000,\"author\":\"claude[bot]\",\"createdAt\":\"2026-12-05T05:00:00.000Z\"," +
        "\"bodySha256\":\"" + new string('a', 64) + "\",\"bodyChars\":5000,\"excerpt\":" + JsonSerializer.Serialize(excerpt) + ",\"truncated\":true}," +
        "\"evidence_reference\":\"https://github.com/Alpha-Galaxy/alpha-shipping-yard-test/issues/383#issuecomment-7432000000\"}";

    private static readonly Dictionary<string, string> Args = new() { { "comment_id", "7431976709" } };

    [Fact]
    public void Factory_evidence_is_verified_and_carries_comment_only_proof()
    {
        var o = GeminiFactoryInspectionReads.Parse(Envelope(Body("AGM-RESULT-C7431976709\nDone.")), "issue383_assignment_result", "github", Args);
        Assert.Equal("OK", o.Status);
        Assert.Equal("COMMENT_ONLY", o.Data!.Value.GetProperty("dispatchProof").GetString());
        Assert.Equal("RESULT_POSTED", o.Data!.Value.GetProperty("state").GetString());
        Assert.StartsWith("https://github.com/", o.EvidenceReference);
        Assert.Equal("FACTORY_EVIDENCE_INVALID", GeminiFactoryInspectionReads.Parse(Envelope(Body("x")), "issue383_assignment_result", "github",
            new Dictionary<string, string> { { "comment_id", "1" } }).Reason);
        var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Envelope(Body("x"))).Replace("COMMENT_ONLY", "RECEIPT_DELIVERED"));
        Assert.Equal("FACTORY_EVIDENCE_INVALID", GeminiFactoryInspectionReads.Parse(tampered, "issue383_assignment_result", "github", Args).Reason);
    }

    [Theory]
    [InlineData("é")]
    [InlineData("界")]
    [InlineData("😀")]
    public void Worst_case_factory_excerpt_fits_the_observation_bound(string unit)
    {
        // Factory caps the excerpt at 1000 UTF-8 bytes; the escaped envelope must still fit.
        var excerpt = new StringBuilder();
        while (Encoding.UTF8.GetByteCount(excerpt + unit) <= 1000) excerpt.Append(unit);
        var o = GeminiInspectionTools.FromFactory(GeminiFactoryInspectionReads.Parse(Envelope(Body(excerpt.ToString())), "issue383_assignment_result", "github", Args));
        Assert.Equal("OK", o.Status);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(GeminiInspectionTools.Envelope(o)).Length <= GeminiEngineeringInspection.MaxObservationBytes);
    }

    [Fact]
    public async Task Only_a_decimal_comment_id_reaches_the_adapter()
    {
        var seen = new List<long>();
        var tools = new GeminiInspectionTools
        {
            IssueAssignmentResult = (id, _) => { seen.Add(id); return Task.FromResult(GeminiInspectionTools.Observation("github", "issue383#" + id, "OK", "FIXTURE")); }
        };
        Assert.Contains(GeminiInspectionTools.AssignmentResult, GeminiInspectionTools.Names);
        Assert.Equal("github", GeminiInspectionTools.SourceOf(GeminiInspectionTools.AssignmentResult));
        foreach (var bad in new[] { "{}", "{\"comment_id\":7431976709}", "{\"comment_id\":\"0\"}", "{\"comment_id\":\"-1\"}", "{\"comment_id\":\"1e3\"}",
                     "{\"comment_id\":\"99999999999999999\"}", "{\"comment_id\":\"7431976709\",\"repo\":\"x\"}", "{\"comment_id\":\"https://evil.example\"}" })
        {
            var o = await tools.CallAsync(GeminiInspectionTools.AssignmentResult, JsonNode.Parse(bad)!.AsObject(), CancellationToken.None);
            Assert.Equal(("FORBIDDEN", "ARGUMENTS_NOT_ALLOWED"), (o.Status, o.Reason));
        }
        Assert.Empty(seen);
        var ok = await tools.CallAsync(GeminiInspectionTools.AssignmentResult, JsonNode.Parse("{\"comment_id\":\"7431976709\"}")!.AsObject(), CancellationToken.None);
        Assert.Equal("OK", ok.Status);
        Assert.Equal(new[] { 7431976709L }, seen);
        var unbound = await new GeminiInspectionTools().CallAsync(GeminiInspectionTools.AssignmentResult, JsonNode.Parse("{\"comment_id\":\"5\"}")!.AsObject(), CancellationToken.None);
        Assert.Equal(("UNAVAILABLE", "ADAPTER_NOT_BOUND"), (unbound.Status, unbound.Reason));
    }

    [Fact]
    public async Task Missing_channel_or_invalid_id_never_calls_network()
    {
        var reader = new GeminiFactoryInspectionReads(new ConfigurationBuilder().Build());
        Assert.Equal("EXISTING_CHANNEL_NOT_CONFIGURED", (await reader.AssignmentResultAsync(5, CancellationToken.None)).Reason);
        Assert.Equal("FORBIDDEN", (await reader.AssignmentResultAsync(0, CancellationToken.None)).Status);
        Assert.Equal("FORBIDDEN", (await reader.AssignmentResultAsync(-4, CancellationToken.None)).Status);
    }
}
