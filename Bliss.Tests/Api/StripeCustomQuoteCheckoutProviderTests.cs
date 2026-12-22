using System.Net;
using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// Issue #891 stage 5: the Stripe adapter turns the persisted snapshot into exactly the Checkout Session parameters, is
// inert without the owner-provisioned restricted key, classifies provider answers conservatively, and reads sessions.
// No network: no request is made in these tests.
public sealed class StripeCustomQuoteCheckoutProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid OfferId = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static string Snapshot()
    {
        var offer = new QuoteOffer(Guid.Parse("22222222-2222-4222-8222-222222222222"), 2, Guid.NewGuid(), "AQ-222222222222-V2", 1_344_000, "PHP",
            Now.AddHours(-1), Now.AddDays(14));
        return CustomQuotePayment.RequestSnapshot(CustomQuotePayment.Plan(offer, OfferId, new string('a', 64), Now.AddMinutes(-5), 2, Now, 1));
    }

    [Fact]
    public void Form_fields_are_exactly_the_persisted_request()
    {
        var (key, fields) = StripeCustomQuoteCheckoutProvider.FormFields(Snapshot());
        var map = fields.ToDictionary(x => x.Key, x => x.Value);
        Assert.Equal("alpha-cq-aaaaaaaa000040008000000000000001-a1", key);
        Assert.Equal("payment", map["mode"]);
        Assert.Equal(OfferId.ToString("D"), map["client_reference_id"]);
        Assert.Equal(("php", "1344000", "1"), (map["line_items[0][price_data][currency]"], map["line_items[0][price_data][unit_amount]"], map["line_items[0][quantity]"]));
        Assert.Equal(Now.AddHours(24).ToUnixTimeSeconds().ToString(), map["expires_at"]);
        Assert.Equal(new string('a', 64), map["metadata[alpha_binding_digest]"]);
        Assert.Equal(new string('a', 64), map["payment_intent_data[metadata][alpha_binding_digest]"]);
        Assert.Equal(OfferId.ToString("D"), map["payment_intent_data[metadata][alpha_offer_id]"]);
        Assert.StartsWith("https://app.alphacreativecontent.com/advertiser-dashboard.html?custom_quote_checkout=", map["success_url"]);
        Assert.DoesNotContain(map.Keys, k => k.Contains("price]") && !k.Contains("price_data"));   // never a fixed Price object
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => StripeCustomQuoteCheckoutProvider.FormFields("not json"));
        Assert.ThrowsAny<Exception>(() => StripeCustomQuoteCheckoutProvider.FormFields("{\"schema\":\"other\"}"));
        Assert.Throws<ArgumentException>(() => CustomQuotePayment.RequestSnapshot(
            CustomQuotePayment.Plan(new QuoteOffer(Guid.NewGuid(), 1, Guid.NewGuid(), "AQ", 100, "PHP", Now.AddHours(-1), Now.AddDays(1)), OfferId,
                new string('a', 64), Now, 1, Now, 1), "http://insecure.example"));
    }

    [Fact]
    public void Provider_is_inert_without_the_restricted_checkout_key()
    {
        IConfiguration Config(string? key) => new ConfigurationBuilder().AddInMemoryCollection(key is null
            ? Array.Empty<KeyValuePair<string, string?>>()
            : new[] { new KeyValuePair<string, string?>(StripeCustomQuoteCheckoutProvider.KeySetting, key) }).Build();
        Assert.False(new StripeCustomQuoteCheckoutProvider(new HttpClient(), Config(null)).Configured);
        Assert.False(new StripeCustomQuoteCheckoutProvider(new HttpClient(), Config("sk_live_" + new string('x', 30))).Configured);   // never a full secret key
        Assert.True(new StripeCustomQuoteCheckoutProvider(new HttpClient(), Config("rk_test_" + new string('x', 30))).Configured);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"id\":\"cs_test_1\",\"url\":\"https://checkout.stripe.com/c/pay/cs_test_1\"}", CheckoutCreationStatus.Created)]
    [InlineData(HttpStatusCode.OK, "{\"id\":\"pi_1\"}", CheckoutCreationStatus.Unknown)]
    [InlineData(HttpStatusCode.BadRequest, "{}", CheckoutCreationStatus.Rejected)]
    [InlineData(HttpStatusCode.Forbidden, "{}", CheckoutCreationStatus.Rejected)]
    [InlineData(HttpStatusCode.Conflict, "{}", CheckoutCreationStatus.Unknown)]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", CheckoutCreationStatus.Unknown)]
    [InlineData(HttpStatusCode.InternalServerError, "{}", CheckoutCreationStatus.Unknown)]
    public void Provider_answers_are_classified_conservatively(HttpStatusCode status, string body, CheckoutCreationStatus expected) =>
        Assert.Equal(expected, StripeCustomQuoteCheckoutProvider.Classify(status, body).Status);

    [Fact]
    public void Session_read_distinguishes_session_and_payment_intent_identities()
    {
        var state = StripeCustomQuoteCheckoutProvider.ParseSession("""
            {"object":"checkout.session","id":"cs_test_1","status":"complete","payment_status":"paid","amount_total":1344000,"currency":"php",
             "livemode":false,"client_reference_id":"aaaaaaaa-0000-4000-8000-000000000001","url":null,
             "metadata":{"alpha_offer_id":"aaaaaaaa-0000-4000-8000-000000000001"},
             "payment_intent":{"id":"pi_test_9","status":"succeeded","metadata":{"alpha_offer_id":"aaaaaaaa-0000-4000-8000-000000000001"},
               "latest_charge":{"id":"ch_1","status":"succeeded","paid":true,"created":1765440000,"disputed":false,"refunded":false,"amount_refunded":0}}}
            """);
        Assert.Null(state.ReversalHold);
        Assert.True(state.Found);
        Assert.Equal(("complete", "paid", "pi_test_9", "succeeded"), (state.Status, state.PaymentStatus, state.PaymentIntentId, state.PaymentIntentStatus));
        Assert.Equal((1_344_000L, "php", false), (state.AmountTotal, state.Currency, state.LiveMode));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1765440000), state.PaidAt);
        Assert.Equal(OfferId.ToString("D"), state.PaymentIntentMetadata["alpha_offer_id"]);
        var unpaid = StripeCustomQuoteCheckoutProvider.ParseSession("""{"object":"checkout.session","status":"expired","payment_status":"unpaid","amount_total":null,"payment_intent":null}""");
        Assert.Equal("expired", unpaid.Status);
        Assert.Null(unpaid.PaymentIntentId);
        Assert.Equal(0L, unpaid.AmountTotal);
        Assert.Null(unpaid.PaidAt);
    }

    // Independent money readback: session amount_subtotal and the expanded PaymentIntent's amount_received and currency are
    // projected separately from amount_total; anything absent stays null and is held by MoneyHold, never assumed equal.
    [Fact]
    public void Session_read_projects_independent_subtotal_and_received_money()
    {
        var state = StripeCustomQuoteCheckoutProvider.ParseSession("""
            {"object":"checkout.session","status":"complete","payment_status":"paid","amount_total":1344000,"amount_subtotal":1344000,"currency":"php",
             "payment_intent":{"id":"pi_test_9","status":"succeeded","amount_received":1344000,"currency":"php"}}
            """);
        Assert.Equal((1_344_000L, 1_344_000L, "php"), (state.AmountSubtotal, state.PaymentIntentAmountReceived, state.PaymentIntentCurrency));
        Assert.Null(state.MoneyHold());
        Assert.Equal("RECEIVED_AMOUNT_MISMATCH", (state with { PaymentIntentAmountReceived = 1_343_999 }).MoneyHold());
        Assert.Equal("RECEIVED_CURRENCY_MISMATCH", (state with { PaymentIntentCurrency = "usd" }).MoneyHold());
        Assert.Equal("SUBTOTAL_MISMATCH", (state with { AmountSubtotal = 1_344_001 }).MoneyHold());
        var bare = StripeCustomQuoteCheckoutProvider.ParseSession("""
            {"object":"checkout.session","status":"complete","payment_status":"paid","amount_total":1344000,"currency":"php","payment_intent":"pi_test_9"}
            """);
        Assert.Equal(((long?)null, (long?)null, (string?)null), (bare.AmountSubtotal, bare.PaymentIntentAmountReceived, bare.PaymentIntentCurrency));
        Assert.Equal("SUBTOTAL_MISSING", bare.MoneyHold());
        Assert.Equal("RECEIVED_AMOUNT_MISSING", (bare with { AmountSubtotal = 1_344_000 }).MoneyHold());
        Assert.Equal("RECEIVED_CURRENCY_MISSING", (bare with { AmountSubtotal = 1_344_000, PaymentIntentAmountReceived = 1_344_000 }).MoneyHold());
        Assert.Equal("SESSION_AMOUNT_MISSING", (state with { AmountTotal = 0 }).MoneyHold());
    }

    // Line-item readback: the expanded line_items list is projected only when complete (has_more false); its single line must
    // carry the persisted request's quantity, unit amount and currency, and line and session totals must equal quantity x unit.
    // The quantity is checked first: a different quantity is held even when the aggregate total agrees.
    [Fact]
    public void Session_read_projects_line_items_and_a_wrong_quantity_is_held_even_when_the_total_agrees()
    {
        var snapshot = Snapshot();
        using var request = System.Text.Json.JsonDocument.Parse(snapshot);
        var unit = request.RootElement.GetProperty("unit_amount").GetInt64();
        Assert.Equal(1, request.RootElement.GetProperty("quantity").GetInt64());
        string Body(string lines) => "{\"object\":\"checkout.session\",\"status\":\"complete\",\"payment_status\":\"paid\",\"amount_total\":"
            + unit + ",\"amount_subtotal\":" + unit + ",\"currency\":\"php\",\"line_items\":" + lines + "}";
        string Line(long quantity, long unitAmount, long total, string currency = "php") =>
            "{\"object\":\"item\",\"quantity\":" + quantity + ",\"amount_subtotal\":" + total + ",\"amount_total\":" + total
            + ",\"currency\":\"" + currency + "\",\"price\":{\"unit_amount\":" + unitAmount + ",\"currency\":\"" + currency + "\"}}";
        string LineList(params string[] items) => "{\"object\":\"list\",\"has_more\":false,\"data\":[" + string.Join(",", items) + "]}";

        var exact = StripeCustomQuoteCheckoutProvider.ParseSession(Body(LineList(Line(1, unit, unit))));
        Assert.Equal(new[] { new CheckoutLineItem(1, unit, unit, unit, "php") }, exact.LineItems!);
        Assert.Null(exact.LineItemHold(snapshot));

        // Same aggregate, different quantity: refused on the quantity.
        Assert.Equal("LINE_ITEM_QUANTITY_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(Body(LineList(Line(2, unit / 2, unit)))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_QUANTITY_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(Body(LineList(Line(unit, 1, unit)))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_QUANTITY_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(Body(LineList(Line(0, unit, unit)))).LineItemHold(snapshot));
        // Same aggregate split over two lines.
        Assert.Equal("LINE_ITEM_COUNT_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(
            Body(LineList(Line(1, unit - 100, unit - 100), Line(1, 100, 100)))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_COUNT_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(Body(LineList())).LineItemHold(snapshot));
        // Quantity right, unit amount wrong (a discount bringing the total back): refused on the unit amount.
        Assert.Equal("LINE_ITEM_UNIT_AMOUNT_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(Body(LineList(Line(1, unit + 100, unit)))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_CURRENCY_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(Body(LineList(Line(1, unit, unit, "usd")))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_AMOUNT_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(Body(LineList(Line(1, unit, unit - 1)))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_SESSION_TOTAL_MISMATCH", (exact with { AmountTotal = unit - 1 }).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_SESSION_TOTAL_MISMATCH", (exact with { Currency = "usd" }).LineItemHold(snapshot));

        // Absent, incomplete or malformed lists are missing evidence, never assumed to match.
        Assert.Null(StripeCustomQuoteCheckoutProvider.ParseSession(Body("null")).LineItems);
        Assert.Equal("LINE_ITEMS_MISSING", StripeCustomQuoteCheckoutProvider.ParseSession(Body("null")).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEMS_MISSING", StripeCustomQuoteCheckoutProvider.ParseSession(
            Body(LineList(Line(1, unit, unit)).Replace("\"has_more\":false", "\"has_more\":true"))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEMS_MISSING", StripeCustomQuoteCheckoutProvider.ParseSession(
            Body(LineList(Line(1, unit, unit)).Replace("\"has_more\":false,", ""))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEMS_MISSING", StripeCustomQuoteCheckoutProvider.ParseSession(Body("[1]")).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_QUANTITY_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(
            Body(LineList(Line(1, unit, unit).Replace("\"quantity\":1", "\"quantity\":\"1\"")))).LineItemHold(snapshot));
        Assert.Equal("LINE_ITEM_UNIT_AMOUNT_MISMATCH", StripeCustomQuoteCheckoutProvider.ParseSession(
            Body(LineList(Line(1, unit, unit).Replace("\"price\":{\"unit_amount\":" + unit + ",", "\"price\":{")))).LineItemHold(snapshot));
        Assert.Equal("REQUEST_SNAPSHOT_UNREADABLE", exact.LineItemHold("{}"));
        Assert.Equal("REQUEST_SNAPSHOT_UNREADABLE", exact.LineItemHold("not json"));
    }

    // Factory P1 (reversal evidence discarded): the Stripe Charge documents disputed, refunded and amount_refunded; a
    // partial refund leaves refunded=false. Any reversal, or absent/malformed evidence, is a hold.
    [Theory]
    [InlineData("\"disputed\":false,\"refunded\":false,\"amount_refunded\":0", null)]
    [InlineData("\"disputed\":false,\"refunded\":true,\"amount_refunded\":1344000", "REFUNDED")]
    [InlineData("\"disputed\":false,\"refunded\":false,\"amount_refunded\":672000", "PARTIALLY_REFUNDED")]
    [InlineData("\"disputed\":true,\"refunded\":false,\"amount_refunded\":0", "DISPUTED")]
    [InlineData("\"disputed\":true,\"refunded\":true,\"amount_refunded\":1344000", "DISPUTED")]
    [InlineData("\"refunded\":false,\"amount_refunded\":0", "REVERSAL_EVIDENCE_MISSING")]
    [InlineData("\"disputed\":false,\"amount_refunded\":0", "REVERSAL_EVIDENCE_MISSING")]
    [InlineData("\"disputed\":false,\"refunded\":false", "REVERSAL_EVIDENCE_MISSING")]
    [InlineData("\"disputed\":\"false\",\"refunded\":false,\"amount_refunded\":0", "REVERSAL_EVIDENCE_MISSING")]
    [InlineData("\"disputed\":false,\"refunded\":false,\"amount_refunded\":null", "REVERSAL_EVIDENCE_MISSING")]
    [InlineData("\"disputed\":false,\"refunded\":false,\"amount_refunded\":-1", "REVERSAL_EVIDENCE_MISSING")]
    public void Charge_reversal_evidence_is_preserved_and_fails_closed(string fields, string? expected)
    {
        var state = StripeCustomQuoteCheckoutProvider.ParseSession("""
            {"object":"checkout.session","status":"complete","payment_status":"paid","amount_total":1344000,"currency":"php","livemode":true,
             "payment_intent":{"id":"pi_1","status":"succeeded","latest_charge":{"id":"ch_1","status":"succeeded","paid":true,"created":1765440000,
            """ + fields + "}}}");
        Assert.Equal(expected, state.ReversalHold);
        Assert.Equal("REVERSAL_EVIDENCE_MISSING", StripeCustomQuoteCheckoutProvider.ParseSession(
            """{"object":"checkout.session","status":"complete","payment_status":"paid","payment_intent":"pi_1"}""").ReversalHold);
    }
}
