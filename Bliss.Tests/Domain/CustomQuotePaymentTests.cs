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
    [InlineData("ACCEPTANCE_TIME_INVALID")]
    public void Unpayable_offers_are_refused_with_a_reason(string code)
    {
        var plan = code switch
        {
            "NOT_ACCEPTED" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, null, 2, Now, 1),
            "NOT_CURRENT_VERSION" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 3, Now, 1),
            "EXPIRED" => CustomQuotePayment.Plan(Offer(validFor: TimeSpan.Zero), OfferId, Digest, Now.AddMinutes(-5), 2, Now, 1),   // accepted, then expired
            "OFFER_EXPIRES_BEFORE_MINIMUM_SESSION" => CustomQuotePayment.Plan(Offer(validFor: TimeSpan.FromMinutes(29)), OfferId, Digest, Now, 2, Now, 1),
            "PROVIDER_CURRENCY_NOT_CONFIGURED" => CustomQuotePayment.Plan(Offer(currency: "THB"), OfferId, Digest, Now, 2, Now, 1),
            "BINDING_DIGEST_REQUIRED" => CustomQuotePayment.Plan(Offer(), OfferId, "ABC", Now, 2, Now, 1),
            "INVALID_REQUEST" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 0),
            "PROVIDER_NOT_SUPPORTED" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 1, "PAYPAL"),
            "ACCEPTANCE_TIME_INVALID" => CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now.AddMinutes(1), 2, Now, 1),   // accepted in the future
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

    [Fact]
    public void Acceptance_must_fall_inside_the_offer_and_not_after_now()
    {
        Assert.Equal("ACCEPTANCE_TIME_INVALID", CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now.AddHours(-2), 2, Now, 1).RefusalCode);   // before issue
        Assert.Equal(PaymentPlanStatus.Ready, CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now.AddHours(-1), 2, Now, 1).Status);
        // The rounded whole-second expiry is what must satisfy the provider minimum.
        var edge = new DateTimeOffset(2026, 12, 11, 8, 0, 0, 500, TimeSpan.Zero);
        var offer = Offer(validFor: TimeSpan.FromMinutes(30)) with { ExpiresAt = QuoteBinding.WholeSeconds(edge.AddMinutes(30)) };
        Assert.Equal("OFFER_EXPIRES_BEFORE_MINIMUM_SESSION", CustomQuotePayment.Plan(offer, OfferId, Digest, Now, 2, edge, 1).RefusalCode);
    }

    [Fact]
    public void Window_is_rechecked_immediately_before_the_provider_request()
    {
        var expires = Now.AddMinutes(40);
        Assert.True(CustomQuotePayment.WindowStillValid(expires, Now.AddMinutes(8)));
        Assert.False(CustomQuotePayment.WindowStillValid(expires, Now.AddMinutes(9)));   // < 30 min + 2 min margin left
    }

    [Theory]
    [InlineData("https://app.alphacreativecontent.com", "https://app.alphacreativecontent.com")]
    [InlineData("https://APP.AlphaCreativeContent.com/", "https://app.alphacreativecontent.com")]
    [InlineData("https://alphacreativecontent.com", "https://alphacreativecontent.com")]
    [InlineData("https://app.alphacreativecontent.com:443", "https://app.alphacreativecontent.com")]
    [InlineData("http://app.alphacreativecontent.com", null)]
    [InlineData("https://app.alphacreativecontent.com:8443", null)]
    [InlineData("https://attacker.example", null)]
    [InlineData("https://app.alphacreativecontent.com.attacker.example", null)]
    [InlineData("https://user@app.alphacreativecontent.com", null)]
    [InlineData("https://app.alphacreativecontent.com/other", null)]
    [InlineData("https://app.alphacreativecontent.com/?next=x", null)]
    [InlineData("https://app.alphacreativecontent.com/#x", null)]
    [InlineData("app.alphacreativecontent.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Return_origin_is_only_an_exact_authorized_company_origin(string? configured, string? expected)
    {
        Assert.Equal(expected, CustomQuotePayment.AuthorizedReturnOrigin(configured));
        var plan = CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 1);
        if (expected is null)
            Assert.Throws<ArgumentException>(() => CustomQuotePayment.RequestSnapshot(plan, configured!));
        else
            Assert.Contains("\"success_url\":\"" + expected + "/advertiser-dashboard.html?custom_quote_checkout=returned\"",
                CustomQuotePayment.RequestSnapshot(plan, configured!));
    }

    [Fact]
    public void Request_snapshot_is_complete_canonical_and_identical_on_retry()
    {
        var plan = CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 1);
        var a = CustomQuotePayment.RequestSnapshot(plan);
        Assert.Equal(a, CustomQuotePayment.RequestSnapshot(CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 1)));
        foreach (var needle in new[] { "\"unit_amount\":1344000", "\"currency\":\"php\"", "\"idempotency_key\":\"alpha-cq-", "\"expires_at\":",
                     "\"client_reference_id\":\"" + OfferId.ToString("D") + "\"", "\"alpha_binding_digest\":\"" + Digest + "\"", "\"payment_intent_metadata\"" })
            Assert.Contains(needle, a);
        Assert.Matches("^[0-9a-f]{64}$", CustomQuotePayment.Sha256(a));
        Assert.NotEqual(a, CustomQuotePayment.RequestSnapshot(CustomQuotePayment.Plan(Offer(), OfferId, Digest, Now, 2, Now, 2)));
        Assert.Throws<InvalidOperationException>(() => CustomQuotePayment.RequestSnapshot(CustomQuotePayment.Plan(Offer(), OfferId, Digest, null, 2, Now, 1)));
    }

    [Fact]
    public void A_new_attempt_is_never_allocated_while_the_previous_is_unknown_open_pending_or_paid()
    {
        AttemptHistory H(int n, bool bound, params AttemptEvent[] e) => new(n, Now.AddHours(-1), bound, e.ToHashSet());
        Assert.Equal((AttemptAction.CreateNew, 1), Pair(CustomQuotePayment.NextAttempt([], Now)));
        Assert.Equal((AttemptAction.RetrySameAttempt, 1), Pair(CustomQuotePayment.NextAttempt([H(1, false)], Now)));          // creation unknown
        Assert.Equal("HOLD_FOR_RECONCILIATION", CustomQuotePayment.NextAttempt([H(1, false)], Now.AddHours(24)).RefusalCode);    // key retention elapsed
        Assert.Equal((AttemptAction.ReuseOpenSession, 1), Pair(CustomQuotePayment.NextAttempt([H(1, true)], Now)));            // open session
        Assert.Equal("PREVIOUS_ATTEMPT_PAYMENT_PENDING", CustomQuotePayment.NextAttempt([H(1, true, AttemptEvent.PaymentPending)], Now).RefusalCode);
        Assert.Equal("PAYMENT_LINKED_OR_SETTLED", CustomQuotePayment.NextAttempt([H(1, true, AttemptEvent.PaymentLinked)], Now).RefusalCode);
        Assert.Equal("HELD_FOR_RECONCILIATION", CustomQuotePayment.NextAttempt([H(1, false, AttemptEvent.HeldForReconciliation)], Now).RefusalCode);
        // A late payment held on an earlier, closed attempt still blocks a new attempt after the latest one closed.
        Assert.Equal("HELD_FOR_RECONCILIATION", CustomQuotePayment.NextAttempt(
            [H(1, true, AttemptEvent.SessionExpiredUnpaid, AttemptEvent.HeldForReconciliation), H(2, true, AttemptEvent.SessionExpiredUnpaid)], Now).RefusalCode);
        Assert.Equal((AttemptAction.CreateNew, 2), Pair(CustomQuotePayment.NextAttempt([H(1, true, AttemptEvent.SessionExpiredUnpaid)], Now)));
        Assert.Equal((AttemptAction.CreateNew, 2), Pair(CustomQuotePayment.NextAttempt([H(1, false, AttemptEvent.CreationFailedConfirmed)], Now)));
        Assert.Equal("MAXIMUM_ATTEMPTS", CustomQuotePayment.NextAttempt([H(5, true, AttemptEvent.SessionExpiredUnpaid)], Now).RefusalCode);
        // A linkage on ANY earlier attempt blocks a new one.
        Assert.Equal("PAYMENT_LINKED_OR_SETTLED", CustomQuotePayment.NextAttempt(
            [H(1, true, AttemptEvent.PaymentLinked), H(2, true, AttemptEvent.SessionExpiredUnpaid)], Now).RefusalCode);
        foreach (var e in Enum.GetValues<AttemptEvent>()) Assert.Equal(e, AttemptEvents.Parse(AttemptEvents.Code(e)));
    }

    private static (AttemptAction, int) Pair(AttemptDecision d) => (d.Action, d.Attempt);
}
