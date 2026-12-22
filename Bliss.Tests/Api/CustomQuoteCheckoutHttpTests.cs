using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Bliss.Tests.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Bliss.Tests.Persistence.CommercialBridgeCheckoutFixture;

namespace Bliss.Tests.Api;

// AGM-COMMERCIAL-BRIDGE-20261218-01, remaining gap 2: the custom-quote money path through the REAL ASP.NET HTTP pipeline
// (routing, fictional authentication, CSRF, rate limiting, controllers, DI) on a THROWAWAY loopback PostgreSQL database with
// a FAKE checkout provider and a FAKE merchant-identity read. For each of the eight pilot markets:
//   offer issued through the stage 3 store (the call the staff desk makes) -> customer reads it over HTTP
//   -> POST /api/advertisers/my-custom-quotes/accept (exact digest and terms) -> POST .../checkout
//   -> fake provider payment -> staff POST /api/internal/custom-quote-desk/reconcile -> exactly one MATCHED outcome
// in the offer's own currency and amount, bound to the provider session and PaymentIntent. Refusals over HTTP: checkout
// before acceptance, another advertiser's offer, a tampered acceptance, an unverified merchant, wrong currency, wrong
// amount, wrong line-item quantity, unpaid, test-mode, refunded/partially refunded/disputed, duplicate reconciliation and
// checkout after settlement; and the payment routes stay closed while the default-off switch is off.
// Every market, amount, identity and key is FICTIONAL. No request leaves the process: the payment provider is replaced in
// DI and the merchant read goes to an in-process handler that refuses any other request.
public sealed class CustomQuoteCheckoutHttpTests
{
    private const string Mine = "/api/advertisers/my-custom-quotes";
    private const string AcceptRoute = Mine + "/accept";
    private const string CheckoutRoute = Mine + "/checkout";
    private const string ReconcileRoute = "/api/internal/custom-quote-desk/reconcile";
    private const string Review = "/api/advertisers/operator-review";
    private const string AcceptDeliveryRoute = Mine + "/accept-delivery";
    private const string OrdersRoute = "/api/internal/custom-quote-desk/orders";
    private const string ProductionRoute = "/api/internal/custom-quote-desk/production-orders";

    private sealed record Refusal(string Name, Action<string, long> Pay, string[] Expected);

    private sealed class MerchantState
    {
        public volatile bool Verified = true;
        public int Calls;
        public int Refused;
    }

    // In-process stand-in for the merchant identity read: answers only GET https://api.stripe.com/v1/account.
    private sealed class MerchantHandler(MerchantState state) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri?.ToString() != "https://api.stripe.com/v1/account")
            {
                Interlocked.Increment(ref state.Refused);
                throw new InvalidOperationException("NO_NETWORK_IN_TESTS");
            }
            Interlocked.Increment(ref state.Calls);
            var account = JsonSerializer.Serialize(new
            {
                @object = "account", id = state.Verified ? StarterLivePaymentReadback.Merchant : "acct_fictional_other", country = "US",
                default_currency = "usd"
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(account, Encoding.UTF8, "application/json") });
        }
    }

    private static Dictionary<string, string> Settings(bool payments, bool? production = null, bool bindingKey = true)
    {
        var settings = BaseSettings(payments, production ?? payments);
        if (!bindingKey) settings.Remove(CustomQuoteDesk.BindingKeySetting);
        return settings;
    }

    private static Dictionary<string, string> BaseSettings(bool payments, bool production) => new()
    {
        ["Runtime:CustomQuoteAcceptance:Enabled"] = "true",
        ["Runtime:CustomQuotePayments:Enabled"] = payments ? "true" : "false",
        [CustomQuoteProductionStore.EnabledKey] = production ? "true" : "false",
        ["Runtime:CustomQuoteDesk:Enabled"] = "true",
        ["Authentication:StaffCreativeReadinessRequested"] = "true",
        ["Authentication:StaffCreativePreparationRequested"] = "true",
        [CustomQuoteDesk.BindingKeySetting] = Convert.ToBase64String(Key),
        // A synthetic placeholder in the documented shape so the merchant read runs; it only ever reaches MerchantHandler.
        ["ALPHA_STRIPE_RESTRICTED_READ_KEY"] = "rk_live_" + new string('x', 30),
    };

    private static AdvertiserPrivacyHttpFactory Factory(CommercialBridgeFakeCheckoutProvider provider, MerchantState merchant, string? postgres,
        bool payments = true, bool? production = null, bool bindingKey = true) => new(postgresConnectionString: postgres, writePermitLimit: 100_000,
        operatorReviewEnabled: true, membershipProfileEnabled: true, campaignDraftsEnabled: true,
        extraSettings: Settings(payments, production, bindingKey), testServices: services =>
        {
            services.RemoveAll<ICustomQuoteCheckoutProvider>();
            services.AddSingleton<ICustomQuoteCheckoutProvider>(provider);
            services.AddHttpClient<StarterLivePaymentReadback>().ConfigurePrimaryHttpMessageHandler(() => new MerchantHandler(merchant));
        });

    private static HttpClient Client(AdvertiserPrivacyHttpFactory factory, string subject, string mode)
    {
        var client = factory.CreateSecureClient();
        client.DefaultRequestHeaders.Add("X-Fixture-Subject", subject);
        client.DefaultRequestHeaders.Add("X-Fixture-Mode", mode);
        return client;
    }

    private static async Task AddCsrf(HttpClient client)
    {
        using var response = await client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", Assert.IsType<string>(json.RootElement.GetProperty("csrfToken").GetString()));
    }

    private static async Task<Guid> Register(HttpClient client, string label)
    {
        using var response = await client.PostAsJsonAsync("/api/advertisers/register", new
        {
            requestKey = Guid.NewGuid(), businessName = label, countryCode = "PH", website = "https://example.invalid",
            processingConsent = true, termsAccepted = true, marketingOptIn = false,
            privacyNoticeVersion = Bliss.Api.Controllers.AdvertiserRegistrationController.PrivacyNoticeVersion,
            termsVersion = Bliss.Api.Controllers.AdvertiserRegistrationController.TermsVersion
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("advertiserId").GetGuid();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    private static async Task<JsonElement> Item(HttpClient customer, Guid offerId)
    {
        using var response = await customer.GetAsync(Mine);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        return body.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("offerId").GetGuid() == offerId);
    }

    private static Task<HttpResponseMessage> Accept(HttpClient customer, Guid offerId, string digest, string terms, Guid key) =>
        customer.PostAsJsonAsync(AcceptRoute, new { offerId, offerDigest = digest, termsSha256 = terms, idempotencyKey = key, acceptedExactTerms = true });

    private static async Task AcceptExact(HttpClient customer, Guid offerId)
    {
        var item = await Item(customer, offerId);
        using var accepted = await Accept(customer, offerId, item.GetProperty("offerDigest").GetString()!, item.GetProperty("termsSha256").GetString()!, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    private static Task<HttpResponseMessage> Checkout(HttpClient customer, Guid offerId) => customer.PostAsJsonAsync(CheckoutRoute, new { offerId });

    private static async Task<string[]> Reconcile(HttpClient staff, Guid offerId)
    {
        using var response = await staff.PostAsJsonAsync(ReconcileRoute, new { offerId });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await Json(response)).GetProperty("recorded").EnumerateArray().Select(x => x.GetString()!).ToArray();
    }

    [Fact]
    public async Task Payment_routes_stay_closed_while_off_and_inert_without_a_provider()
    {
        var provider = new CommercialBridgeFakeCheckoutProvider();
        var merchant = new MerchantState();
        // Payment switch off: the customer's checkout and the staff reconciliation are refused before any database access.
        await using (var off = Factory(provider, merchant, postgres: null, payments: false))
        {
            using var customer = Client(off, "fixture-b", "pending");
            await AddCsrf(customer);
            using var checkout = await Checkout(customer, Guid.NewGuid());
            Assert.Equal(HttpStatusCode.Forbidden, checkout.StatusCode);
            using var staff = Client(off, "fixture-operator", "operator");
            await AddCsrf(staff);
            using var reconcile = await staff.PostAsJsonAsync(ReconcileRoute, new { offerId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.Forbidden, reconcile.StatusCode);
            // The production lifecycle switch is off too: no order, event or delivery acceptance.
            using var open = await staff.PostAsJsonAsync(ProductionRoute, new { offerId = Guid.NewGuid(), idempotencyKey = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.Forbidden, open.StatusCode);
            using var ev = await staff.PostAsJsonAsync(ProductionRoute + "/" + Guid.NewGuid() + "/events",
                new { @event = "BRIEF_RECORDED", idempotencyKey = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.Forbidden, ev.StatusCode);
            using var delivery = await customer.PostAsJsonAsync(AcceptDeliveryRoute,
                new { offerId = Guid.NewGuid(), artifactSha256 = new string('a', 64), idempotencyKey = Guid.NewGuid(), acceptedDelivery = true });
            Assert.Equal(HttpStatusCode.Forbidden, delivery.StatusCode);
        }
        // Every switch on but no server binding key: the customer routes, accept-delivery included, fail closed.
        await using (var keyless = Factory(provider, merchant, postgres: null, payments: true, production: true, bindingKey: false))
        {
            using var customer = Client(keyless, "fixture-b", "pending");
            await AddCsrf(customer);
            using var list = await customer.GetAsync(Mine);
            Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
            using var checkout = await Checkout(customer, Guid.NewGuid());
            Assert.Equal(HttpStatusCode.Forbidden, checkout.StatusCode);
            using var delivery = await customer.PostAsJsonAsync(AcceptDeliveryRoute,
                new { offerId = Guid.NewGuid(), artifactSha256 = new string('a', 64), idempotencyKey = Guid.NewGuid(), acceptedDelivery = true });
            Assert.Equal(HttpStatusCode.Forbidden, delivery.StatusCode);
        }
        // Switch on but no provider configuration: 503 with paymentInitiated=false, and nothing is sent.
        provider.Configured = false;
        await using (var unconfigured = Factory(provider, merchant, postgres: null))
        {
            using var customer = Client(unconfigured, "fixture-b", "pending");
            await AddCsrf(customer);
            using var checkout = await Checkout(customer, Guid.NewGuid());
            Assert.Equal(HttpStatusCode.ServiceUnavailable, checkout.StatusCode);
            var body = await Json(checkout);
            Assert.Equal("PAYMENT_PROVIDER_NOT_CONFIGURED", body.GetProperty("error").GetString());
            Assert.False(body.GetProperty("paymentInitiated").GetBoolean());
            using var staff = Client(unconfigured, "fixture-operator", "operator");
            await AddCsrf(staff);
            using var reconcile = await staff.PostAsJsonAsync(ReconcileRoute, new { offerId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, reconcile.StatusCode);
        }
        Assert.Empty(provider.Requests);
        Assert.Equal(0, merchant.Calls);
        Assert.Equal(0, merchant.Refused);
    }

    [CampaignAuthorityPostgresFact]
    public async Task Every_pilot_market_checks_out_and_settles_exactly_once_over_http_and_every_wrong_payment_is_refused()
    {
        await using var isolated = Task3bHttpPostgresDatabase.TryCreate();
        Assert.NotNull(isolated);
        var target = isolated!.ConnectionString;
        RequireDisposableFixture(new Npgsql.NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!));
        var provider = new CommercialBridgeFakeCheckoutProvider();
        var merchant = new MerchantState();
        await using var factory = Factory(provider, merchant, target);

        // Two fictional advertisers registered and approved through the real registration and operator review routes.
        using var staff = Client(factory, "fixture-operator", "operator");
        using var a = Client(factory, "fixture-b", "pending");
        using var b = Client(factory, "fixture-c", "pending");
        await AddCsrf(a);
        await AddCsrf(b);
        var aId = await Register(a, "Fictional Checkout Advertiser A");
        var bId = await Register(b, "Fictional Checkout Advertiser B");
        await AddCsrf(staff);
        using (var queue = await staff.GetAsync(Review))
        {
            Assert.Equal(HttpStatusCode.OK, queue.StatusCode);
            var receipts = await Json(queue);
            foreach (var (advertiserId, subject) in new[] { (aId, "fixture-b"), (bId, "fixture-c") })
            {
                var receiptId = receipts.EnumerateArray().Single(x => x.GetProperty("advertiserId").GetGuid() == advertiserId).GetProperty("receiptId").GetGuid();
                using var approval = await staff.PostAsJsonAsync(Review, new { receiptId, advertiserId, subject, businessIdentityReviewed = true, consentReviewed = true });
                Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
            }
        }

        async Task<long> Count(string sql) => await CountAsync(target, sql);
        string Outcomes(Guid offer) => $"SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{offer}'";
        string Matched(Guid offer) => Outcomes(offer) + " AND outcome='MATCHED'";

        foreach (var (market, country, currency, floor, taxBp) in Markets)
        {
            var issued = await IssueAsync(target, country, currency, floor, taxBp, advertiser: aId);
            var offerId = issued.Offer.Id;

            // The customer sees the stored offer in its own currency, awaiting acceptance. Another advertiser does not see it.
            var item = await Item(a, offerId);
            Assert.Equal("AWAITING_ACCEPTANCE", item.GetProperty("state").GetString());
            Assert.Equal((issued.Offer.AmountMinor, currency, issued.Offer.BindingDigest, issued.TermsSha256),
                (item.GetProperty("amountMinor").GetInt64(), item.GetProperty("currency").GetString(), item.GetProperty("offerDigest").GetString(),
                 item.GetProperty("termsSha256").GetString()));
            using (var other = await b.GetAsync(Mine))
                Assert.DoesNotContain((await Json(other)).GetProperty("items").EnumerateArray(), x => x.GetProperty("offerId").GetGuid() == offerId);

            // Checkout is refused before acceptance, and nothing is sent to the provider.
            var sent = provider.Requests.Count;
            using (var early = await Checkout(a, offerId))
            {
                Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
                Assert.False((await Json(early)).GetProperty("paymentInitiated").GetBoolean());
            }
            // A tampered acceptance is refused; the exact one is accepted and its replay returns the same acceptance.
            var key = Guid.NewGuid();
            using (var tampered = await Accept(a, offerId, new string('0', 64), issued.TermsSha256, Guid.NewGuid()))
                Assert.Equal(HttpStatusCode.Conflict, tampered.StatusCode);
            using (var accepted = await Accept(a, offerId, issued.Offer.BindingDigest, issued.TermsSha256, key))
            {
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
                Assert.False((await Json(accepted)).GetProperty("replay").GetBoolean());
            }
            using (var replay = await Accept(a, offerId, issued.Offer.BindingDigest, issued.TermsSha256, key))
            {
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.True((await Json(replay)).GetProperty("replay").GetBoolean());
            }
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_acceptances WHERE offer_id='{offerId}'"));
            // Another advertiser cannot check out this offer.
            using (var foreign = await Checkout(b, offerId)) Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            Assert.Equal(sent, provider.Requests.Count);

            // Checkout: one provider request in the market's currency for the stored amount, then the open session is reused.
            string url;
            using (var ready = await Checkout(a, offerId))
            {
                Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
                var body = await Json(ready);
                Assert.Equal((1, false), (body.GetProperty("attempt").GetInt32(), body.GetProperty("reused").GetBoolean()));
                url = body.GetProperty("checkoutUrl").GetString()!;
            }
            Assert.Equal(sent + 1, provider.Requests.Count);
            var session = provider.SessionFor(offerId);
            Assert.Equal("https://checkout.example/" + session, url);
            using (var request = JsonDocument.Parse(provider.SnapshotBySession[session]))
            {
                Assert.Equal(currency.ToLowerInvariant(), request.RootElement.GetProperty("currency").GetString());
                Assert.Equal(issued.ProviderAmount, request.RootElement.GetProperty("unit_amount").GetInt64());
                Assert.Equal(1, request.RootElement.GetProperty("quantity").GetInt64());
                Assert.Equal(offerId.ToString("D"), request.RootElement.GetProperty("client_reference_id").GetString());
                Assert.Equal(issued.Offer.BindingDigest, request.RootElement.GetProperty("metadata").GetProperty("alpha_binding_digest").GetString());
            }
            using (var reused = await Checkout(a, offerId))
            {
                Assert.Equal(HttpStatusCode.OK, reused.StatusCode);
                var body = await Json(reused);
                Assert.True(body.GetProperty("reused").GetBoolean());
                Assert.Equal(url, body.GetProperty("checkoutUrl").GetString());
            }
            Assert.Equal(sent + 1, provider.Requests.Count);
            // The customer cannot reconcile; staff can, from the provider read only.
            using (var notStaff = await a.PostAsJsonAsync(ReconcileRoute, new { offerId })) Assert.Equal(HttpStatusCode.Forbidden, notStaff.StatusCode);
            Assert.Empty(await Reconcile(staff, offerId));   // still open and unpaid: nothing recorded

            var intent = "pi_test_http_" + market.ToLowerInvariant();
            provider.Pay(session, intent);
            Assert.Contains("MATCHED", await Reconcile(staff, offerId));
            var settled = await RowsAsync(target, $"SELECT amount_minor, currency_code, receipt_id, provider_payment_reference FROM commercial.custom_quote_receipt_outcomes WHERE offer_id='{offerId}' AND outcome='MATCHED'");
            Assert.Equal((issued.Offer.AmountMinor, currency, session, intent),
                ((long)settled.Single()[0]!, (string)settled.Single()[1]!, (string)settled.Single()[2]!, (string)settled.Single()[3]!));
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{offerId}' AND e.event='PAYMENT_LINKED' AND e.payment_intent_id='{intent}'"));
            Assert.Equal(1, await Count($"SELECT count(*) FROM commercial.custom_quote_payment_bindings x JOIN commercial.custom_quote_payment_instructions i ON i.id=x.instruction_id WHERE i.offer_id='{offerId}' AND x.checkout_session_id='{session}'"));
            // Duplicate: a repeated reconciliation records no second settlement, and no further checkout is started.
            Assert.DoesNotContain("MATCHED", await Reconcile(staff, offerId));
            Assert.Equal(1, await Count(Matched(offerId)));
            using (var after = await Checkout(a, offerId))
            {
                Assert.Equal(HttpStatusCode.Conflict, after.StatusCode);
                Assert.Equal("PAYMENT_LINKED_OR_SETTLED", (await Json(after)).GetProperty("error").GetString());
            }
            Assert.Equal(sent + 1, provider.Requests.Count);
            Assert.Equal("ACCEPTED", (await Item(a, offerId)).GetProperty("state").GetString());
        }
        Assert.Equal(Markets.Length, await Count("SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE outcome='MATCHED'"));

        // Refusals over HTTP, one fresh accepted offer each (Manila, PHP).
        var (_, rc, rcur, rfloor, rtax) = Markets.Single(m => m.Market == "MANILA");
        async Task<(Guid Offer, string Session, long Unit)> Opened()
        {
            var issued = await IssueAsync(target, rc, rcur, rfloor, rtax, advertiser: aId);
            await AcceptExact(a, issued.Offer.Id);
            using var ready = await Checkout(a, issued.Offer.Id);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            return (issued.Offer.Id, provider.SessionFor(issued.Offer.Id), issued.ProviderAmount);
        }

        // Unverified merchant identity: refused before any provider request, with the attempt closed as never sent.
        merchant.Verified = false;
        var unverified = await IssueAsync(target, rc, rcur, rfloor, rtax, advertiser: aId);
        await AcceptExact(a, unverified.Offer.Id);
        var before = provider.Requests.Count;
        using (var refused = await Checkout(a, unverified.Offer.Id))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            var body = await Json(refused);
            Assert.Equal(("MERCHANT_NOT_VERIFIED", false), (body.GetProperty("error").GetString(), body.GetProperty("paymentInitiated").GetBoolean()));
        }
        Assert.Equal(before, provider.Requests.Count);
        Assert.Equal(0, provider.SessionsFor(unverified.Offer.Id));
        merchant.Verified = true;

        var refusals = new Refusal[]
        {
            new("wrong_currency", (s, _) => provider.Pay(s, "pi_test_http_cur", currency: "usd"), new[] { "HELD_FOR_RECONCILIATION" }),
            new("wrong_amount", (s, u) => provider.Pay(s, "pi_test_http_amt", amount: u - 1), new[] { "HELD_FOR_RECONCILIATION" }),
            new("wrong_quantity_same_total", (s, u) => provider.Pay(s, "pi_test_http_qty",
                readback: x => x with { LineItems = new CheckoutLineItem[] { u % 2 == 0 ? new CheckoutLineItem(2, u / 2, u, u, "php") : new CheckoutLineItem(u, 1, u, u, "php") } }),
                new[] { "HELD_FOR_RECONCILIATION" }),
            new("unpaid", (s, _) => provider.CompleteUnpaid(s), new[] { "PAYMENT_PENDING" }),
            new("test_mode", (s, _) => provider.Pay(s, "pi_test_http_test_mode", liveMode: false), new[] { "TEST_MODE" }),
            new("refunded", (s, _) => provider.Pay(s, "pi_test_http_refunded", reversal: "REFUNDED"), new[] { "HELD_FOR_RECONCILIATION" }),
            new("partially_refunded", (s, _) => provider.Pay(s, "pi_test_http_partial", reversal: "PARTIALLY_REFUNDED"), new[] { "HELD_FOR_RECONCILIATION" }),
            new("disputed", (s, _) => provider.Pay(s, "pi_test_http_disputed", reversal: "DISPUTED"), new[] { "HELD_FOR_RECONCILIATION" }),
        };
        foreach (var (name, pay, expected) in refusals)
        {
            var (offer, session, unit) = await Opened();
            pay(session, unit);
            Assert.Equal(expected, await Reconcile(staff, offer));
            Assert.True(0 == await Count(Matched(offer)), name);
            if (expected[0] == "HELD_FOR_RECONCILIATION")
            {
                Assert.True(0 == await Count(Outcomes(offer)), name);
                Assert.True(0 == await Count($"SELECT count(*) FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id WHERE i.offer_id='{offer}' AND e.event='PAYMENT_LINKED'"), name);
                using var held = await Checkout(a, offer);
                Assert.Equal(HttpStatusCode.Conflict, held.StatusCode);
                Assert.Equal("HELD_FOR_RECONCILIATION", (await Json(held)).GetProperty("error").GetString());
            }
        }
        Assert.Equal(Markets.Length, await Count("SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE outcome='MATCHED'"));

        // Stage 7 over HTTP: staff orders readback, production order, lifecycle, and the customer's own delivery acceptance.
        async Task<JsonElement> Order(Guid offer)
        {
            using var response = await staff.GetAsync(OrdersRoute);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await Json(response)).GetProperty("items").EnumerateArray().Single(x => x.GetProperty("offerId").GetGuid() == offer);
        }
        async Task<(HttpStatusCode Status, JsonElement Body)> Post(HttpClient client, string route, object body)
        {
            using var response = await client.PostAsJsonAsync(route, body);
            var text = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            return (response.StatusCode, json.RootElement.Clone());
        }
        Task<(HttpStatusCode Status, JsonElement Body)> Event(Guid order, string ev, string? artifact = null) =>
            Post(staff, ProductionRoute + "/" + order + "/events", new { @event = ev, artifactSha256 = artifact, idempotencyKey = Guid.NewGuid() });
        async Task<(Guid Offer, Guid Order, string Session)> Produce(string intent)
        {
            var (offer, session, _) = await Opened();
            provider.Pay(session, intent);
            Assert.Contains("MATCHED", await Reconcile(staff, offer));
            var row = await Order(offer);
            Assert.Equal("PAID_READY_FOR_PRODUCTION", row.GetProperty("fulfillment").GetProperty("stage").GetString());
            Assert.True(row.GetProperty("capabilities").GetProperty("startProduction").GetBoolean());
            var key = Guid.NewGuid();
            var opened = await Post(staff, ProductionRoute, new { offerId = offer, idempotencyKey = key });
            Assert.Equal(HttpStatusCode.OK, opened.Status);
            var replay = await Post(staff, ProductionRoute, new { offerId = offer, idempotencyKey = key });
            Assert.True(replay.Body.GetProperty("replay").GetBoolean());
            Assert.Equal(opened.Body.GetProperty("orderId").GetGuid(), replay.Body.GetProperty("orderId").GetGuid());
            return (offer, opened.Body.GetProperty("orderId").GetGuid(), session);
        }

        var art = new string('c', 64);
        var (deliveredOffer, deliveredOrder, _) = await Produce("pi_test_http_production");
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(a, ProductionRoute, new { offerId = deliveredOffer, idempotencyKey = Guid.NewGuid() })).Status);
        foreach (var (ev, artifact) in new (string Event, string? Artifact)[] { ("BRIEF_RECORDED", null), ("IN_PRODUCTION", null), ("QA_PASSED", art), ("DELIVERED", art) })
            Assert.Equal(HttpStatusCode.OK, (await Event(deliveredOrder, ev, artifact)).Status);
        var staffAccept = await Event(deliveredOrder, "CUSTOMER_ACCEPTED");
        Assert.Equal((HttpStatusCode.Forbidden, "CUSTOMER_ACTION_ONLY"), (staffAccept.Status, staffAccept.Body.GetProperty("error").GetString()));
        var delivered = await Item(a, deliveredOffer);
        Assert.Equal("DELIVERED", delivered.GetProperty("fulfillment").GetProperty("stage").GetString());
        Assert.Equal(art, delivered.GetProperty("fulfillment").GetProperty("deliveredArtifactSha256").GetString());
        Assert.True(delivered.GetProperty("capabilities").GetProperty("acceptDelivery").GetBoolean());
        object Delivery(string artifact, Guid key) => new { offerId = deliveredOffer, artifactSha256 = artifact, idempotencyKey = key, acceptedDelivery = true };
        Assert.Equal(HttpStatusCode.NotFound, (await Post(b, AcceptDeliveryRoute, Delivery(art, Guid.NewGuid()))).Status);   // another advertiser
        var mismatch = await Post(a, AcceptDeliveryRoute, Delivery(new string('d', 64), Guid.NewGuid()));
        Assert.Equal((HttpStatusCode.Conflict, "DELIVERY_ARTIFACT_MISMATCH"), (mismatch.Status, mismatch.Body.GetProperty("error").GetString()));
        var deliveryKey = Guid.NewGuid();
        var acceptedDelivery = await Post(a, AcceptDeliveryRoute, Delivery(art, deliveryKey));
        Assert.Equal((HttpStatusCode.OK, false), (acceptedDelivery.Status, acceptedDelivery.Body.GetProperty("replay").GetBoolean()));
        Assert.True((await Post(a, AcceptDeliveryRoute, Delivery(art, deliveryKey))).Body.GetProperty("replay").GetBoolean());
        Assert.Equal("COMPLETED", (await Order(deliveredOffer)).GetProperty("fulfillment").GetProperty("stage").GetString());
        Assert.Equal("fixture-b", (await RowsAsync(target,
            $"SELECT recorded_by_subject FROM commercial.custom_quote_production_events WHERE order_id='{deliveredOrder}' AND event='CUSTOMER_ACCEPTED'")).Single()[0]);

        // Ordinary production hold and resume (no payment problem) is the positive control; a late refund after exactly one
        // MATCHED then blocks every forward step and RESUMED, while ON_HOLD stays allowed and the hold is never cleared.
        var (heldOffer, heldOrder, heldSession) = await Produce("pi_test_http_late_hold");
        foreach (var ev in new[] { "BRIEF_RECORDED", "ON_HOLD", "RESUMED", "IN_PRODUCTION" })
            Assert.Equal(HttpStatusCode.OK, (await Event(heldOrder, ev)).Status);
        provider.Pay(heldSession, "pi_test_http_late_hold", reversal: "REFUNDED");
        Assert.Equal(new[] { "HELD_FOR_RECONCILIATION" }, await Reconcile(staff, heldOffer));
        var forward = await Event(heldOrder, "QA_PASSED", art);
        Assert.Equal((HttpStatusCode.Conflict, "PRODUCTION_PAYMENT_HELD"), (forward.Status, forward.Body.GetProperty("error").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await Event(heldOrder, "ON_HOLD")).Status);
        var resumed = await Event(heldOrder, "RESUMED");
        Assert.Equal((HttpStatusCode.Conflict, "PRODUCTION_PAYMENT_HELD"), (resumed.Status, resumed.Body.GetProperty("error").GetString()));
        Assert.Equal("PAYMENT_REVIEW", (await Order(heldOffer)).GetProperty("fulfillment").GetProperty("stage").GetString());
        Assert.Equal("PAYMENT_REVIEW", (await Item(a, heldOffer)).GetProperty("fulfillment").GetProperty("stage").GetString());
        Assert.Equal(5, await Count($"SELECT count(*) FROM commercial.custom_quote_production_events WHERE order_id='{heldOrder}'"));

        // Advertised staff controls are executable controls. With the production switch on and the schema installed, a settled
        // offer offers startProduction and an order in production offers recordProduction. The same database read by a
        // host with the production switch OFF reports the same financial readiness but advertises neither control.
        var (readyOffer, readySession, _) = await Opened();
        provider.Pay(readySession, "pi_test_http_ready");
        Assert.Contains("MATCHED", await Reconcile(staff, readyOffer));
        var (runningOffer, runningOrder, _) = await Produce("pi_test_http_running");
        Assert.Equal(HttpStatusCode.OK, (await Event(runningOrder, "BRIEF_RECORDED")).Status);
        var readyOn = await Order(readyOffer);
        Assert.True(readyOn.GetProperty("capabilities").GetProperty("startProduction").GetBoolean());
        Assert.True((await Order(runningOffer)).GetProperty("capabilities").GetProperty("recordProduction").GetBoolean());
        await using (var off = Factory(provider, merchant, target, production: false))
        {
            using var offStaff = Client(off, "fixture-operator", "operator");
            async Task<JsonElement> OffOrder(Guid offer)
            {
                using var response = await offStaff.GetAsync(OrdersRoute);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return (await Json(response)).GetProperty("items").EnumerateArray().Single(x => x.GetProperty("offerId").GetGuid() == offer);
            }
            var readyOff = await OffOrder(readyOffer);
            Assert.True(readyOff.GetProperty("fulfillment").GetProperty("productionAuthorized").GetBoolean());
            Assert.False(readyOff.GetProperty("capabilities").GetProperty("startProduction").GetBoolean());
            var runningOff = await OffOrder(runningOffer);
            Assert.Equal("IN_PRODUCTION", runningOff.GetProperty("fulfillment").GetProperty("stage").GetString());
            Assert.False(runningOff.GetProperty("capabilities").GetProperty("recordProduction").GetBoolean());
            await AddCsrf(offStaff);
            using var refusedOpen = await offStaff.PostAsJsonAsync(ProductionRoute, new { offerId = readyOffer, idempotencyKey = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.Forbidden, refusedOpen.StatusCode);
        }

        // Production switch ON but the stage 7 schema ABSENT (removed from THIS throwaway database only; nothing references
        // the two stage 7 tables, and the payment schema is untouched). Financial readiness is still reported, no production
        // control is advertised, and every production action refuses with the schema-absent outcome on the same host.
        Assert.StartsWith("task3b_http_", new Npgsql.NpgsqlConnectionStringBuilder(target).Database);
        await using (var ddl = new Npgsql.NpgsqlConnection(target))
        {
            await ddl.OpenAsync();
            await using var drop = new Npgsql.NpgsqlCommand(
                "DROP TABLE commercial.custom_quote_production_events; DROP TABLE commercial.custom_quote_production_orders;", ddl);
            await drop.ExecuteNonQueryAsync();
        }
        Assert.Equal(0, await Count("""
            SELECT (to_regclass('commercial.custom_quote_production_orders') IS NOT NULL)::int
                 + (to_regclass('commercial.custom_quote_production_events') IS NOT NULL)::int
            """));
        var readyAbsent = await Order(readyOffer);
        Assert.Equal("PAID_READY_FOR_PRODUCTION", readyAbsent.GetProperty("fulfillment").GetProperty("stage").GetString());
        Assert.True(readyAbsent.GetProperty("fulfillment").GetProperty("productionAuthorized").GetBoolean());
        Assert.False(readyAbsent.GetProperty("capabilities").GetProperty("startProduction").GetBoolean());
        Assert.False(readyAbsent.GetProperty("capabilities").GetProperty("recordProduction").GetBoolean());
        var absentOpen = await Post(staff, ProductionRoute, new { offerId = readyOffer, idempotencyKey = Guid.NewGuid() });
        Assert.Equal((HttpStatusCode.Conflict, "PRODUCTION_SCHEMA_ABSENT"), (absentOpen.Status, absentOpen.Body.GetProperty("error").GetString()));
        var absentEvent = await Event(runningOrder, "IN_PRODUCTION");
        Assert.Equal((HttpStatusCode.Conflict, "PRODUCTION_SCHEMA_ABSENT"), (absentEvent.Status, absentEvent.Body.GetProperty("error").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await Post(a, AcceptDeliveryRoute,
            new { offerId = deliveredOffer, artifactSha256 = art, idempotencyKey = Guid.NewGuid(), acceptedDelivery = true })).Status);
        Assert.False((await Item(a, readyOffer)).GetProperty("capabilities").GetProperty("acceptDelivery").GetBoolean());

        Assert.Equal(Markets.Length + 4, await Count("SELECT count(*) FROM commercial.custom_quote_receipt_outcomes WHERE outcome='MATCHED'"));
        Assert.Equal(0, merchant.Refused);   // nothing tried to leave the process
    }
}
