using System.Text.Json;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class GeminiSecondOpinionTests
{
    [Fact]
    public void Bounded_topics_do_not_accept_arbitrary_context()
    {
        Assert.NotNull(GeminiSecondOpinion.Prompt("MERCHANT_QUALIFICATION"));
        Assert.Null(GeminiSecondOpinion.Prompt("arbitrary customer data"));
    }
    [Fact]
    public void Usage_is_estimated_including_thinking_not_claimed_as_actual_invoice()
    {
        using var doc=JsonDocument.Parse("""{"modelVersion":"gemini-3.5-flash-lite","responseId":"response-123","candidates":[{"finishReason":"STOP","content":{"parts":[{"thought":true,"text":"internal"},{"text":"Review evidence."}]}}],"usageMetadata":{"promptTokenCount":100,"candidatesTokenCount":20,"thoughtsTokenCount":10}}""");
        var reply=GeminiSecondOpinion.Parse(doc.RootElement);
        Assert.Equal("Review evidence.",reply.Text);
        Assert.Equal(100,reply.InputTokens);
        Assert.Equal(30,reply.OutputTokens);
        Assert.Equal(0.000105m,reply.MeteredEstimateUsd);
    }
    [Fact]
    public void Unexpected_model_is_rejected()
    {
        using var doc=JsonDocument.Parse("""{"modelVersion":"unexpected"}""");
        Assert.Throws<AiProviderException>(()=>GeminiSecondOpinion.Parse(doc.RootElement));
    }
}
