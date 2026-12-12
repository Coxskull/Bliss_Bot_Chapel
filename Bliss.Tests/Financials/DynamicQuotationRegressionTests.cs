using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;
using Bliss.Domain.Commercial;
using Bliss.Domain.Economics;
using Bliss.Infrastructure.Persistence;
using Bliss.Tests.Api;
using Bliss.Tests.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Tests.Financials;

// AGM-015 T02 financial regression: the local CPM reference (two stored 30s/60s anchors on the nonlinear duration curve)
// prices a placement recommendation from measured impressions, exactly once in minor units; that amount is the creator
// floor the Commercial Desk settles under the configured commission policy, with evidence-backed production costs, tax
// and the customer's own stated budget. All values are synthetic fixtures; the commission bounds are illustrative test
// bounds (production reads them from configuration only). No universal fixed price exists anywhere in this path.
public sealed class DynamicQuotationRegressionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid Slot = Guid.Parse("99999999-9999-9999-9999-999999999992");
    private const string Channel = "RADIO";
    private const string Calibration = "synthetic-t02/1";
    private static readonly CommissionPolicy IllustrativePolicy = new(1800, 2700);

    private static async Task SeedAsync(BlissDbContext db)
    {
        await new Phase1DataSeeder(db).SeedAsync();
        await new Phase2DataSeeder(db).SeedAsync();
        await new EconomicsDataSeeder(db).SeedAsync();
        await new EconomicsPhase2DataSeeder(db).SeedAsync();
        await new EconomicsPhase3DataSeeder(db).SeedAsync();
        await new EconomicsPhase4DataSeeder(db).SeedAsync();
    }

    private static string AnchorDocument(int seconds, decimal cpm, string url, string? sourceMarket = "Manila")
    {
        var amount = cpm.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var excerpt = $"Synthetic fixture: {seconds}-second radio, PHP {amount} per 1,000 eligible impressions.";
        return BenchmarkEvidenceTests.Json(d =>
        {
            d["metric"] = $"SYNTHETIC_RADIO_{seconds}S_ELIGIBLE_CPM";
            d["sourceUrl"] = url;
            d["publisher"] = "Fixture publisher";
            d["benchmarkAsOf"] = new System.Text.Json.Nodes.JsonObject
                { ["value"] = BenchmarkEvidenceTests.Retrieved.ToString("yyyy-MM-dd"), ["precision"] = "DAY" };
            d["observedDate"] = BenchmarkEvidenceTests.Retrieved.ToString("yyyy-MM-dd");
            d["excerpt"] = excerpt;
            d["excerptSha256"] = BenchmarkEvidenceProfile.Sha256(excerpt);
            d["evidence"] = excerpt;
            d["sourceMarket"] = sourceMarket;
            d["mediaChannel"] = Channel;
            d["durationSeconds"] = seconds;
            d["denominator"] = new System.Text.Json.Nodes.JsonObject { ["unit"] = "ELIGIBLE_IMPRESSIONS", ["count"] = 1000, ["windowDays"] = null };
            d["currency"] = "PHP";
            d["value"] = amount;
            d["rangeLow"] = null;
            d["rangeHigh"] = null;
            d["reliability"] = "PUBLISHER_STATED_PRICE";
            d["uncertaintyKind"] = "NOT_REPORTED";
            d["uncertaintyNote"] = null;
            d["calibrationVersion"] = Calibration;
        });
    }

    // Stages each anchor through the research service and reviews it with an independent reviewer. verified: the
    // test-only opt-in VERIFIED promotion (production keeps it off); otherwise plain ESTIMATED acceptance.
    private static async Task<(Guid A30, Guid A60)> AnchorsAsync(BlissDbContext db, bool verified, string tag,
        decimal cpm30 = 80m, decimal cpm60 = 100m)
    {
        var service = verified ? new EconomicsResearchService(db, BenchmarkEvidenceTests.VerifiedEnabled) : new EconomicsResearchService(db);
        async Task<Guid> Anchor(int seconds, decimal cpm)
        {
            var url = $"https://example.test/t02-local-cpm-{tag}-{seconds}";
            var run = await service.QueueAsync(new QueueEconomicsResearchCommand(EconomicsDataSeeder.ManilaId,
                $"SYNTHETIC_RADIO_{seconds}S_ELIGIBLE_CPM", null, "RADIO", null, "Synthetic T02 regression.", "TEST_OPERATOR", "TEST",
                $"t02-run-{tag}-{seconds}"));
            var staged = await service.StageCandidateAsync(new StageEconomicsResearchCandidateCommand(run.Run.Id, cpm, null, null, "PHP",
                "Fixture publisher", url, "PUBLISHED_RATE_CARD", null, BenchmarkEvidenceTests.Retrieved,
                EconomicsConfidenceLevels.Medium, ObservationVerificationStatuses.Estimated, "TEST", AnchorDocument(seconds, cpm, url), "SUPPLIER_RESEARCH",
                $"t02-stage-{tag}-{seconds}"));
            var decision = verified ? EconomicsResearchReviewDecisions.VerifyAndApproveSource : EconomicsResearchReviewDecisions.Accept;
            var reviewed = await service.ReviewCandidateAsync(new ReviewEconomicsResearchCandidateCommand(Assert.Single(staged.Run.Candidates).Id,
                decision, "INDEPENDENT_REVIEWER", "Synthetic fixture only.", "TEST", $"t02-review-{tag}-{seconds}"));
            return Assert.Single(reviewed.Run.Candidates).PromotedObservationId!.Value;
        }
        return (await Anchor(30, cpm30), await Anchor(60, cpm60));
    }

    private static GenerateRateRecommendationCommand Command(string key, int seconds, Guid a30, Guid a60, string model = "CPM",
        string calibration = Calibration) =>
        new(Phase1DataSeeder.CreatorId, Slot, EconomicsDataSeeder.ManilaId, model, seconds, Phase1DataSeeder.OpportunityAId,
            Phase1DataSeeder.MatchAId, "WOMENS_FOOTWEAR", "Reach women 18-34 in Manila", "TEST", key,
            new LocalCpmReference(a30, a60, Channel, calibration));

    [Fact]
    public async Task Local_cpm_prices_exact_minor_units_on_the_nonlinear_curve_and_replays()
    {
        await using var db = TestDb.CreateContext();
        await SeedAsync(db);
        var (a30, a60) = await AnchorsAsync(db, verified: true, "exact");
        var rates = new RateRecommendationService(db);

        var r30 = (await rates.GenerateAsync(Command("t02-30", 30, a30, a60))).Recommendation;
        var r60 = (await rates.GenerateAsync(Command("t02-60", 60, a30, a60))).Recommendation;
        var r120 = (await rates.GenerateAsync(Command("t02-120", 120, a30, a60))).Recommendation;

        // 42,000 measured impressions: PHP 80 and 100 per 1,000 at the anchors are kept exactly; 120 s sits on the curve.
        Assert.Equal(3360.00m, r30.RangeTarget);
        Assert.Equal(4200.00m, r60.RangeTarget);
        Assert.Equal(5250.00m, r120.RangeTarget);
        Assert.True(r120.RangeTarget < 2 * r60.RangeTarget);      // twice the duration is not twice the price
        foreach (var r in new[] { r30, r60, r120 })
        {
            Assert.Equal("PHP", r.CurrencyCode);
            Assert.Equal(42_000, r.EstimatedImpressions);
            Assert.Equal((r.RangeTarget, r.RangeTarget), (r.RangeLow, r.RangeHigh));
            Assert.Equal(decimal.Round(r.RangeTarget, 2), r.RangeTarget);
            Assert.Contains(r.Factors, f => f.FactorCode == "DURATION_CURVE");
            Assert.Contains(r.Factors, f => f.FactorCode == "LOCAL_CPM_ANCHORS");
            Assert.All(r.Sources, s => Assert.Equal("LOCAL_CPM_EVIDENCE", s.Role));
            Assert.NotEmpty(r.Sources);
            using var snapshot = JsonDocument.Parse(r.InputSnapshotJson);
            Assert.Equal("LOCAL_REFERENCE_CPM_V1", snapshot.RootElement.GetProperty("method").GetString());
            Assert.False(snapshot.RootElement.GetProperty("quoteAuthority").GetBoolean());
            Assert.Equal(a30, snapshot.RootElement.GetProperty("anchor30ObservationId").GetGuid());
        }

        var replay = await rates.GenerateAsync(Command("t02-60", 60, a30, a60));
        Assert.True(replay.IsReplay);
        Assert.Equal(r60.Id, replay.Recommendation.Id);
        Assert.Equal(4200.00m, replay.Recommendation.RangeTarget);
    }

    [Fact]
    public void Local_cpm_amount_rounds_once_half_away_from_zero_to_the_currency_minor_unit()
    {
        Assert.Equal(0.01m, RateRecommendationService.LocalCpmAmount(0.25m, 21, 2));       // 0.00525 -> 0.01
        Assert.Equal(5m, RateRecommendationService.LocalCpmAmount(4.5m, 1000, 0));          // JPY-style exponent 0
        Assert.Equal(1.235m, RateRecommendationService.LocalCpmAmount(1.2345m, 1000, 3));   // exponent 3
        Assert.Throws<OverflowException>(() => RateRecommendationService.LocalCpmAmount(decimal.MaxValue, 2, 2));
    }

    [Fact]
    public async Task Unqualified_or_mismatched_local_evidence_prices_nothing()
    {
        await using var db = TestDb.CreateContext();
        await SeedAsync(db);
        var (e30, e60) = await AnchorsAsync(db, verified: false, "estimated");
        var (v30, v60) = await AnchorsAsync(db, verified: true, "verified", 81m, 101m);
        var rates = new RateRecommendationService(db);
        var before = await db.RateRecommendations.CountAsync();

        async Task<string> Refusal(GenerateRateRecommendationCommand c) =>
            (await Assert.ThrowsAsync<InvalidOperationException>(() => rates.GenerateAsync(c))).Message;

        Assert.Equal("LOCAL_CPM_ANCHORS_NOT_QUALIFIED", await Refusal(Command("r1", 60, e30, e60)));             // ESTIMATED only
        Assert.Equal("LOCAL_CPM_ANCHORS_NOT_QUALIFIED", await Refusal(Command("r2", 60, v60, v30)));             // anchors swapped
        Assert.Equal("LOCAL_CPM_ANCHORS_NOT_QUALIFIED", await Refusal(Command("r3", 60, v30, v60, calibration: "other/1")));
        Assert.Equal("LOCAL_CPM_ANCHORS_NOT_FOUND", await Refusal(Command("r4", 60, Guid.NewGuid(), v60)));
        Assert.Equal("LOCAL_CPM_REQUIRES_CPM_PRICING_MODEL", await Refusal(Command("r5", 60, v30, v60, PricingModelCodes.FlatPlacement)));
        Assert.Equal(before, await db.RateRecommendations.CountAsync());
    }

    [Fact]
    public async Task Stored_recommendations_are_historical_and_new_measurements_only_affect_new_ones()
    {
        await using var db = TestDb.CreateContext();
        await SeedAsync(db);
        var (a30, a60) = await AnchorsAsync(db, verified: true, "history");
        var rates = new RateRecommendationService(db);
        var first = (await rates.GenerateAsync(Command("h1", 60, a30, a60))).Recommendation;

        var latest = await db.CreatorPerformanceSnapshots.AsNoTracking().Where(x => x.CreatorId == Phase1DataSeeder.CreatorId)
            .OrderByDescending(x => x.CapturedAt).ThenByDescending(x => x.Id).FirstAsync();
        db.CreatorPerformanceSnapshots.Add(new Bliss.Domain.Entities.CreatorPerformanceSnapshot
        {
            Id = Guid.NewGuid(), CreatorId = latest.CreatorId, ContentItemId = latest.ContentItemId, AverageViews = 50_000,
            CapturedAt = latest.CapturedAt.AddDays(1), ResearchSourceId = latest.ResearchSourceId, Platform = latest.Platform,
            ConfidenceLevel = latest.ConfidenceLevel, VerificationStatus = latest.VerificationStatus, CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var second = (await rates.GenerateAsync(Command("h2", 60, a30, a60))).Recommendation;
        Assert.Equal(5000.00m, second.RangeTarget);                                     // 100 x 50,000 / 1,000
        var stored = await db.RateRecommendations.AsNoTracking().SingleAsync(x => x.Id == first.Id);
        Assert.Equal((4200.00m, 42_000), (stored.RangeTarget, stored.EstimatedImpressions));
        Assert.Equal(first.InputSnapshotJson, stored.InputSnapshotJson);
    }

    // ---- The Commercial Desk settles the local CPM amount (the creator floor) under the configured policy ----

    private static CustomQuoteDesk.BenchmarkEvidence Production(decimal value = 5000m) =>
        new(Guid.Parse("99999999-9999-4999-8999-999999999999"), Guid.Parse("55555555-5555-4555-8555-555555555555"), "PHP", value,
            4000m, 6000m, "VERIFIED", true, Now.UtcDateTime.AddDays(-30), "video_production_day_rate",
            Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));

    private static CustomQuoteDesk.CustomerBudget Budget(decimal amount, string currency = "PHP") =>
        new(Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), amount, currency, CustomerBudgetStatements.Source);

    [Fact]
    public void The_local_cpm_amount_settles_exactly_into_commission_creator_compensation_tax_and_total()
    {
        // The 60 s local CPM recommendation (4,200.00 PHP) is the placement line and therefore the creator floor.
        var snapshot = CustomQuoteDeskTests.Snapshot(amount: 4200.00m);
        var input = CustomQuoteDeskTests.Input(margin: 0) with { CommissionBasisPoints = 2200 };
        var c = CustomQuoteDesk.Compose(snapshot, input, 1, Now, IllustrativePolicy);
        Assert.Empty(c.Missing);
        var split = Assert.Single(c.CommissionSplits!);
        // Smallest placement whose exact 22% split still pays the creator 420,000 minor: 538,461 = 118,461 + 420,000.
        Assert.Equal((538_461L, 118_461L, 420_000L), (split.PlacementMinor, split.AlphaMinor, split.CreatorMinor));
        Assert.False(PlacementSettlement.Settle(split.PlacementMinor - 1, 2200, 420_000, IllustrativePolicy).Feasible);
        var q = c.Computation!;
        Assert.Equal((538_461L, 0L, 64_615L, 603_076L), (q.SubtotalMinor!.Value, q.MarginMinor!.Value, q.TaxMinor!.Value, q.TotalMinor!.Value));
        Assert.Equal("PHP", q.CurrencyCode);

        // Evidence-backed production (2 x 5,000.00 PHP) passes through at cost: no markup under the commission policy.
        var withProduction = CustomQuoteDesk.Compose(snapshot with { Benchmarks = [Production()] }, input with
        {
            ExtraCosts = [new CustomQuoteDesk.ExtraCostInput("PRODUCTION", "Two production days", Production().Id, 2)]
        }, 1, Now, IllustrativePolicy);
        Assert.Empty(withProduction.Missing);
        var p = withProduction.Computation!;
        Assert.Equal((1_538_461L, 0L, 184_615L, 1_723_076L), (p.SubtotalMinor!.Value, p.MarginMinor!.Value, p.TaxMinor!.Value, p.TotalMinor!.Value));
        Assert.Equal(420_000L, Assert.Single(withProduction.CommissionSplits!).CreatorMinor);
    }

    [Fact]
    public void The_customer_stated_budget_is_evaluated_to_the_exact_minor_unit_without_changing_the_price()
    {
        var snapshot = CustomQuoteDeskTests.Snapshot(amount: 4200.00m);
        var input = CustomQuoteDeskTests.Input(margin: 0) with { CommissionBasisPoints = 2200 };
        var exact = snapshot with { Budget = Budget(6030.76m) };
        var short1 = snapshot with { Budget = Budget(6030.75m) };
        var within = CustomQuoteDesk.Compose(exact, input, 1, Now, IllustrativePolicy);
        var exceeds = CustomQuoteDesk.Compose(short1, input, 1, Now, IllustrativePolicy);
        Assert.Equal("WITHIN_BUDGET", CustomQuoteDesk.BudgetFitCode(within, exact));
        Assert.Equal("EXCEEDS_BUDGET", CustomQuoteDesk.BudgetFitCode(exceeds, short1));
        Assert.Equal(within.Computation!.TotalMinor, exceeds.Computation!.TotalMinor);     // the budget never moves the price
        Assert.Equal(within.TermsJson, exceeds.TermsJson);                                 // nor the customer terms
        Assert.Contains("CUSTOMER_BUDGET_CURRENCY_MISMATCH",
            CustomQuoteDesk.Compose(snapshot with { Budget = Budget(500m, "USD") }, input, 1, Now, IllustrativePolicy).Missing);
        Assert.Equal("NOT_EVALUATED", CustomQuoteDesk.BudgetFitCode(CustomQuoteDesk.Compose(snapshot, input, 1, Now, IllustrativePolicy), snapshot));
    }

    [Theory]
    [InlineData("6030.76", "PHP", true, 603_076L, null)]
    [InlineData("6030.760", "php", true, 603_076L, null)]       // trailing zero is the same exact value; code normalised
    [InlineData("6030.7", "PHP", true, 603_070L, null)]
    [InlineData("6030.761", "PHP", false, 0L, "BUDGET_AMOUNT_NOT_EXACT_MINOR_UNITS")]
    [InlineData("1500", "JPY", true, 1_500L, null)]
    [InlineData("1500.5", "JPY", false, 0L, "BUDGET_AMOUNT_NOT_EXACT_MINOR_UNITS")]
    [InlineData("0", "PHP", false, 0L, "BUDGET_AMOUNT_OUT_OF_RANGE")]
    [InlineData("-1", "PHP", false, 0L, "BUDGET_AMOUNT_NOT_EXACT_DECIMAL")]
    [InlineData("1e3", "PHP", false, 0L, "BUDGET_AMOUNT_NOT_EXACT_DECIMAL")]
    [InlineData("1,000", "PHP", false, 0L, "BUDGET_AMOUNT_NOT_EXACT_DECIMAL")]
    [InlineData("100", "XYZ", false, 0L, "CURRENCY_UNSUPPORTED")]
    [InlineData("100", null, false, 0L, "CURRENCY_UNSUPPORTED")]
    public void Stated_budgets_parse_exactly_in_the_currency_minor_unit_or_are_refused(string amount, string? currency, bool ok,
        long minor, string? refusal)
    {
        var parsed = CustomerBudgetStatements.TryParse(amount, currency, out var m, out _, out var code);
        Assert.Equal(ok, parsed);
        Assert.Equal(minor, m);
        Assert.Equal(refusal, code);
    }

    [Fact]
    public void The_budget_route_is_exact_get_and_post_and_its_installer_is_a_separate_exclusive_invocation()
    {
        const string path = "/api/advertisers/my-campaign-drafts/budget";
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("DELETE", new PathString(path)));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("PUT", new PathString(path)));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path + "/other")));

        Assert.True(MigrationCommand.CustomerBudgetStatementsRequested(["--migrate", "--customer-budget-statements"]));
        Assert.False(MigrationCommand.CustomerBudgetStatementsRequested(["--customer-budget-statements"]));
        Assert.False(MigrationCommand.CustomerBudgetStatementsRequested(["--migrate", "--customer-budget-statements", "--economics-reference-market"]));
        Assert.False(MigrationCommand.EconomicsReferenceMarketRequested(["--migrate", "--customer-budget-statements"]));
    }

    [Fact]
    public void Placement_rate_requests_take_all_four_local_cpm_fields_or_none()
    {
        var match = Guid.NewGuid();
        var plain = new Bliss.Api.Controllers.StaffPlacementQuoteController.RateRequest(match, Slot, EconomicsDataSeeder.ManilaId, "CPM");
        Assert.Null(Bliss.Api.Controllers.StaffPlacementQuoteController.LocalCpm(plain, out var invalid));
        Assert.False(invalid);
        var full = plain with { LocalCpmAnchor30ObservationId = Guid.NewGuid(), LocalCpmAnchor60ObservationId = Guid.NewGuid(),
            LocalCpmMediaChannel = Channel, LocalCpmCalibrationVersion = Calibration };
        Assert.Equal(full.LocalCpmAnchor30ObservationId, Bliss.Api.Controllers.StaffPlacementQuoteController.LocalCpm(full, out invalid)!.Anchor30ObservationId);
        Assert.False(invalid);
        foreach (var partial in new[] { full with { LocalCpmCalibrationVersion = null }, full with { LocalCpmAnchor60ObservationId = Guid.Empty },
                     full with { LocalCpmMediaChannel = "RADIO\n" } })
        {
            Assert.Null(Bliss.Api.Controllers.StaffPlacementQuoteController.LocalCpm(partial, out invalid));
            Assert.True(invalid);
        }
    }
}
