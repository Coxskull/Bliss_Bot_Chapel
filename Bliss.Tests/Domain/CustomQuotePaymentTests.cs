using System.Text.RegularExpressions;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Migrations;

namespace Bliss.Tests.Domain;

// Issue #891 stage 5 (offline): payment instruction planning and observation recording, provider-neutral, no calls.
public sealed class CustomQuotePaymentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid OfferId = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly string Digest = new('a', 64);

    private static QuoteOffer Offer(long amount = 1_344_000, string currency = "PHP", TimeSpan? validFor = null, int version = 2) =>
        new(Guid.Parse("22222222-2222-4222-8222-222222222222"), version, Guid.Parse("44444444-4444-4444-8444-444444444444"),
            "AQ-222222222222-V2", amount, currency, Now.AddHours(-1), Now.Add(validFor ?? TimeSpan.FromDays(14)));

    [Fact]
    public void Accepted_current_offer_plans_an_exact_bound_instruction()
    {
        var plan = CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now.AddMinutes(-5), 2, Now, 1);
        Assert.Equal(PaymentPlanStatus.Ready, plan.Status);
        Assert.Equal((1_344_000L, "php"), (plan.ProviderAmount, plan.ProviderCurrency));
        Assert.Equal("alpha-cq-aaaaaaaa000040008000000000000001-a1", plan.ProviderIdempotencyKey);
        Assert.Equal(Now.AddHours(24), plan.ProviderSessionExpiresAt);   // capped at the provider maximum
        Assert.Equal(OfferId.ToString("D"), plan.Metadata["alpha_offer_id"]);
        Assert.Equal("22222222-2222-4222-8222-222222222222", plan.Metadata["alpha_quote_id"]);
        Assert.Equal("2", plan.Metadata["alpha_quote_version"]);
        Assert.Equal(Digest, plan.Metadata["alpha_binding_digest"]);
        Assert.Equal("AQ-222222222222-V2", plan.Metadata["alpha_order_reference"]);
        // Never outlives the offer.
        Assert.Equal(Now.AddHours(2), CustomQuotePayment.Plan(Offer(validFor: TimeSpan.FromHours(2)), OfferId, Digest, Now, 2, Now, 1).ProviderSessionExpiresAt);
        // A retry is a distinct, deterministic attempt key.
        Assert.Equal("alpha-cq-aaaaaaaa000040008000000000000001-a2", CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 2).ProviderIdempotencyKey);
    }

    [Theory]
    [InlineData("NOT_ACCEPTED")]
    [InlineData("NOT_CURRENT_VERSION")]
    [InlineData("EXPIRED")]
    [InlineData("OFFER_EXPIRES_BEFORE_MINIMUM_SESSION")]
    [InlineData("PROVIDER_CURRENCY_NOT_CONFIGURED")]
    [InlineData("BINDING_DIGEST_REQUIRED")]
    [InlineData("INVALID_REQUEST")]
    [InlineData("PROVIDER_NOT_SUPPORTED")]
    [InlineData("PROVIDER_MAXIMUM_EXCEEDED")]
    public void Unpayable_offers_are_refused_with_a_reason(string code)
    {
        var plan = code switch
        {
            "NOT_ACCEPTED" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, null, 2, Now, 1),
            "NOT_CURRENT_VERSION" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 3, Now, 1),
            "EXPIRED" => CustomQuotePayment.Plan(Offer(validFor: TimeSpan.Zero), OfferId, Digest, Now, 2, Now, 1),
            "OFFER_EXPIRES_BEFORE_MINIMUM_SESSION" => CustomQuotePayment.Plan(Offer(validFor: TimeSpan.FromMinutes(29)), OfferId, Digest, Now, 2, Now, 1),
            "PROVIDER_CURRENCY_NOT_CONFIGURED" => CustomQuotePayment.Plan(Offer(currency: "THB"), OfferId, Digest, Now, 2, Now, 1),
            "BINDING_DIGEST_REQUIRED" => CustomQuotePayment.Plan(Offer(), OfferId, "ABC", Now, 2, Now, 1),
            "INVALID_REQUEST" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 0),
            "PROVIDER_NOT_SUPPORTED" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 1, "PAYPAL"),
            _ => CustomQuotePayment.Plan(Offer(amount: 1_000_000_000), OfferId, Digest, Now, 2, Now, 1),
        };
        Assert.Equal((PaymentPlanStatus.Refused, code), (plan.Status, plan.RefusalCode));
        Assert.Equal(0, plan.ProviderAmount);
        Assert.Empty(plan.Metadata);
    }

    [Fact]
    public void Observation_outcomes_are_exactly_the_stored_vocabulary()
    {
        var stored = Regex.Match(CustomQuotePersistence.UpSql, @"outcome IN \(([^)]*)\)").Groups[1].Value
            .Split(',').Select(x => x.Trim().Trim('\'', '\n', '\r', ' ')).Where(x => x.Length > 0).ToHashSet();
        Assert.Equal(12, stored.Count);
        var mapped = Enum.GetValues<ReceiptOutcome>().Select(CustomQuotePayment.ObservationOutcome).Where(x => x is not null).ToHashSet();
        Assert.True(stored.SetEquals(mapped!), "every recordable matcher outcome maps to exactly the stored vocabulary");
        Assert.Null(CustomQuotePayment.ObservationOutcome(ReceiptOutcome.NotAccepted));
    }
}
