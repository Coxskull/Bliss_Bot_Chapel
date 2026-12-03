using System.Net;
using System.Text;
using System.Text.Json;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class GeminiSecondOpinionProviderTests
{
    private sealed class Handler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.1-flash-lite:generateContent", request.RequestUri!.AbsoluteUri);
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
        {"responseId":"fixture-response","candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"Check the deployment receipt."}]}}],"usageMetadata":{"promptTokenCount":100,"candidatesTokenCount":20,"thoughtsTokenCount":10}}
        """;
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
    [InlineData("{\"candidates\":[{\"finishReason\":\"MAX_TOKENS\"}]}")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"functionCall\":{}}]}}]}")]
    public async Task Incomplete_or_non_text_response_is_rejected(string body)
    {
        var handler = new Handler(body);
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<AiProviderException>(() => new GeminiSecondOpinionProvider(client).ReviewAsync("Review", "fixture-key", .01m, default));
        Assert.Equal(1, handler.Calls);
    }
}
