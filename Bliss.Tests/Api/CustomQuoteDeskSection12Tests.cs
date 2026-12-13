using Bliss.Api.Operations;
using Bliss.Domain.Commercial;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Bliss.Tests.Api;

// AGM-015 T03 section 12: quote composition under the approved 2000-2500 bps commission policy reference, using the
// existing per-line settlement in CustomQuoteDesk.Compose. Synthetic fixtures only; no policy or issuance is activated.
public sealed class CustomQuoteDeskSection12Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 6, 0, 0, TimeSpan.Zero);
    private static readonly CommissionPolicy Policy = new(2000, 2500);
    private static readonly Guid Benchmark = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private const string Plan = "1111111111111111111111111111111111111111111111111111111111111111";

    private static CustomQuoteDesk.DeskInput Commissioned(int rate) => CustomQuoteDeskTests.Input(margin: 0) with { CommissionBasisPoints = rate };

    private static CustomQuoteDesk.DeskLine Line(string id, decimal amount, string currency = "PHP") =>
        new(Guid.Parse(id), Guid.Parse("88888888-8888-4888-8888-888888888888"), "Creator placement " + id[..4], amount, currency, true, Plan);

    private static CustomQuoteDesk.BenchmarkEvidence Evidence(decimal value, Guid? id = null) =>
        new(id ?? Benchmark, Guid.Parse("55555555-5555-4555-8555-555555555555"), "PHP", value, null, null, "VERIFIED", true,
            Now.UtcDateTime.AddDays(-30), "video_production_day_rate", Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));

    private static void AssertWithinPolicy(PlacementSplit s)
    {
        Assert.True(s.Feasible);
        Assert.Equal(s.PlacementMinor, s.AlphaMinor + s.CreatorMinor);
        Assert.InRange(10_000 * s.AlphaMinor, 2000 * s.PlacementMinor, 2500 * s.PlacementMinor);
    }

    [Fact]
    public void Per_line_splits_and_the_aggregate_quote_are_consistent_at_the_policy_reference()
    {
        var snapshot = CustomQuoteDeskTests.Snapshot() with
        {
            Lines = [Line("77777777-7777-4777-8777-777777777777", 10_000.00m), Line("77777777-7777-4777-8777-777777777778", 2_500.50m)],
        };
        var c = CustomQuoteDesk.Compose(snapshot, Commissioned(2250), 1, Now, Policy);
        Assert.Empty(c.Missing);
        Assert.Equal(2, c.CommissionSplits!.Count);
        foreach (var s in c.CommissionSplits) AssertWithinPolicy(s);
        Assert.Equal((1_290_322L, 290_322L, 1_000_000L), (c.CommissionSplits[0].PlacementMinor, c.CommissionSplits[0].AlphaMinor, c.CommissionSplits[0].CreatorMinor));
        Assert.Equal((322_644L, 72_594L, 250_050L), (c.CommissionSplits[1].PlacementMinor, c.CommissionSplits[1].AlphaMinor, c.CommissionSplits[1].CreatorMinor));

        var placements = c.CommissionSplits.Sum(s => s.PlacementMinor);
        var alpha = c.CommissionSplits.Sum(s => s.AlphaMinor);
        // Settled per line, so the aggregate commission is also inside the policy and the subtotal is the sum of lines.
        Assert.InRange(10_000 * alpha, 2000 * placements, 2500 * placements);
        Assert.Equal(1_612_966L, placements);
        Assert.Equal(placements, c.Computation!.SubtotalMinor);
        Assert.Equal(c.Request!.Costs.Sum(x => x.AmountMinor), c.Computation.SubtotalMinor);
        Assert.Equal(0, c.Computation.MarginMinor);
        Assert.Equal(193_556L, c.Computation.TaxMinor);                       // 12% of 1,612,966 = 193,555.92, half-up
        Assert.Equal(1_806_522L, c.Computation.TotalMinor);
        Assert.Equal(c.Computation.SubtotalMinor + c.Computation.MarginMinor + c.Computation.TaxMinor, c.Computation.TotalMinor);
        Assert.Contains("\"alphaMinor\":290322", c.CostEvidenceJson);
        Assert.Contains("\"alphaMinor\":72594", c.CostEvidenceJson);
    }

    [Fact]
    public void Extra_costs_join_the_subtotal_but_never_the_commission_base()
    {
        var snapshot = CustomQuoteDeskTests.Snapshot() with
        {
            Lines = [Line("77777777-7777-4777-8777-777777777777", 10_000.00m), Line("77777777-7777-4777-8777-777777777778", 2_500.50m)],
            Benchmarks = [Evidence(5_000m)],
        };
        var input = Commissioned(2250) with { ExtraCosts = [new CustomQuoteDesk.ExtraCostInput("PRODUCTION", "Two production days", Benchmark, 2)] };
        var c = CustomQuoteDesk.Compose(snapshot, input, 1, Now, Policy);
        Assert.Empty(c.Missing);
        var placements = c.CommissionSplits!.Sum(s => s.PlacementMinor);
        Assert.Equal(1_612_966L, placements);
        Assert.Equal(placements + 1_000_000, c.Computation!.SubtotalMinor);
        Assert.Equal(313_556L, c.Computation.TaxMinor);
        Assert.Equal(2_926_522L, c.Computation.TotalMinor);
    }

    [Theory]
    [InlineData("JPY", "10000")]
    [InlineData("PHP", "100.00")]
    [InlineData("KWD", "10.000")]
    public void Settlement_is_exact_in_each_currencys_own_minor_units(string currency, string floor)
    {
        // The same 10,000-minor-unit creator floor in 0-, 2- and 3-decimal currencies settles identically in minor units.
        var snapshot = CustomQuoteDeskTests.Snapshot(marketCurrency: currency, versionCurrency: currency,
            amount: decimal.Parse(floor, System.Globalization.CultureInfo.InvariantCulture));
        var c = CustomQuoteDesk.Compose(snapshot, Commissioned(2500), 1, Now, Policy);
        Assert.Empty(c.Missing);
        var s = Assert.Single(c.CommissionSplits!);
        AssertWithinPolicy(s);
        Assert.Equal((13_333L, 3_333L, 10_000L), (s.PlacementMinor, s.AlphaMinor, s.CreatorMinor));
        Assert.Equal(currency, c.Request!.CurrencyCode);
        Assert.Contains($"\"currency\":\"{currency}\"", c.CostEvidenceJson);
    }

    [Fact]
    public void A_floor_with_sub_minor_precision_is_refused_not_rounded()
    {
        var c = CustomQuoteDesk.Compose(CustomQuoteDeskTests.Snapshot(amount: 100.005m), Commissioned(2250), 1, Now, Policy);
        Assert.Contains("COST_AMOUNT_NOT_EXACT_MINOR_UNITS:0", c.Missing);
        Assert.Null(c.Computation!.TotalMinor);
    }

    [Fact]
    public void An_extra_cost_that_overflows_64_bit_minor_units_is_refused_not_thrown()
    {
        var snapshot = CustomQuoteDeskTests.Snapshot() with { Benchmarks = [Evidence(92_233_720_368_547_758.07m)] };   // long.MaxValue centavos
        var input = Commissioned(2250) with { ExtraCosts = [new CustomQuoteDesk.ExtraCostInput("PRODUCTION", "Two production days", Benchmark, 2)] };
        var c = CustomQuoteDesk.Compose(snapshot, input, 1, Now, Policy);
        Assert.Contains("EXTRA_COST_AMOUNT_OUT_OF_RANGE:0", c.Missing);
        Assert.Null(c.Computation!.TotalMinor);
    }

    [Fact]
    public void The_policy_reference_is_read_only_from_configuration_and_nothing_is_activated_by_default()
    {
        IConfiguration Config(params (string, string)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();
        Assert.Null(CustomQuoteDesk.Commission(Config()));
        Assert.Equal(Policy, CustomQuoteDesk.Commission(Config((CustomQuoteDesk.CommissionMinimumKey, "2000"), (CustomQuoteDesk.CommissionMaximumKey, "2500"))));
        Assert.False(CustomQuoteDesk.DeskEnabled(Config()));
        Assert.False(CustomQuoteDesk.IssuanceEnabled(Config()));
    }

    [Theory]
    [InlineData("MAX", "PHP", false, 0L)]
    [InlineData("MAX", "KWD", false, 0L)]
    [InlineData("MAX", "JPY", false, 0L)]
    [InlineData("92233720368547758.07", "PHP", true, long.MaxValue)]
    [InlineData("92233720368547758.08", "PHP", false, 0L)]
    [InlineData("9223372036854775.807", "KWD", true, long.MaxValue)]
    [InlineData("9223372036854775807", "JPY", true, long.MaxValue)]
    public void Minor_unit_conversion_refuses_unrepresentable_amounts_without_throwing(string amount, string currency, bool ok, long minor)
    {
        var value = amount == "MAX" ? decimal.MaxValue : decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(ok, CustomQuoteDesk.TryMinorUnits(value, currency, out var result));
        Assert.Equal(minor, result);
    }

    [Fact]
    public void An_unrepresentable_customer_budget_is_reported_invalid_and_changes_no_amount()
    {
        var snapshot = CustomQuoteDeskTests.Snapshot() with
        {
            Budget = new CustomQuoteDesk.CustomerBudget(Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), decimal.MaxValue, "PHP", "Synthetic brief"),
        };
        var c = CustomQuoteDesk.Compose(snapshot, Commissioned(2250), 1, Now, Policy);
        Assert.Contains("CUSTOMER_BUDGET_INVALID", c.Missing);
        Assert.Null(c.Request);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_unpriceable_line_withholds_every_amount_instead_of_a_partial_total(bool commissioned)
    {
        var snapshot = CustomQuoteDeskTests.Snapshot() with
        {
            Lines = [Line("77777777-7777-4777-8777-777777777777", 10_000.00m), Line("77777777-7777-4777-8777-777777777778", 100.005m)],
        };
        var c = commissioned
            ? CustomQuoteDesk.Compose(snapshot, Commissioned(2250), 1, Now, Policy)
            : CustomQuoteDesk.Compose(snapshot, CustomQuoteDeskTests.Input(), 1, Now);
        Assert.Contains("COST_AMOUNT_NOT_EXACT_MINOR_UNITS:1", c.Missing);
        Assert.Null(c.Request);
        Assert.Equal(QuoteComputationStatus.InformationRequired, c.Computation!.Status);
        Assert.Null(c.Computation.SubtotalMinor);
        Assert.Null(c.Computation.TaxMinor);
        Assert.Null(c.Computation.TotalMinor);
    }

    [Fact]
    public void Q01_tiny_lines_settle_per_line_and_are_never_resettled_as_an_aggregate()
    {
        Guid Id(int n) => Guid.Parse($"9999999{n}-9999-4999-8999-999999999999");
        var snapshot = CustomQuoteDeskTests.Snapshot() with
        {
            Lines = [Line("77777777-7777-4777-8777-777777777777", 0.13m), Line("77777777-7777-4777-8777-777777777778", 0.13m)],
            Benchmarks = [Evidence(0.07m, Id(1)), Evidence(0.11m, Id(2)), Evidence(0.13m, Id(3))],
        };
        var input = Commissioned(2250) with
        {
            ExtraCosts = [new("PRODUCTION", "Synthetic extra 1", Id(1), 1), new("PRODUCTION", "Synthetic extra 2", Id(2), 1),
                new("PRODUCTION", "Synthetic extra 3", Id(3), 1)],
        };
        var c = CustomQuoteDesk.Compose(snapshot, input, 1, Now, Policy);
        Assert.Empty(c.Missing);
        Assert.All(c.CommissionSplits!, s => Assert.Equal((17L, 4L, 13L), (s.PlacementMinor, s.AlphaMinor, s.CreatorMinor)));
        // Aggregate of the per-line splits: P 34 = A 8 + C 26, inside 20-25%. Resettling 34 as one amount would give A 7.
        Assert.Equal(8L, c.CommissionSplits!.Sum(s => s.AlphaMinor));
        Assert.Equal(7L, PlacementSettlement.Settle(34, 2250, 0, Policy).AlphaMinor);
        Assert.Equal(65L, c.Computation!.SubtotalMinor);                          // 34 + extras 7 + 11 + 13, no added commission
        Assert.Equal(8L, c.Computation.TaxMinor);                                 // 12% of 65 = 7.8, half-up
        Assert.Equal(73L, c.Computation.TotalMinor);
    }

    [Fact]
    public void Q02_tax_is_rounded_once_on_the_quote_not_per_line()
    {
        var snapshot = CustomQuoteDeskTests.Snapshot() with
        {
            Lines = [Line("77777777-7777-4777-8777-777777777777", 0.03m), Line("77777777-7777-4777-8777-777777777778", 0.03m)],
        };
        var c = CustomQuoteDesk.Compose(snapshot, Commissioned(2250), 1, Now, Policy);
        Assert.Empty(c.Missing);
        Assert.All(c.CommissionSplits!, s => Assert.Equal((4L, 1L, 3L), (s.PlacementMinor, s.AlphaMinor, s.CreatorMinor)));
        Assert.Equal(8L, c.Computation!.SubtotalMinor);
        Assert.Equal(1L, c.Computation.TaxMinor);                                 // 0.96 half-up; per-line 0.48 would round to 0 twice
        Assert.Equal(9L, c.Computation.TotalMinor);
    }
}
