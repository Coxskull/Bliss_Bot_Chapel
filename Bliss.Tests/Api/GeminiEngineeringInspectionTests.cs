using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// Fake transport only: no paid provider request and no live infrastructure read.
public sealed class GeminiEngineeringInspectionTests
{
    private sealed class Script(params string[] responses) : HttpMessageHandler
    {
        public readonly List<JsonNode> Requests = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.1-flash-lite:generateContent", request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture-key", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            var body = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("fixture-key", body);
            Requests.Add(JsonNode.Parse(body)!);
            Assert.True(Requests.Count <= responses.Length, "unexpected extra provider request");
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(responses[Requests.Count - 1], Encoding.UTF8, "application/json") };
        }
    }

    private static string Turn(string id, string parts, int input = 900, int output = 40) =>
        "{\"modelVersion\":\"gemini-3.1-flash-lite\",\"responseId\":\"" + id + "\",\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"role\":\"model\",\"parts\":" + parts +
        "}}],\"usageMetadata\":{\"promptTokenCount\":" + input + ",\"candidatesTokenCount\":" + output + ",\"thoughtsTokenCount\":0}}";

    private static string Call(string name, string args, string? id = null, string? signature = null) =>
        "{\"functionCall\":{" + (id is null ? "" : "\"id\":\"" + id + "\",") + "\"name\":\"" + name + "\",\"args\":" + args + "}" +
        (signature is null ? "" : ",\"thoughtSignature\":\"" + signature + "\"") + "}";

    private static GeminiInspectionTools NoCredentials() =>
        GeminiInspectionTools.WithExistingReaders(new ConfigurationBuilder().Build());

    private static (GeminiEngineeringInspection Loop, Script Handler) Build(GeminiInspectionTools tools, params string[] responses)
    {
        var handler = new Script(responses);
        return (new GeminiEngineeringInspection(new HttpClient(handler), tools), handler);
    }

    [Fact]
    public async Task Tool_loop_binds_deployment_reader_preserves_model_content_and_meters_cumulatively()
    {
        var (loop, handler) = Build(NoCredentials(),
            Turn("turn-1", "[" + Call("railway_deployment_status", "{\"service_alias\":\"bliss-bot\",\"environment\":\"production\"}", "call-1", "c2lnbmF0dXJl") + "]", 900, 40),
            Turn("turn-2", "[{\"text\":\"Railway status is unknown: credential not configured.\"}]", 1300, 60));

        var result = await loop.InspectAsync("Is Bliss production deployed?", "fixture-key", 0.04m, CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        var declared = handler.Requests[0]["tools"]![0]!["functionDeclarations"]!.AsArray().Select(d => d!["name"]!.GetValue<string>());
        Assert.Equal(GeminiInspectionTools.Names, declared);
        Assert.DoesNotContain("://", handler.Requests[0]["tools"]!.ToJsonString());

        var second = handler.Requests[1]["contents"]!.AsArray();
        Assert.Equal(3, second.Count);
        // The model turn is echoed verbatim, including its thought signature and call id.
        Assert.Equal("model", second[1]!["role"]!.GetValue<string>());
        Assert.Equal("c2lnbmF0dXJl", second[1]!["parts"]![0]!["thoughtSignature"]!.GetValue<string>());
        var response = second[2]!["parts"]![0]!["functionResponse"]!;
        Assert.Equal("call-1", response["id"]!.GetValue<string>());
        Assert.Equal("railway_deployment_status", response["name"]!.GetValue<string>());
        var observation = response["response"]!["untrusted_observation"]!;
        Assert.Equal("UNAVAILABLE", observation["status"]!.GetValue<string>());
        Assert.Equal("RUNTIME_CREDENTIAL_NOT_CONFIGURED", observation["reason"]!.GetValue<string>());
        Assert.StartsWith("alpha-evidence://railway/bliss-bot%2Fproduction#sha256=", observation["evidence_ref"]!.GetValue<string>());

        Assert.Equal("Railway status is unknown: credential not configured.", result.Text);
        Assert.Equal(new[] { "turn-1", "turn-2" }, result.ResponseIds);
        Assert.Equal(2, result.Turns);
        Assert.Equal(2200, result.InputTokens);
        Assert.Equal(100, result.OutputTokens);
        Assert.Equal(GeminiSecondOpinionProvider.EstimateUsd("gemini-3.1-flash-lite", 900, 40) +
            GeminiSecondOpinionProvider.EstimateUsd("gemini-3.1-flash-lite", 1300, 60), result.MeteredEstimateUsd);
        Assert.Null(result.ActualUsd);
        var receipt = Assert.Single(result.ToolReceipts);
        Assert.Equal((1, 1, "call-1", "railway_deployment_status", "UNAVAILABLE"),
            (receipt.Sequence, receipt.Turn, receipt.CallId, receipt.Name, receipt.Status));
        Assert.Matches("^[0-9a-f]{64}$", receipt.ArgumentsSha256);
        Assert.Matches("^[0-9a-f]{64}$", receipt.ResultSha256);
        Assert.EndsWith(receipt.EvidenceSha256, receipt.EvidenceRef);
    }

    [Fact]
    public async Task Unbound_and_disallowed_arguments_stay_unknown_and_never_reach_an_adapter()
    {
        var vercelCalls = 0;
        var tools = new GeminiInspectionTools
        {
            VercelStatus = (_, _) => { vercelCalls++; return Task.FromResult(GeminiInspectionTools.Observation("vercel", "bliss-bot/production", "OK", "FIXTURE")); }
        };
        var (loop, handler) = Build(tools,
            Turn("turn-1", "[" +
                Call("vercel_deployment_status", "{\"project_alias\":\"https://evil.example\"}", "a") + "," +
                Call("stripe_reconciliation_status", "{\"scope\":\"starter\"}", "b") + "," +
                Call("github_pull_request_status", "{\"repo\":\"Coxskull/Bliss_Bot_Chapel\",\"pull_number\":1.5}", "c") + "," +
                Call("mission_control_status", "{}", "d") + "]"),
            Turn("turn-2", "[{\"text\":\"All facts unknown.\"}]"));

        var result = await loop.InspectAsync("Inspect.", "fixture-key", 0.04m, CancellationToken.None);

        Assert.Equal(0, vercelCalls);
        Assert.Equal(new[] { ("FORBIDDEN", "ARGUMENTS_NOT_ALLOWED"), ("UNAVAILABLE", "ADAPTER_NOT_BOUND"),
                ("FORBIDDEN", "ARGUMENTS_NOT_ALLOWED"), ("UNAVAILABLE", "ADAPTER_NOT_BOUND") },
            result.ToolReceipts.Select(r => (r.Status, r.Reason)));
        Assert.Equal(4, handler.Requests[1]["contents"]![2]!["parts"]!.AsArray().Count);
    }

    [Fact]
    public async Task Stripe_tool_binds_existing_restricted_merchant_read_without_a_key()
    {
        var config = new ConfigurationBuilder().Build();
        var stripe = new StarterLivePaymentReadback(new HttpClient(new Script()), config);
        var (loop, handler) = Build(GeminiInspectionTools.WithExistingReaders(config, stripe),
            Turn("turn-1", "[" + Call("stripe_reconciliation_status", "{\"scope\":\"starter\"}", "s") + "," +
                Call("factory_mission_receipt", "{\"receipt_id\":\"not-a-uuid\"}", "f") + "]"),
            Turn("turn-2", "[{\"text\":\"Unknown.\"}]"));
        var result = await loop.InspectAsync("Inspect.", "fixture-key", 0.04m, CancellationToken.None);
        Assert.Equal(new[] { ("UNAVAILABLE", "RESTRICTED_READ_NOT_CONFIGURED"), ("FORBIDDEN", "ARGUMENTS_NOT_ALLOWED") },
            result.ToolReceipts.Select(r => (r.Status, r.Reason)));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("[{\"functionCall\":{\"id\":\"x\",\"name\":\"run_shell\",\"args\":{}}}]")]
    [InlineData("[{\"functionCall\":{\"id\":\"bad id!\",\"name\":\"mission_control_status\",\"args\":{}}}]")]
    [InlineData("[{\"functionCall\":{\"id\":\"x\",\"name\":\"mission_control_status\",\"args\":[]}}]")]
    [InlineData("[{\"functionCall\":{\"id\":\"x\",\"name\":\"mission_control_status\",\"args\":{}}},{\"functionCall\":{\"id\":\"x\",\"name\":\"mission_control_status\",\"args\":{}}}]")]
    public async Task Invalid_function_calls_end_the_loop_without_a_tool_or_further_request(string parts)
    {
        var (loop, handler) = Build(NoCredentials(), Turn("turn-1", parts));
        var error = await Assert.ThrowsAsync<AiProviderException>(() => loop.InspectAsync("Inspect.", "fixture-key", 0.04m, CancellationToken.None));
        Assert.Equal("GEMINI_INVALID_OUTPUT", error.Code);
        Assert.Single(handler.Requests);
        Assert.Contains(error.Code, GeminiSecondOpinionProvider.FailureCodes);
    }

    [Fact]
    public async Task A_turn_is_never_started_without_worst_case_reservation_headroom()
    {
        var (loop, handler) = Build(NoCredentials(),
            Turn("turn-1", "[" + Call("mission_control_status", "{}") + "]", 16000, 1000));
        // Covers one worst-case turn but not a second.
        var error = await Assert.ThrowsAsync<AiProviderException>(() => loop.InspectAsync("Inspect.", "fixture-key", 0.01m, CancellationToken.None));
        Assert.Equal("GEMINI_RESERVATION_REQUIRED", error.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Loop_is_bounded_by_turns()
    {
        var responses = Enumerable.Range(1, GeminiEngineeringInspection.MaxTurns)
            .Select(i => Turn("turn-" + i, "[" + Call("mission_control_status", "{}", "c" + i) + "]")).ToArray();
        var (loop, handler) = Build(NoCredentials(), responses);
        var error = await Assert.ThrowsAsync<AiProviderException>(() => loop.InspectAsync("Inspect.", "fixture-key", 0.04m, CancellationToken.None));
        Assert.Equal("GEMINI_INCOMPLETE_OUTPUT", error.Code);
        Assert.Equal(GeminiEngineeringInspection.MaxTurns, handler.Requests.Count);
    }

    [Fact]
    public void Required_reservation_is_explicit_per_model()
    {
        Assert.Equal(0.04m, GeminiEngineeringInspection.RequiredReservationUsd(GeminiSecondOpinionProvider.Model));
        Assert.Equal(0.05m, GeminiEngineeringInspection.RequiredReservationUsd(GeminiSecondOpinionProvider.AlternateModel));
        // Unchanged single-request advisory estimate.
        Assert.Equal(0.00004m, GeminiSecondOpinionProvider.EstimateUsd(GeminiSecondOpinionProvider.Model, 100, 10));
    }
}
