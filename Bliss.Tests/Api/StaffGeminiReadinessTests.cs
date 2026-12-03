using System.Net;
using System.Text;
using Bliss.Api.Controllers;

namespace Bliss.Tests.Api;

public sealed class StaffGeminiReadinessTests
{
    private sealed class Handler(string body, HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.1-flash-lite", request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture-key", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            Assert.Null(request.Content);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("{\"name\":\"models/gemini-3.1-flash-lite\",\"supportedGenerationMethods\":[\"generateContent\"]}", true)]
    [InlineData("{\"name\":\"models/other\",\"supportedGenerationMethods\":[\"generateContent\"]}", false)]
    [InlineData("{\"name\":\"models/gemini-3.1-flash-lite\",\"supportedGenerationMethods\":[\"countTokens\"]}", false)]
    public async Task Exact_model_and_method_required(string body, bool expected)
    {
        var handler = new Handler(body, HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        Assert.Equal(expected, await StaffGeminiReadinessController.VerifyModelAsync(client, "fixture-key", default));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Invalid_key_never_dispatches_and_rejection_is_not_retried()
    {
        var handler = new Handler("private error", HttpStatusCode.Forbidden);
        using var client = new HttpClient(handler);
        Assert.False(await StaffGeminiReadinessController.VerifyModelAsync(client, "", default));
        Assert.Equal(0, handler.Calls);
        Assert.False(await StaffGeminiReadinessController.VerifyModelAsync(client, "fixture-key", default));
        Assert.Equal(1, handler.Calls);
    }
}
