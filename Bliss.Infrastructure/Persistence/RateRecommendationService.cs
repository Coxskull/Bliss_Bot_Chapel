using System.Text.Json;
using Bliss.Domain.Economics;
using Bliss.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Infrastructure.Persistence;

public sealed record GenerateRateRecommendationCommand(
    Guid CreatorId,
    Guid AdInventorySlotId,
    Guid GeographicMarketId,
    string PricingModelCode,
    int? DurationSeconds,
    Guid? AdvertiserOpportunityId,
    Guid? BlissMatchId,
    string? IndustryCategory,
    string? CampaignObjective,
    string SourceSystem,
    string IdempotencyKey,
    LocalCpmReference? LocalCpm = null);

/// <summary>AGM-015 T02: a nonbinding local reference price per 1,000 eligible impressions from two explicitly selected,
/// qualified local 30s/60s CPM observations on the nonlinear duration curve. No fallback, default or universal rate, and
/// no quote authority until a qualified eligible-impression measurement exists.</summary>
public sealed record LocalCpmReference(Guid Anchor30ObservationId, Guid Anchor60ObservationId, string MediaChannel, string CalibrationVersion);

public sealed record RateRecommendationResult(RateRecommendation Recommendation, bool IsReplay);

public sealed class RateRecommendationService
{
    private readonly BlissDbContext _db;

    public RateRecommendationService(BlissDbContext db)
    {
        _db = db;
    }

    public async Task<RateRecommendationResult> GenerateAsync(
        GenerateRateRecommendationCommand command,
        CancellationToken cancellationToken = default)
    {
        var sourceSystem = Required(command.SourceSystem, "SourceSystem", 64);
        var idempotencyKey = Required(command.IdempotencyKey, "IdempotencyKey", 128);
        var replay = await RecommendationGraph()
            .SingleOrDefaultAsync(
                x => x.SourceSystem == sourceSystem && x.IdempotencyKey == idempotencyKey,
                cancellationToken);
        if (replay is not null) return new(replay, true);

        var creator = await _db.Creators.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == command.CreatorId, cancellationToken)
            ?? throw new InvalidOperationException("CreatorId does not reference a creator.");
        var slot = await _db.AdInventorySlots.AsNoTracking()
            .Include(x => x.ContentItem)
            .SingleOrDefaultAsync(x => x.Id == command.AdInventorySlotId, cancellationToken)
            ?? throw new InvalidOperationException("AdInventorySlotId does not reference inventory.");
        if (slot.ContentItem.CreatorId != creator.Id)
            throw new InvalidOperationException("Inventory does not belong to the selected creator.");

        var market = await _db.GeographicMarkets.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == command.GeographicMarketId, cancellationToken)
            ?? throw new InvalidOperationException("GeographicMarketId does not reference a market.");
        var pricingModel = await _db.PricingModels.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Code == command.PricingModelCode, cancellationToken)
            ?? throw new InvalidOperationException("PricingModelCode is unknown.");
        var ruleVersion = await _db.PricingRuleVersions.AsNoTracking()
            .Where(x => x.IsActive).OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("No active PricingRuleVersion exists.");
        var rule = JsonSerializer.Deserialize<PricingRuleDocument>(
            ruleVersion.DocumentJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("PricingRuleVersion document is invalid.");

        var duration = command.DurationSeconds ?? slot.DurationSeconds;
        var calculationAt = DateTime.UtcNow;
        if (command.LocalCpm is { } localCpm)
            return await GenerateFromLocalCpmAsync(command, localCpm, sourceSystem, idempotencyKey, creator, slot, market,
                pricingModel, ruleVersion, duration, calculationAt, cancellationToken);
        var benchmark = await _db.InventoryRateBenchmarks.AsNoTracking()
            .Include(x => x.ResearchSource)
            .Where(x => x.GeographicMarketId == market.Id
                && x.PricingModelId == pricingModel.Id
                && x.InventorySlotType == slot.SlotType
                && x.EffectiveAt <= calculationAt
                && (!x.SupersededAt.HasValue || x.SupersededAt > calculationAt)
                && (!x.DurationSecondsLow.HasValue || !duration.HasValue || x.DurationSecondsLow <= duration)
                && (!x.DurationSecondsHigh.HasValue || !duration.HasValue || x.DurationSecondsHigh >= duration))
            .OrderByDescending(x => x.EffectiveAt)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                "No inventory benchmark matches market, pricing model, slot type, and duration band.");
        if (!benchmark.RangeLow.HasValue || !benchmark.RangeHigh.HasValue)
            throw new InvalidOperationException("The matching benchmark has no complete range.");

        var audience = await _db.CreatorAudienceSnapshots.AsNoTracking()
            .Include(x => x.ResearchSource)
            .Where(x => x.CreatorId == creator.Id)
            .OrderByDescending(x => x.CapturedAt)
            .FirstOrDefaultAsync(cancellationToken);
        var performance = await _db.CreatorPerformanceSnapshots.AsNoTracking()
            .Include(x => x.ResearchSource)
            .Where(x => x.CreatorId == creator.Id)
            .OrderByDescending(x => x.CapturedAt)
            .FirstOrDefaultAsync(cancellationToken);

        var reachMultiplier = ReachMultiplier(performance?.AverageViews, rule);
        var engagementMultiplier = EngagementMultiplier(performance?.EngagementRate, rule);
        var totalMultiplier = reachMultiplier * engagementMultiplier;
        var low = Money(benchmark.RangeLow.Value * totalMultiplier);
        var high = Money(benchmark.RangeHigh.Value * totalMultiplier);
        var target = Money((low + high) / 2m);
        var confidence = Confidence(benchmark, audience, performance);
        var now = calculationAt;

        var recommendation = new RateRecommendation
        {
            Id = Guid.NewGuid(),
            CreatorId = creator.Id,
            ContentItemId = slot.ContentItemId,
            AdInventorySlotId = slot.Id,
            AdvertiserOpportunityId = command.AdvertiserOpportunityId,
            BlissMatchId = command.BlissMatchId,
            GeographicMarketId = market.Id,
            PricingModelId = pricingModel.Id,
            PricingRuleVersionId = ruleVersion.Id,
            IndustryCategory = Trim(command.IndustryCategory, 128),
            CampaignObjective = Trim(command.CampaignObjective, 256),
            DurationSeconds = duration,
            CurrencyCode = benchmark.CurrencyCode,
            RangeLow = low,
            RangeTarget = target,
            RangeHigh = high,
            EstimatedImpressions = performance?.AverageViews,
            ConfidenceLevel = confidence,
            BenchmarkAsOf = benchmark.EffectiveAt,
            SourceSystem = sourceSystem,
            IdempotencyKey = idempotencyKey,
            CreatedAt = now,
            InputSnapshotJson = JsonSerializer.Serialize(new
            {
                creatorId = creator.Id,
                contentItemId = slot.ContentItemId,
                adInventorySlotId = slot.Id,
                slotType = slot.SlotType,
                durationSeconds = duration,
                geographicMarketId = market.Id,
                marketCode = market.MarketCode,
                pricingModelId = pricingModel.Id,
                pricingModelCode = pricingModel.Code,
                pricingRuleVersionId = ruleVersion.Id,
                inventoryRateBenchmarkId = benchmark.Id,
                creatorAudienceSnapshotId = audience?.Id,
                creatorPerformanceSnapshotId = performance?.Id,
                averageViews = performance?.AverageViews,
                engagementRate = performance?.EngagementRate,
                reachMultiplier,
                engagementMultiplier
            })
        };
        foreach (var factor in new[]
        {
            Factor(recommendation.Id, "BASE_BENCHMARK", "Comparable inventory range",
                benchmark.RangeLow, 1m,
                $"{benchmark.RangeLow:0.##}–{benchmark.RangeHigh:0.##} {benchmark.CurrencyCode}; benchmark {benchmark.Id}.", 1),
            Factor(recommendation.Id, "AVERAGE_VIEWS", "Average verified views",
                performance?.AverageViews, reachMultiplier,
                performance is null ? "No performance snapshot; neutral reach multiplier."
                    : $"{performance.AverageViews?.ToString() ?? "UNKNOWN"} average views from snapshot {performance.Id}.", 2),
            Factor(recommendation.Id, "ENGAGEMENT_RATE", "Engagement rate",
                performance?.EngagementRate, engagementMultiplier,
                performance is null ? "No performance snapshot; neutral engagement multiplier."
                    : $"{performance.EngagementRate?.ToString("0.####") ?? "UNKNOWN"} engagement from snapshot {performance.Id}.", 3),
            Factor(recommendation.Id, "DURATION_BAND", "Inventory duration band",
                duration, 1m,
                $"{duration?.ToString() ?? "UNKNOWN"} seconds matched benchmark band "
                + $"{benchmark.DurationSecondsLow?.ToString() ?? "open"}–{benchmark.DurationSecondsHigh?.ToString() ?? "open"}; no per-minute multiplication.", 4),
            Factor(recommendation.Id, "MARKET", "Geographic market",
                null, 1m, $"{market.MarketCode} market benchmark selected.", 5)
        })
        {
            recommendation.Factors.Add(factor);
        }
        recommendation.Sources.Add(new RateRecommendationSource
        {
            Id = Guid.NewGuid(),
            RateRecommendationId = recommendation.Id,
            ResearchSourceId = benchmark.ResearchSourceId,
            InventoryRateBenchmarkId = benchmark.Id,
            CreatorAudienceSnapshotId = audience?.Id,
            CreatorPerformanceSnapshotId = performance?.Id,
            Role = "MATERIAL_INPUTS"
        });

        _db.RateRecommendations.Add(recommendation);
        await _db.SaveChangesAsync(cancellationToken);
        return new(await RecommendationGraph().SingleAsync(x => x.Id == recommendation.Id, cancellationToken), false);
    }

    // Local CPM path. Unit price = reference CPM(duration) per 1,000 eligible impressions, where the reference CPM comes from
    // the merged LocalReferenceCpm (two VERIFIED, approved, complete, same-scope 30s/60s eligible-impression anchors) and
    // the merged ReferenceDurationCurve. Rounded once, half away from zero, to the currency's minor unit (ISO 4217).
    // Every precondition refuses with a reason instead of substituting a value.
    private async Task<RateRecommendationResult> GenerateFromLocalCpmAsync(
        GenerateRateRecommendationCommand command, LocalCpmReference localCpm, string sourceSystem, string idempotencyKey,
        Creator creator, AdInventorySlot slot, GeographicMarket market, PricingModel pricingModel, PricingRuleVersion ruleVersion,
        int? duration, DateTime calculationAt, CancellationToken cancellationToken)
    {
        if (pricingModel.Code != PricingModelCodes.Cpm)
            throw new InvalidOperationException("LOCAL_CPM_REQUIRES_CPM_PRICING_MODEL");
        if (duration is not int seconds) throw new InvalidOperationException("LOCAL_CPM_DURATION_REQUIRED");
        if (!market.IsActive) throw new InvalidOperationException("LOCAL_CPM_MARKET_INACTIVE");
        var anchorIds = new[] { localCpm.Anchor30ObservationId, localCpm.Anchor60ObservationId };
        var page = await BenchmarkEvidenceReadback.PageAsync(_db, market.Id, localCpm.MediaChannel, null, scanLimit: 2,
            cancellationToken: cancellationToken, observationIds: anchorIds);
        var anchor30 = page.Items.SingleOrDefault(x => x.ObservationId == localCpm.Anchor30ObservationId)
            ?? throw new InvalidOperationException("LOCAL_CPM_ANCHORS_NOT_FOUND");
        var anchor60 = page.Items.SingleOrDefault(x => x.ObservationId == localCpm.Anchor60ObservationId)
            ?? throw new InvalidOperationException("LOCAL_CPM_ANCHORS_NOT_FOUND");
        LocalReferenceCpmResult reference;
        try
        {
            reference = LocalReferenceCpm.Calculate(market.Id, market.CountryCode,
                market.CityName ?? market.MetroName ?? market.CountryCode, market.CurrencyCode,
                localCpm.MediaChannel, localCpm.CalibrationVersion, anchor30, anchor60, seconds);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException
            || ex is InvalidOperationException { Message: "LOCAL_CPM_ANCHOR_NOT_QUALIFIED" or "LOCAL_CPM_DENOMINATOR_WINDOW_MISMATCH" })
        {
            // One refusal code for every unqualified anchor pair, as the staff readback reports it.
            throw new InvalidOperationException("LOCAL_CPM_ANCHORS_NOT_QUALIFIED");
        }

        // No Bliss record measures a creator's ELIGIBLE local impressions for this market and window (performance
        // snapshots hold platform views without that unit or geography, so they are never substituted). The result is
        // therefore an explicitly NONBINDING reference: the duration-adjusted local price per 1,000 eligible impressions,
        // with no placement total and no quote authority. QuoteService refuses it as a quote line.
        var unitPrice = LocalCpmAmount(reference.ReferenceCpm, 1000, reference.CurrencyExponent);
        if (unitPrice <= 0) throw new InvalidOperationException("LOCAL_CPM_AMOUNT_NOT_POSITIVE");

        var recommendation = new RateRecommendation
        {
            Id = Guid.NewGuid(), CreatorId = creator.Id, ContentItemId = slot.ContentItemId, AdInventorySlotId = slot.Id,
            AdvertiserOpportunityId = command.AdvertiserOpportunityId, BlissMatchId = command.BlissMatchId,
            GeographicMarketId = market.Id, PricingModelId = pricingModel.Id, PricingRuleVersionId = ruleVersion.Id,
            IndustryCategory = Trim(command.IndustryCategory, 128), CampaignObjective = Trim(command.CampaignObjective, 256),
            DurationSeconds = seconds, CurrencyCode = reference.Currency,
            // One evidence-derived unit price (per 1,000 eligible impressions), not a range and not a placement amount.
            RangeLow = unitPrice, RangeTarget = unitPrice, RangeHigh = unitPrice,
            EstimatedImpressions = null, ConfidenceLevel = EconomicsConfidenceLevels.Medium,
            BenchmarkAsOf = new[] { anchor30.RetrievedAt, anchor60.RetrievedAt }.Min(),
            SourceSystem = sourceSystem, IdempotencyKey = idempotencyKey, CreatedAt = calculationAt,
            InputSnapshotJson = JsonSerializer.Serialize(new
            {
                method = LocalReferenceCpmMethod, creatorId = creator.Id, adInventorySlotId = slot.Id, durationSeconds = seconds,
                geographicMarketId = market.Id, marketCode = market.MarketCode, pricingModelCode = pricingModel.Code,
                anchor30ObservationId = reference.Anchor30Id, anchor60ObservationId = reference.Anchor60Id,
                mediaChannel = reference.MediaChannel, sourceMarket = reference.SourceMarket,
                calibrationVersion = reference.CalibrationVersion, referenceCpm = reference.ReferenceCpm,
                currency = reference.Currency, currencyExponent = reference.CurrencyExponent,
                amountBasis = "PER_1000_ELIGIBLE_IMPRESSIONS", amount = unitPrice,
                eligibleImpressions = (int?)null, eligibleImpressionsStatus = "NO_QUALIFIED_MEASUREMENT",
                rounding = "HALF_AWAY_FROM_ZERO_TO_MINOR_UNIT_ONCE", quoteAuthority = false
            })
        };
        var curve = new ReferenceDurationCurve(anchor30.Value!.Value, anchor60.Value!.Value);
        foreach (var factor in new[]
        {
            Factor(recommendation.Id, "LOCAL_CPM_ANCHORS", "Local 30s/60s CPM anchors",
                anchor30.Value, 1m,
                $"{anchor30.Value} / {anchor60.Value} {reference.Currency} per 1,000 eligible impressions; observations {reference.Anchor30Id} and {reference.Anchor60Id}; calibration {reference.CalibrationVersion}.", 1),
            Factor(recommendation.Id, "DURATION_CURVE", "Nonlinear duration curve",
                seconds, (decimal)curve.Elasticity,
                $"Reference CPM {reference.ReferenceCpm} at {seconds}s (elasticity {curve.Elasticity:0.######} from the 60s/30s ratio).", 2),
            Factor(recommendation.Id, NonbindingReferenceFactor, "Nonbinding unit reference",
                null, 1m, "Price per 1,000 eligible impressions only. No qualified eligible-impression measurement exists for this creator, market and window, so no placement amount is derived and this cannot be quoted.", 3),
            Factor(recommendation.Id, "MARKET", "Geographic market",
                null, 1m, $"{market.MarketCode} local evidence only; no currency conversion.", 4)
        })
            recommendation.Factors.Add(factor);
        foreach (var researchSourceId in await _db.MarketBenchmarkObservations.AsNoTracking()
                     .Where(x => anchorIds.Contains(x.Id)).Select(x => x.ResearchSourceId).Distinct().ToListAsync(cancellationToken))
            recommendation.Sources.Add(new RateRecommendationSource
            {
                Id = Guid.NewGuid(), RateRecommendationId = recommendation.Id, ResearchSourceId = researchSourceId,
                Role = "LOCAL_CPM_EVIDENCE"
            });

        _db.RateRecommendations.Add(recommendation);
        await _db.SaveChangesAsync(cancellationToken);
        return new(await RecommendationGraph().SingleAsync(x => x.Id == recommendation.Id, cancellationToken), false);
    }

    public const string LocalReferenceCpmMethod = "LOCAL_REFERENCE_CPM_V1";
    public const string NonbindingReferenceFactor = "NONBINDING_REFERENCE";

    /// <summary>True for a recommendation that carries no quote authority (the local CPM unit reference). Such a
    /// recommendation can never become a quote line.</summary>
    public static bool IsNonbindingReference(RateRecommendation r)
    {
        if (string.IsNullOrEmpty(r.InputSnapshotJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(r.InputSnapshotJson);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && (root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() == LocalReferenceCpmMethod
                    || root.TryGetProperty("quoteAuthority", out var q) && q.ValueKind == JsonValueKind.False);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>reference CPM x impressions / 1000, rounded once to the currency's minor unit (half away from zero).</summary>
    public static decimal LocalCpmAmount(decimal referenceCpm, int impressions, int currencyExponent) =>
        decimal.Round(checked(referenceCpm * impressions) / 1000m, currencyExponent, MidpointRounding.AwayFromZero);

    public IQueryable<RateRecommendation> RecommendationGraph() =>
        _db.RateRecommendations
            .Include(x => x.Creator)
            .Include(x => x.AdInventorySlot)
            .Include(x => x.GeographicMarket)
            .Include(x => x.PricingModel)
            .Include(x => x.PricingRuleVersion)
            .Include(x => x.Factors)
            .Include(x => x.Sources).ThenInclude(x => x.ResearchSource)
            .AsSplitQuery();

    private static RateRecommendationFactor Factor(
        Guid recommendationId, string code, string label, decimal? value,
        decimal multiplier, string rationale, int order) =>
        new()
        {
            Id = Guid.NewGuid(),
            RateRecommendationId = recommendationId,
            FactorCode = code,
            Label = label,
            NumericValue = value,
            AdjustmentMultiplier = multiplier,
            Rationale = rationale,
            SortOrder = order
        };

    private static decimal ReachMultiplier(int? views, PricingRuleDocument rule) =>
        views switch
        {
            null => 1m,
            < 10_000 => rule.ReachBelow10kMultiplier,
            < 50_000 => rule.Reach10kTo49kMultiplier,
            < 100_000 => rule.Reach50kTo99kMultiplier,
            _ => rule.Reach100kPlusMultiplier
        };

    private static decimal EngagementMultiplier(decimal? rate, PricingRuleDocument rule) =>
        rate switch
        {
            null => 1m,
            < 0.04m => rule.EngagementBelow4PercentMultiplier,
            < 0.07m => rule.Engagement4To699PercentMultiplier,
            _ => rule.Engagement7PercentPlusMultiplier
        };

    private static string Confidence(
        InventoryRateBenchmark benchmark,
        CreatorAudienceSnapshot? audience,
        CreatorPerformanceSnapshot? performance)
    {
        var sourced = benchmark.ResearchSourceId.HasValue
            && audience?.ResearchSourceId.HasValue == true
            && performance?.ResearchSourceId.HasValue == true;
        var verified = sourced
            && benchmark.VerificationStatus == ObservationVerificationStatuses.Verified
            && audience!.VerificationStatus == ObservationVerificationStatuses.Verified
            && performance!.VerificationStatus == ObservationVerificationStatuses.Verified;
        return verified ? EconomicsConfidenceLevels.High
            : sourced ? EconomicsConfidenceLevels.Medium
            : EconomicsConfidenceLevels.Low;
    }

    private static decimal Money(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string Required(string? value, string field, int max)
    {
        var result = value?.Trim();
        if (string.IsNullOrWhiteSpace(result) || result.Length > max)
            throw new InvalidOperationException($"{field} is required and must be at most {max} characters.");
        return result;
    }

    private static string? Trim(string? value, int max)
    {
        var result = value?.Trim();
        if (string.IsNullOrWhiteSpace(result)) return null;
        if (result.Length > max) throw new InvalidOperationException($"Value must be at most {max} characters.");
        return result;
    }
}
