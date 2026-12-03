using System.Net;
using System.Text;
using System.Text.Json;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class GeminiSecondOpinionProviderTests
{
    private sealed class Handler(string body, HttpStatusCode status = HttpStatusCode.OK, string expectedModel = GeminiSecondOpinionProvider.Model) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/" + expectedModel + ":generateContent", request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture-key", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            var content = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("fixture-key", content);
            using var json = JsonDocument.Parse(content);
            Assert.Equal(1024, json.RootElement.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
            Assert.False(json.RootElement.TryGetProperty("tools", out _));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
    private const string Valid = """
        {"modelVersion":"gemini-3.1-flash-lite","responseId":"fixture-response","candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"Check the deployment receipt."}]}}],"usageMetadata":{"promptTokenCount":100,"candidatesTokenCount":20,"thoughtsTokenCount":10}}
        """;
    [Fact]
    public void Initial_topics_are_bounded_and_non_customer_specific()
    {
        Assert.NotNull(GeminiSecondOpinionProvider.PromptForTopic("STARTER_FULFILLMENT"));
        Assert.NotNull(GeminiSecondOpinionProvider.PromptForTopic("MERCHANT_QUALIFICATION"));
        Assert.NotNull(GeminiSecondOpinionProvider.PromptForTopic("CREATIVE_REVIEW"));
        Assert.Null(GeminiSecondOpinionProvider.PromptForTopic("arbitrary customer context"));
    }
    [Fact]
    public void Evidence_is_bounded_digest_bound_and_optional_for_existing_topics()
    {
        const string topic = "MERCHANT_QUALIFICATION";
        const string evidence = "Four private presentations held; no external delivery or orders verified.";
        static string Digest(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        var digest = Digest(evidence);
        var prompt = GeminiSecondOpinionProvider.EvidenceBoundPrompt(topic, evidence, digest);
        Assert.NotNull(prompt);
        Assert.Contains(evidence, prompt);
        Assert.Contains(digest, prompt);
        Assert.Equal(GeminiSecondOpinionProvider.PromptForTopic(topic), GeminiSecondOpinionProvider.EvidenceBoundPrompt(topic, null, null));
        Assert.Null(GeminiSecondOpinionProvider.EvidenceBoundPrompt(topic, evidence, null));
        Assert.Null(GeminiSecondOpinionProvider.EvidenceBoundPrompt(topic, null, digest));
        Assert.Null(GeminiSecondOpinionProvider.EvidenceBoundPrompt(topic, evidence + " altered", digest));
        Assert.Null(GeminiSecondOpinionProvider.EvidenceBoundPrompt("arbitrary", evidence, digest));
        var tooLong = new string('x', 4001);
        Assert.Null(GeminiSecondOpinionProvider.EvidenceBoundPrompt(topic, tooLong, Digest(tooLong)));
    }

    [Fact]
    public void Diagnostics_never_return_raw_exception_details()
    {
        Assert.Equal("GEMINI_HTTP_429", GeminiSecondOpinionProvider.SafeFailureCode(new AiProviderException("GEMINI_HTTP_429")));
        Assert.Equal("GEMINI_PROVIDER_FAILURE", GeminiSecondOpinionProvider.SafeFailureCode(new AiProviderException("private upstream body")));
        Assert.Equal("GEMINI_TIMEOUT", GeminiSecondOpinionProvider.SafeFailureCode(new OperationCanceledException("private")));
        Assert.Equal("GEMINI_CALL_INTERRUPTED", GeminiSecondOpinionProvider.SafeFailureCode(new OperationCanceledException(), true));
        Assert.Equal("GEMINI_TRANSPORT_FAILURE", GeminiSecondOpinionProvider.SafeFailureCode(new HttpRequestException("private URL")));
        Assert.Equal("GEMINI_UNCLASSIFIED_FAILURE", GeminiSecondOpinionProvider.SafeFailureCode(new Exception("private")));
    }

    [Theory]
    [InlineData("MAX_TOKENS", "GEMINI_OUTPUT_TOKEN_LIMIT")]
    [InlineData("SAFETY", "GEMINI_OUTPUT_SAFETY_BLOCKED")]
    [InlineData("OTHER", "GEMINI_INCOMPLETE_OUTPUT")]
    public async Task Noncompleted_responses_are_classified_but_not_accepted(string reason, string expected)
    {
        var handler = new Handler(Valid.Replace("\"STOP\"", "\"" + reason + "\""));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<AiProviderException>(() => new GeminiSecondOpinionProvider(client).ReviewAsync("Review", "fixture-key", .01m, default));
        Assert.Equal(expected, GeminiSecondOpinionProvider.SafeFailureCode(error));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Explicit_alternate_is_single_dispatch_and_uses_its_own_metered_rates()
    {
        var model = GeminiSecondOpinionProvider.AlternateModel;
        var handler = new Handler(Valid.Replace(GeminiSecondOpinionProvider.Model, model), expectedModel: model);
        using var client = new HttpClient(handler);
        var result = await new GeminiSecondOpinionProvider(client, model).ReviewAsync("Review public evidence.", "fixture-key", .01m, default);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(.000105m, result.MeteredEstimateUsd);
        Assert.Null(result.ActualUsd);
    }

    [Fact]
    public async Task No_implicit_fallback_or_unapproved_model_dispatch()
    {
        var handler = new Handler("private upstream error", HttpStatusCode.ServiceUnavailable);
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<AiProviderException>(() => new GeminiSecondOpinionProvider(client).ReviewAsync("Review", "fixture-key", .01m, default));
        Assert.Equal("GEMINI_HTTP_503", error.Code);
        Assert.Equal(1, handler.Calls);
        Assert.Null(GeminiSecondOpinionProvider.AuthorizedModel("unapproved-model"));
        await Assert.ThrowsAsync<AiProviderException>(() => new GeminiSecondOpinionProvider(client, "unapproved-model").ReviewAsync("Review", "fixture-key", .01m, default));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Mismatched_response_model_is_rejected()
    {
        var handler = new Handler(Valid.Replace("gemini-3.1-flash-lite", "other-model"));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<AiProviderException>(() => new GeminiSecondOpinionProvider(client).ReviewAsync("Review", "fixture-key", .01m, default));
        Assert.Equal("GEMINI_MODEL_MISMATCH", error.Code);
        Assert.Equal(1, handler.Calls);
    }
    [Fact]
    public async Task Returns_advisory_text_and_conservative_metered_cost()
    {
        var handler = new Handler(Valid);
        using var client = new HttpClient(handler);
        var result = await new GeminiSecondOpinionProvider(client).ReviewAsync("Review a public deployment checklist.", "fixture-key", .01m, default);
        Assert.Equal(1, handler.Calls);
        Assert.Equal("Check the deployment receipt.", result.Text);
        Assert.Equal("fixture-response", result.ResponseId);
        Assert.Equal(100, result.InputTokens);
        Assert.Equal(30, result.OutputTokens);
        Assert.Equal(.000070m, result.MeteredEstimateUsd);
        Assert.Null(result.ActualUsd);
    }
    [Fact]
    public async Task No_reservation_or_credential_echo_means_no_dispatch()
    {
        var handler = new Handler(Valid);
        using var client = new HttpClient(handler);
        var provider = new GeminiSecondOpinionProvider(client);
        Assert.Equal("GEMINI_RESERVATION_REQUIRED", (await Assert.ThrowsAsync<AiProviderException>(() => provider.ReviewAsync("Review", "fixture-key", 0m, default))).Code);
        Assert.Equal("GEMINI_PROMPT_INVALID", (await Assert.ThrowsAsync<AiProviderException>(() => provider.ReviewAsync("Review fixture-key", "fixture-key", .01m, default))).Code);
        Assert.Equal(0, handler.Calls);
    }
    [Fact]
    public async Task Provider_rejection_is_not_retried_or_echoed()
    {
        var handler = new Handler("private upstream error", HttpStatusCode.TooManyRequests);
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<AiProviderException>(() => new GeminiSecondOpinionProvider(client).ReviewAsync("Review", "fixture-key", .01m, default));
        Assert.Equal("GEMINI_HTTP_429", error.Code);
        Assert.Equal(1, handler.Calls);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"modelVersion\":\"gemini-3.1-flash-lite\",\"candidates\":[{\"finishReason\":\"MAX_TOKENS\"}]}")]
    [InlineData("{\"modelVersion\":\"gemini-3.1-flash-lite\",\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"functionCall\":{}}]}}]}")]
    public async Task Incomplete_or_non_text_response_is_rejected(string body)
    {
        var handler = new Handler(body);
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<AiProviderException>(() => new GeminiSecondOpinionProvider(client).ReviewAsync("Review", "fixture-key", .01m, default));
        Assert.Equal(1, handler.Calls);
    }
}
