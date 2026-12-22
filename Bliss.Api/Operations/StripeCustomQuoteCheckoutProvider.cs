using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Bliss.Api.Operations;

// Issue #891 stage 5: Stripe Checkout adapter for custom quotes. Inert until the owner provisions a restricted key
// limited to Checkout Sessions (write) and PaymentIntents/Charges (read) in ALPHA_STRIPE_CUSTOM_QUOTE_CHECKOUT_KEY;
// without it Configured is false and no request is ever made. The request is the persisted snapshot, converted
// field-for-field (FormFields) with its own idempotency key: a retry is the identical request.
public sealed class StripeCustomQuoteCheckoutProvider(HttpClient client, IConfiguration config) : ICustomQuoteCheckoutProvider
{
    public const string KeySetting = "ALPHA_STRIPE_CUSTOM_QUOTE_CHECKOUT_KEY";
    public string Provider => Bliss.Domain.Commercial.CustomQuotePayment.Stripe;
    public bool Configured => config[KeySetting] is { Length: > 20 } key && (key.StartsWith("rk_live_", StringComparison.Ordinal)
        || key.StartsWith("rk_test_", StringComparison.Ordinal));

    // Exactly the Checkout Session form parameters for a persisted snapshot. Throws if the snapshot is incomplete.
    public static (string IdempotencyKey, IReadOnlyList<KeyValuePair<string, string>> Fields) FormFields(string snapshot)
    {
        using var json = JsonDocument.Parse(snapshot);
        var root = json.RootElement;
        string S(string name) => root.GetProperty(name).ValueKind == JsonValueKind.String ? root.GetProperty(name).GetString()!
            : throw new FormatException("Snapshot field " + name + " missing.");
        long L(string name) => root.GetProperty(name).GetInt64();
        if (S("schema") != "alpha.custom-quote-checkout-request/v1" || S("mode") != "payment" || L("quantity") != 1)
            throw new FormatException("Unsupported checkout snapshot.");
        var fields = new List<KeyValuePair<string, string>>
        {
            new("mode", "payment"),
            new("client_reference_id", S("client_reference_id")),
            new("line_items[0][quantity]", "1"),
            new("line_items[0][price_data][currency]", S("currency")),
            new("line_items[0][price_data][unit_amount]", L("unit_amount").ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("line_items[0][price_data][product_data][name]", S("product_name")),
            new("expires_at", L("expires_at").ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("success_url", S("success_url")),
            new("cancel_url", S("cancel_url")),
        };
        foreach (var m in root.GetProperty("metadata").EnumerateObject()) fields.Add(new("metadata[" + m.Name + "]", m.Value.GetString()!));
        foreach (var m in root.GetProperty("payment_intent_metadata").EnumerateObject())
            fields.Add(new("payment_intent_data[metadata][" + m.Name + "]", m.Value.GetString()!));
        return (S("idempotency_key"), fields);
    }

    public async Task<CheckoutCreation> CreateSessionAsync(string requestSnapshot, CancellationToken ct)
    {
        if (!Configured) return new(CheckoutCreationStatus.Rejected, null, null, "NOT_CONFIGURED");
        var (idempotencyKey, fields) = FormFields(requestSnapshot);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/checkout/sessions") { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config[KeySetting]);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        try
        {
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return Classify(response.StatusCode, body);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return new(CheckoutCreationStatus.Unknown, null, null, "TRANSPORT"); }
    }

    // 2xx with an id and url: Created. 400/402/403/404 (invalid request, card/account refusals, permissions): Rejected,
    // nothing was created. 409 (idempotency conflict), 429 and 5xx: Unknown, retry the same attempt or reconcile.
    public static CheckoutCreation Classify(HttpStatusCode status, string body)
    {
        if ((int)status is >= 200 and < 300)
        {
            try
            {
                using var json = JsonDocument.Parse(body);
                var id = json.RootElement.TryGetProperty("id", out var i) ? i.GetString() : null;
                var url = json.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
                return id is { Length: > 0 } && id.StartsWith("cs_", StringComparison.Ordinal) && url is { Length: > 0 }
                    ? new(CheckoutCreationStatus.Created, id, url, null) : new(CheckoutCreationStatus.Unknown, null, null, "MALFORMED_SUCCESS");
            }
            catch (JsonException) { return new(CheckoutCreationStatus.Unknown, null, null, "MALFORMED_SUCCESS"); }
        }
        return (int)status is 400 or 402 or 403 or 404
            ? new(CheckoutCreationStatus.Rejected, null, null, "HTTP_" + (int)status)
            : new(CheckoutCreationStatus.Unknown, null, null, "HTTP_" + (int)status);
    }

    public async Task<CheckoutSessionState> ReadSessionAsync(string sessionId, CancellationToken ct)
    {
        var none = new CheckoutSessionState(false, null, null, null, 0, null, false, null, new Dictionary<string, string>(), new Dictionary<string, string>(), null, null, null);
        if (!Configured || !sessionId.StartsWith("cs_", StringComparison.Ordinal)) return none;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://api.stripe.com/v1/checkout/sessions/" + Uri.EscapeDataString(sessionId) + "?expand[]=payment_intent.latest_charge&expand[]=line_items");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config[KeySetting]);
        try
        {
            using var response = await client.SendAsync(request, ct);
            return response.IsSuccessStatusCode ? ParseSession(await response.Content.ReadAsStringAsync(ct)) : none;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return none; }
    }

    public static CheckoutSessionState ParseSession(string body)
    {
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        static long? N(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
        static string? S(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static IReadOnlyDictionary<string, string> M(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object
            ? m.EnumerateObject().Where(x => x.Value.ValueKind == JsonValueKind.String).ToDictionary(x => x.Name, x => x.Value.GetString()!)
            : new Dictionary<string, string>();
        // Expanded line_items list: null unless it is a complete list (has_more false) of line objects.
        static IReadOnlyList<CheckoutLineItem>? Lines(JsonElement root)
        {
            if (!root.TryGetProperty("line_items", out var list) || list.ValueKind != JsonValueKind.Object
                || !list.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array
                || !list.TryGetProperty("has_more", out var more) || more.ValueKind != JsonValueKind.False) return null;
            var lines = new List<CheckoutLineItem>();
            foreach (var x in data.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.Object) return null;
                var price = x.TryGetProperty("price", out var p) ? p : default;
                lines.Add(new(N(x, "quantity"), N(price, "unit_amount"), N(x, "amount_subtotal"), N(x, "amount_total"), S(x, "currency")));
            }
            return lines;
        }
        var intent = root.TryGetProperty("payment_intent", out var pi) ? pi : default;
        string? intentId = intent.ValueKind == JsonValueKind.String ? intent.GetString() : S(intent, "id");
        var charge = intent.ValueKind == JsonValueKind.Object && intent.TryGetProperty("latest_charge", out var lc) ? lc : default;
        DateTimeOffset? paidAt = charge.ValueKind == JsonValueKind.Object && S(charge, "status") == "succeeded" && charge.TryGetProperty("paid", out var p) && p.ValueKind == JsonValueKind.True
            && charge.TryGetProperty("created", out var created) && created.ValueKind == JsonValueKind.Number && created.TryGetInt64(out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
        return new(S(root, "object") == "checkout.session", S(root, "status"), S(root, "payment_status"), intentId,
            root.TryGetProperty("amount_total", out var amount) && amount.ValueKind == JsonValueKind.Number && amount.TryGetInt64(out var total) ? total : 0, S(root, "currency"),
            root.TryGetProperty("livemode", out var live) && live.ValueKind == JsonValueKind.True, S(root, "client_reference_id"), M(root), M(intent),
            S(intent, "status"), paidAt, S(root, "url"), Reversal(charge), N(root, "amount_subtotal"), N(intent, "amount_received"),
            S(intent, "currency"), Lines(root));
    }

    // Charge reversal evidence (Stripe Charge object): disputed, refunded and amount_refunded must all be present with the
    // documented types. A partial refund leaves refunded=false, so amount_refunded is checked on its own. Absent or
    // malformed evidence is a hold, never assumed clean.
    public static string? Reversal(JsonElement charge)
    {
        if (charge.ValueKind != JsonValueKind.Object
            || !charge.TryGetProperty("disputed", out var disputed) || disputed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !charge.TryGetProperty("refunded", out var refunded) || refunded.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !charge.TryGetProperty("amount_refunded", out var amountRefunded) || amountRefunded.ValueKind != JsonValueKind.Number
            || !amountRefunded.TryGetInt64(out var refundedMinor) || refundedMinor < 0)
            return "REVERSAL_EVIDENCE_MISSING";
        if (disputed.ValueKind == JsonValueKind.True) return "DISPUTED";
        if (refunded.ValueKind == JsonValueKind.True) return "REFUNDED";
        return refundedMinor > 0 ? "PARTIALLY_REFUNDED" : null;
    }
}
