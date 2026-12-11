using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// Issue #891 stage 4: customer acceptance is default-off, derives state from server records only, takes no client
// amount, currency, identity or time, and is closed through the real HTTP pipeline while off.
public sealed class CustomQuoteAcceptanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Acceptance_is_off_by_default()
    {
        Assert.False(CustomQuoteAcceptance.Enabled(new ConfigurationBuilder().Build()));
        Assert.True(CustomQuoteAcceptance.Enabled(new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(CustomQuoteAcceptance.EnabledKey, "true")]).Build()));
    }

    [Fact]
    public void State_is_accepted_superseded_expired_or_awaiting()
    {
        Assert.Equal("ACCEPTED", CustomQuoteAcceptance.State(true, 1, 2, Now.AddDays(-1), Now));
        Assert.Equal("SUPERSEDED", CustomQuoteAcceptance.State(false, 1, 2, Now.AddDays(1), Now));
        Assert.Equal("EXPIRED", CustomQuoteAcceptance.State(false, 2, 2, Now, Now));
        Assert.Equal("AWAITING_ACCEPTANCE", CustomQuoteAcceptance.State(false, 2, 2, Now.AddSeconds(1), Now));
    }

    [Fact]
    public void Accept_request_carries_no_amount_currency_identity_or_time()
    {
        var names = typeof(AdvertiserCustomQuotesController.AcceptRequest).GetProperties().Select(p => p.Name).ToArray();
        Assert.Equal(["OfferId", "OfferDigest", "IdempotencyKey", "AcceptedExactTerms"], names);
    }

    [Fact]
    public async Task Customer_endpoints_are_closed_while_off()
    {
        await using var factory = new AdvertiserPrivacyHttpFactory(operatorReviewEnabled: true);
        var body = new { offerId = Guid.NewGuid(), offerDigest = new string('a', 64), idempotencyKey = Guid.NewGuid(), acceptedExactTerms = true };
        foreach (var (subject, mode) in new[] { ("fixture-b", "pending"), ("fixture-operator", "operator") })
        {
            using var client = factory.CreateSecureClient();
            client.DefaultRequestHeaders.Add("X-Fixture-Subject", subject);
            client.DefaultRequestHeaders.Add("X-Fixture-Mode", mode);
            using var session = await client.GetAsync("/api/auth/session");
            using var json = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", json.RootElement.GetProperty("csrfToken").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/advertisers/my-custom-quotes")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/advertisers/my-custom-quotes/accept", body)).StatusCode);
        }
    }
}
