using System.Text.Json;
using Bliss.Api.Controllers;

namespace Bliss.Tests.Api;

public sealed class CustomerValueReadbackTests
{
    [Fact]
    public void Paid_history_groups_distinct_advertisers_without_identifiers()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var paid = new CommercialOrdersReadbackController.OfferState(true, true, false);
        var unpaid = new CommercialOrdersReadbackController.OfferState(true, false, false);
        var result = JsonSerializer.SerializeToElement(CommercialOrdersReadbackController.ProjectCustomerValue(
            new CommercialOrdersReadbackController.CustomerOrder[] { new(a, paid), new(a, paid), new(b, paid), new(Guid.NewGuid(), unpaid) },
            DateTimeOffset.UnixEpoch, true));
        Assert.Equal(2, result.GetProperty("paying_advertisers").GetInt32());
        Assert.Equal(1, result.GetProperty("repeat_paying_advertisers").GetInt32());
        Assert.Equal(3, result.GetProperty("historical_paid_orders").GetInt32());
        Assert.Equal(44700L, result.GetProperty("historical_gross_usd_cents").GetInt64());
        Assert.Equal(22350m, result.GetProperty("mean_historical_gross_per_paying_advertiser_usd_cents").GetDecimal());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("predicted_lifetime_value_usd_cents").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("recurring_revenue_usd_cents").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("net_revenue_usd_cents").ValueKind);
        Assert.DoesNotContain(a.ToString(), result.GetRawText());
        Assert.DoesNotContain(b.ToString(), result.GetRawText());
    }

    [Fact]
    public void Unavailable_and_known_empty_histories_are_distinct()
    {
        var unknown = JsonSerializer.SerializeToElement(CommercialOrdersReadbackController.ProjectCustomerValue(null, DateTimeOffset.UnixEpoch, true));
        Assert.Equal("UNAVAILABLE", unknown.GetProperty("ledger_status").GetString());
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("paying_advertisers").ValueKind);
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("historical_gross_usd_cents").ValueKind);
        var empty = JsonSerializer.SerializeToElement(CommercialOrdersReadbackController.ProjectCustomerValue(
            Array.Empty<CommercialOrdersReadbackController.CustomerOrder>(), DateTimeOffset.UnixEpoch, false));
        Assert.Equal("test", empty.GetProperty("environment").GetString());
        Assert.Equal(0, empty.GetProperty("paying_advertisers").GetInt32());
        Assert.Equal(0L, empty.GetProperty("historical_gross_usd_cents").GetInt64());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("mean_historical_gross_per_paying_advertiser_usd_cents").ValueKind);
    }
}
