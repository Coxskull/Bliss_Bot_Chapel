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

// AGM-015 T02 financial regression. (1) The local CPM reference (two stored 30s/60s anchors on the nonlinear duration
// curve) gives an exact, NONBINDING price per 1,000 eligible impressions: no Bliss record measures a creator's eligible
// local impressions, so platform views are never substituted, no placement total is derived and QuoteService refuses it
// as a quote line. (2) An approved creator floor settles exactly under the commission policy (owner-approved 2000-2500
// bps, reference 2250, used here as isolated test configuration; production reads configuration only), with evidence-
// backed production costs, tax and the customer's own stated budget for the same opportunity, market and currency.
// All values are synthetic fixtures. No universal fixed price exists anywhere in this path.
public sealed class DynamicQuotationRegressionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid Slot = Guid.Parse("99999999-9999-9999-9999-999999999992");
    private const string Channel = "RADIO";
    private const string Calibration = "synthetic-t02/1";
    private static readonly CommissionPolicy ApprovedPolicyFixture = new(2000, 2500);
    private const int ReferenceRate = 2250;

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
    public async Task Local_cpm_gives_an_exact_nonbinding_unit_price_on_the_nonlinear_curve_and_replays()
    {
        await using var db = TestDb.CreateContext();
        await SeedAsync(db);
        var (a30, a60) = await AnchorsAsync(db, verified: true, "exact");
        var rates = new RateRecommendationService(db);

        var r30 = (await rates.GenerateAsync(Command("t02-30", 30, a30, a60))).Recommendation;
        var r60 = (await rates.GenerateAsync(Command("t02-60", 60, a30, a60))).Recommendation;
        var r120 = (await rates.GenerateAsync(Command("t02-120", 120, a30, a60))).Recommendation;

        // PHP per 1,000 eligible impressions: the anchors (80, 100) are kept exactly; 120 s sits on the curve.
        Assert.Equal(80.00m, r30.RangeTarget);
        Assert.Equal(100.00m, r60.RangeTarget);
        Assert.Equal(125.00m, r120.RangeTarget);
        Assert.True(r120.RangeTarget < 2 * r60.RangeTarget);      // twice the duration is not twice the price
        foreach (var r in new[] { r30, r60, r120 })
        {
            Assert.Equal("PHP", r.CurrencyCode);
            Assert.Null(r.EstimatedImpressions);                   // no eligible-impression measurement is invented
            Assert.Equal((r.RangeTarget, r.RangeTarget), (r.RangeLow, r.RangeHigh));
            Assert.True(RateRecommendationService.IsNonbindingReference(r));
            Assert.Contains(r.Factors, f => f.FactorCode == RateRecommendationService.NonbindingReferenceFactor);
            Assert.Contains(r.Factors, f => f.FactorCode == "DURATION_CURVE");
            Assert.DoesNotContain(r.Factors, f => f.FactorCode is "REACH" or "MEASURED_IMPRESSIONS");
            Assert.NotEmpty(r.Sources);
            Assert.All(r.Sources, s => Assert.Equal(("LOCAL_CPM_EVIDENCE", (Guid?)null), (s.Role, s.CreatorPerformanceSnapshotId)));
            using var snapshot = JsonDocument.Parse(r.InputSnapshotJson);
            var root = snapshot.RootElement;
            Assert.Equal("LOCAL_REFERENCE_CPM_V1", root.GetProperty("method").GetString());
            Assert.Equal("PER_1000_ELIGIBLE_IMPRESSIONS", root.GetProperty("amountBasis").GetString());
            Assert.Equal("NO_QUALIFIED_MEASUREMENT", root.GetProperty("eligibleImpressionsStatus").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("eligibleImpressions").ValueKind);
            Assert.False(root.GetProperty("quoteAuthority").GetBoolean());
            Assert.Equal(a30, root.GetProperty("anchor30ObservationId").GetGuid());
        }

        var replay = await rates.GenerateAsync(Command("t02-60", 60, a30, a60));
        Assert.True(replay.IsReplay);
        Assert.Equal(r60.Id, replay.Recommendation.Id);
        Assert.Equal(100.00m, replay.Recommendation.RangeTarget);
    }

    [Fact]
    public async Task A_nonbinding_local_reference_can_never_become_a_quote_line()
    {
        await using var db = TestDb.CreateContext();
        await SeedAsync(db);
        var (a30, a60) = await AnchorsAsync(db, verified: true, "quote");
        var reference = (await new RateRecommendationService(db).GenerateAsync(Command("q1", 60, a30, a60))).Recommendation;
        var quotes = new QuoteService(db);
        var before = await db.Quotes.CountAsync();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => quotes.CreateAsync(new CreateQuoteCommand(
            Phase1DataSeeder.OpportunityAId, "TEST_STAFF", "Local CPM unit reference", [new QuoteLineCommand(reference.Id,
                "Placement", 42m, reference.RangeTarget)], "TEST", "t02-quote-refused")));
        Assert.Equal("RECOMMENDATION_NOT_QUOTE_AUTHORITY", refused.Message);
        Assert.Equal(before, await db.Quotes.CountAsync());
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
    public async Task Platform_views_never_change_the_local_reference_and_stored_records_stay_as_written()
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
        Assert.Equal(100.00m, second.RangeTarget);                                       // views are not eligible impressions
        Assert.Null(second.EstimatedImpressions);
        var stored = await db.RateRecommendations.AsNoTracking().SingleAsync(x => x.Id == first.Id);
        Assert.Equal((100.00m, first.InputSnapshotJson), (stored.RangeTarget, stored.InputSnapshotJson));
    }

    // ---- The Commercial Desk settles the local CPM amount (the creator floor) under the configured policy ----

    private static CustomQuoteDesk.BenchmarkEvidence Production(decimal value = 5000m) =>
        new(Guid.Parse("99999999-9999-4999-8999-999999999999"), Guid.Parse("55555555-5555-4555-8555-555555555555"), "PHP", value,
            4000m, 6000m, "VERIFIED", true, Now.UtcDateTime.AddDays(-30), "video_production_day_rate",
            Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));

    private static CustomQuoteDesk.CustomerBudget Budget(decimal amount, string currency = "PHP", string? market = "PH") =>
        new(Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), amount, currency, CustomerBudgetStatements.Source, market);

    [Fact]
    public void An_approved_creator_floor_settles_exactly_into_commission_creator_compensation_tax_and_total()
    {
        // Synthetic approved creator rate of 4,200.00 PHP on the placement line, i.e. the creator floor.
        var snapshot = CustomQuoteDeskTests.Snapshot(amount: 4200.00m);
        var input = CustomQuoteDeskTests.Input(margin: 0) with { CommissionBasisPoints = ReferenceRate };
        var c = CustomQuoteDesk.Compose(snapshot, input, 1, Now, ApprovedPolicyFixture);
        Assert.Empty(c.Missing);
        var split = Assert.Single(c.CommissionSplits!);
        // Smallest placement whose exact 22.5% split still pays the creator 420,000 minor: 541,935 = 121,935 + 420,000.
        Assert.Equal((541_935L, 121_935L, 420_000L), (split.PlacementMinor, split.AlphaMinor, split.CreatorMinor));
        Assert.InRange(10_000 * split.AlphaMinor, 2000 * split.PlacementMinor, 2500 * split.PlacementMinor);
        Assert.False(PlacementSettlement.Settle(split.PlacementMinor - 1, ReferenceRate, 420_000, ApprovedPolicyFixture).Feasible);
        var q = c.Computation!;
        Assert.Equal((541_935L, 0L, 65_032L, 606_967L), (q.SubtotalMinor!.Value, q.MarginMinor!.Value, q.TaxMinor!.Value, q.TotalMinor!.Value));
        Assert.Equal("PHP", q.CurrencyCode);

        // Evidence-backed production (2 x 5,000.00 PHP) passes through at cost: no markup under the commission policy.
        var withProduction = CustomQuoteDesk.Compose(snapshot with { Benchmarks = [Production()] }, input with
        {
            ExtraCosts = [new CustomQuoteDesk.ExtraCostInput("PRODUCTION", "Two production days", Production().Id, 2)]
        }, 1, Now, ApprovedPolicyFixture);
        Assert.Empty(withProduction.Missing);
        var p = withProduction.Computation!;
        Assert.Equal((1_541_935L, 0L, 185_032L, 1_726_967L), (p.SubtotalMinor!.Value, p.MarginMinor!.Value, p.TaxMinor!.Value, p.TotalMinor!.Value));
        Assert.Equal(420_000L, Assert.Single(withProduction.CommissionSplits!).CreatorMinor);

        // Outside the approved policy the rate is refused rather than clamped into a price.
        Assert.Contains("COMMISSION_RATE_REQUIRED", CustomQuoteDesk.Compose(snapshot, input with { CommissionBasisPoints = 2600 }, 1, Now, ApprovedPolicyFixture).Missing);
        Assert.Contains("COMMISSION_RATE_REQUIRED", CustomQuoteDesk.Compose(snapshot, input with { CommissionBasisPoints = 1900 }, 1, Now, ApprovedPolicyFixture).Missing);
    }

    [Fact]
    public void The_customer_budget_for_the_same_market_and_currency_is_evaluated_to_the_exact_minor_unit()
    {
        var snapshot = CustomQuoteDeskTests.Snapshot(amount: 4200.00m);
        var input = CustomQuoteDeskTests.Input(margin: 0) with { CommissionBasisPoints = ReferenceRate };
        var exact = snapshot with { Budget = Budget(6069.67m, market: "PH") };
        var short1 = snapshot with { Budget = Budget(6069.66m, market: "PH") };
        var within = CustomQuoteDesk.Compose(exact, input, 1, Now, ApprovedPolicyFixture);
        var exceeds = CustomQuoteDesk.Compose(short1, input, 1, Now, ApprovedPolicyFixture);
        Assert.Equal("WITHIN_BUDGET", CustomQuoteDesk.BudgetFitCode(within, exact));
        Assert.Equal("EXCEEDS_BUDGET", CustomQuoteDesk.BudgetFitCode(exceeds, short1));
        Assert.Equal(within.Computation!.TotalMinor, exceeds.Computation!.TotalMinor);     // the budget never moves the price
        Assert.Equal(within.TermsJson, exceeds.TermsJson);                                 // nor the customer terms
        Assert.NotEqual(within.PreviewSha256, exceeds.PreviewSha256);                      // but is bound into the staff preview
        Assert.NotEqual(within.PreviewSha256, CustomQuoteDesk.Compose(snapshot with { Budget = exact.Budget! with { RecordId = Guid.NewGuid() } },
            input, 1, Now, ApprovedPolicyFixture).PreviewSha256);                          // a newer statement changes the preview

        // Another market or currency is reported, never converted or applied.
        var otherMarket = CustomQuoteDesk.Compose(snapshot with { Budget = Budget(9000m, market: "ID") }, input, 1, Now, ApprovedPolicyFixture);
        Assert.Contains("CUSTOMER_BUDGET_MARKET_MISMATCH", otherMarket.Missing);
        Assert.Contains("CUSTOMER_BUDGET_CURRENCY_MISMATCH",
            CustomQuoteDesk.Compose(snapshot with { Budget = Budget(500m, "USD", "PH") }, input, 1, Now, ApprovedPolicyFixture).Missing);
        Assert.Equal("NOT_EVALUATED", CustomQuoteDesk.BudgetFitCode(CustomQuoteDesk.Compose(snapshot, input, 1, Now, ApprovedPolicyFixture), snapshot));
    }

    [Theory]
    [InlineData("6030.76", "PHP", true, 603_076L, null)]
    [InlineData("6030.760", "php", true, 603_076L, null)]       // trailing zero is the same exact value; code normalised
    [InlineData("6030.7", "PHP", true, 603_070L, null)]
    [InlineData("6030.761", "PHP", false, 0L, "BUDGET_AMOUNT_NOT_EXACT_MINOR_UNITS")]
    [InlineData("1500", "JPY", true, 1_500L, null)]
    [InlineData("1500000", "IDR", true, 150_000_000L, null)]  // ISO 4217 IDR exponent 2; legacy exponent-0 intake minors are never copied
    [InlineData("1500000.50", "IDR", true, 150_000_050L, null)]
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
}
