using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Controllers;
using Bliss.Infrastructure.Persistence;
using Bliss.Tests.Financials;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Bliss.Tests.Api;

public sealed class StarterStripeReceiptTests
{
    const string Secret = "whsec_fixture_not_a_real_secret";
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1795582000);
    static byte[] Payload(bool live = true, string payment = "paid", long amount = 14900,
        string link = StarterStripeReceipt.PaymentLinkId, string reference = "ALPHA-FIXTURE-001") =>
        JsonSerializer.SerializeToUtf8Bytes(new { id = "evt_fixture1", @object = "event", livemode = live,
            type = "checkout.session.completed", data = new { @object = new { @object = "checkout.session",
                id = "cs_live_fixture1", livemode = live, mode = "payment", status = "complete", payment_status = payment,
                payment_link = link, payment_intent = "pi_fixture1", currency = "usd", amount_total = amount, client_reference_id = reference } } });
    static string Sign(byte[] body, DateTimeOffset time)
    {
        var timestamp = time.ToUnixTimeSeconds();
        var raw = Encoding.UTF8.GetBytes(timestamp + ".").Concat(body).ToArray();
        return "t=" + timestamp + ",v1=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), raw));
    }
    [Fact]
    public void Raw_body_signature_and_timestamp_are_required()
    {
        var bytes = Payload();
        Assert.True(StarterStripeReceipt.Verify(bytes, Sign(bytes, Now), Secret, Now));
        Assert.False(StarterStripeReceipt.Verify(Payload(amount: 14899), Sign(bytes, Now), Secret, Now));
        Assert.False(StarterStripeReceipt.Verify(bytes, Sign(bytes, Now.AddSeconds(-301)), Secret, Now));
        Assert.False(StarterStripeReceipt.Verify(bytes, Sign(bytes, Now.AddSeconds(301)), Secret, Now));
        Assert.False(StarterStripeReceipt.Verify(bytes, Sign(bytes, Now), "whsec_wrong_fixture_key", Now));
    }
    [Fact]
    public void Receipt_conflict_is_not_a_successful_replay()
    {
        var stored = Assert.IsType<StarterStripeReceipt>(StarterStripeReceipt.Parse(Payload()));
        Assert.True(stored.MatchesStored(stored));
        Assert.True((stored with { EventId = "evt_followup", EventType = "checkout.session.async_payment_succeeded" }).MatchesStored(stored));
        Assert.False((stored with { EventType = "checkout.session.async_payment_succeeded" }).MatchesStored(stored));
        Assert.False((stored with { SessionId = "cs_live_other" }).MatchesStored(stored));
        Assert.False((stored with { PaymentIntentId = "pi_other" }).MatchesStored(stored));
        Assert.False((stored with { QuoteReference = null }).MatchesStored(stored));
        Assert.False((stored with { QuoteReference = "OTHER" }).MatchesStored(stored));
        Assert.False((stored with { AmountCents = 14899 }).MatchesStored(stored));
        Assert.False((stored with { Currency = "eur" }).MatchesStored(stored));
    }
    [FinancialPostgresFact]
    public async Task PostgreSQL_receipt_replay_is_durable_and_conflicts_fail_closed()
    {
        // No external provider calls. Exact disposable CI connection only.
        const string fixture = "Host=127.0.0.1;Port=5432;Database=financial_test;Username=postgres;Password=postgres";
        Assert.Equal(fixture, Environment.GetEnvironmentVariable("BLISS_FINANCIAL_TEST_POSTGRES"));
        var options = new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(fixture).Options;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:StarterStripeWebhook:Enabled"] = "true",
            ["Runtime:StarterStripeWebhook:SigningSecret"] = Secret
        }).Build();
        var suffix = Guid.NewGuid().ToString("N");
        var session = "cs_live_fixture_" + suffix;
        var intent = "pi_fixture_" + suffix;
        var evt = "evt_fixture_" + suffix;
        var quote = "fixture_" + suffix;
        byte[] Raw(string eventId, string sessionId, string paymentId, string reference, string eventType = "checkout.session.completed") =>
            JsonSerializer.SerializeToUtf8Bytes(new { id = eventId, @object = "event", livemode = true, type = eventType,
                data = new { @object = new { @object = "checkout.session", id = sessionId, livemode = true,
                    mode = "payment", status = "complete", payment_status = "paid", payment_link = StarterStripeReceipt.PaymentLinkId,
                    payment_intent = paymentId, currency = "usd", amount_total = 14900, client_reference_id = reference } } });
        async Task<IActionResult> Receive(byte[] raw, bool validSignature = true)
        {
            await using var db = new BlissDbContext(options);
            var context = new DefaultHttpContext();
            context.Request.Body = new MemoryStream(raw);
            context.Request.ContentLength = raw.Length;
            context.Request.Headers["Stripe-Signature"] = validSignature ? Sign(raw, DateTimeOffset.UtcNow) : "invalid";
            var controller = new StarterStripeWebhookController(config, db)
                { ControllerContext = new ControllerContext { HttpContext = context } };
            return await controller.Receive(CancellationToken.None);
        }
        var body = Raw(evt, session, intent, quote);
        Assert.IsType<BadRequestResult>(await Receive(body, false));
        var retries = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Receive(body)));
        Assert.All(retries, x => Assert.IsType<OkObjectResult>(x));
        Assert.IsType<OkObjectResult>(await Receive(Raw("evt_follow_" + suffix, session, intent, quote, "checkout.session.async_payment_succeeded")));
        Assert.IsType<ConflictObjectResult>(await Receive(Raw(evt, session, "pi_wrong_" + suffix, quote)));
        Assert.IsType<ConflictObjectResult>(await Receive(Raw("evt_conflict_" + suffix, session, intent, "wrong_quote")));
        Assert.IsType<ConflictObjectResult>(await Receive(Raw("evt_conflict2_" + suffix, "cs_live_wrong_" + suffix, intent, quote)));
        await using var connection = new NpgsqlConnection(fixture);
        await connection.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM public.alpha_starter_stripe_receipts WHERE session_id = @session OR payment_intent_id = @intent OR event_id = @event", connection);
        count.Parameters.AddWithValue("session", session);
        count.Parameters.AddWithValue("intent", intent);
        count.Parameters.AddWithValue("event", evt);
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }
    [Fact]
    public void Only_matching_live_paid_starter_notifications_are_parsed()
    {
        var receipt = Assert.IsType<StarterStripeReceipt>(StarterStripeReceipt.Parse(Payload()));
        Assert.Equal("ALPHA-FIXTURE-001", receipt.QuoteReference);
        Assert.Equal(14900L, receipt.AmountCents);
        Assert.Null(StarterStripeReceipt.Parse(Payload(live: false)));
        Assert.Null(StarterStripeReceipt.Parse(Payload(payment: "unpaid")));
        Assert.Null(StarterStripeReceipt.Parse(Payload(amount: 14899)));
        Assert.Null(StarterStripeReceipt.Parse(Payload(link: "plink_wrong")));
        Assert.Null(StarterStripeReceipt.Parse(Payload(reference: "email@example.invalid"))!.QuoteReference);
    }
}
