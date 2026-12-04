using Bliss.Api.Operations;
using System.Text.Json;

namespace Bliss.Tests.Api;

public sealed class GeminiEngineeringResultLinkTests
{
    [Fact]
    public void Valid_receipt_lineage_is_preserved()
    {
        var receiptId = Guid.NewGuid();
        var hash = new string('a', 64);
        var evidence = JsonSerializer.Serialize(new { recommendation = new {
            receiptId, evidenceSha256 = hash, providerResponseId = "fixture-response", advice = "Review the result."
        } });
        var link = GeminiEngineeringResultLink.Parse(evidence);
        Assert.NotNull(link);
        Assert.Equal(receiptId, link.ReceiptId);
        Assert.Equal(hash, link.EvidenceSha256);
        Assert.Equal("fixture-response", link.ProviderResponseId);
        Assert.Equal("Review the result.", link.Advice);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"recommendation\":null}")]
    [InlineData("{\"recommendation\":{},\"recommendation\":{}}")]
    [InlineData("{\"recommendation\":{\"receiptId\":\"not-a-guid\"}}")]
    public void Invalid_lineage_is_denied(string? evidence) =>
        Assert.Null(GeminiEngineeringResultLink.Parse(evidence));
}
