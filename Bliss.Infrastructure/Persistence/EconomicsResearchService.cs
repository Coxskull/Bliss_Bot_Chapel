using System.Text.Json;
using Bliss.Domain.Economics;
using Bliss.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Infrastructure.Persistence;

public sealed record QueueEconomicsResearchCommand(
    Guid GeographicMarketId,
    string Metric,
    string? IndustryCategory,
    string? Platform,
    string? InventorySlotType,
    string ResearchQuestion,
    string RequestedBy,
    string SourceSystem,
    string IdempotencyKey);

public sealed record StageEconomicsResearchCandidateCommand(
    Guid EconomicsResearchRunId,
    decimal? NumericValue,
    decimal? RangeLow,
    decimal? RangeHigh,
    string? CurrencyCode,
    string SourceName,
    string SourceUrl,
    string SourceType,
    DateOnly? PublicationDate,
    DateTime RetrievedAt,
    string ConfidenceLevel,
    string VerificationStatus,
    string ExtractionModel,
    string RawPayloadJson,
    string SourceSystem,
    string IdempotencyKey);

public sealed record ReviewEconomicsResearchCandidateCommand(
    Guid EconomicsResearchCandidateId,
    string Decision,
    string ReviewerLabel,
    string Rationale,
    string SourceSystem,
    string IdempotencyKey);

public sealed record EconomicsResearchRunResult(
    EconomicsResearchRun Run,
    Guid ActionId,
    bool IsReplay);

/// <summary>
/// Validates staged research and gates promotion into append-only observations.
/// n8n and AI are callers, never durable truth or pricing authority.
/// </summary>
public sealed class EconomicsResearchService
{
    private readonly BlissDbContext _db;
    private readonly EconomicsResearchOptions _options;

    public EconomicsResearchService(BlissDbContext db, EconomicsResearchOptions? options = null)
    {
        _db = db;
        _options = options ?? EconomicsResearchOptions.Default;
    }

    public async Task<EconomicsResearchRunResult> QueueAsync(
        QueueEconomicsResearchCommand command,
        CancellationToken cancellationToken = default)
    {
        var source = Required(command.SourceSystem, nameof(command.SourceSystem), 64)
            .ToUpperInvariant();
        var key = Required(command.IdempotencyKey, nameof(command.IdempotencyKey), 128);
        var replay = await _db.EconomicsResearchRuns.AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.SourceSystem == source && x.IdempotencyKey == key,
                cancellationToken);
        if (replay is not null)
        {
            // An idempotency key names one request: a different request under the same key is refused, never answered
            // with the earlier result.
            var conflicts = new List<string>();
            if (replay.GeographicMarketId != command.GeographicMarketId) conflicts.Add("geographicMarketId");
            if (replay.Metric != command.Metric?.Trim().ToUpperInvariant()) conflicts.Add("metric");
            if (replay.IndustryCategory != Normalize(command.IndustryCategory)) conflicts.Add("industryCategory");
            if (replay.Platform != Normalize(command.Platform)) conflicts.Add("platform");
            if (replay.InventorySlotType != Normalize(command.InventorySlotType)) conflicts.Add("inventorySlotType");
            if (replay.ResearchQuestion != command.ResearchQuestion?.Trim()) conflicts.Add("researchQuestion");
            if (replay.RequestedBy != command.RequestedBy?.Trim()) conflicts.Add("requestedBy");
            EconomicsIdempotencyConflictException.ThrowIfAny(conflicts);
            return new(await LoadRunAsync(replay.Id, cancellationToken), replay.Id, true);
        }
        if (!await _db.GeographicMarkets.AsNoTracking()
            .AnyAsync(x => x.Id == command.GeographicMarketId, cancellationToken))
        {
            throw new InvalidOperationException(
                "GeographicMarketId does not reference a market.");
        }

        var now = DateTime.UtcNow;
        var run = new EconomicsResearchRun
        {
            Id = Guid.NewGuid(),
            GeographicMarketId = command.GeographicMarketId,
            Metric = Required(command.Metric, nameof(command.Metric), 64).ToUpperInvariant(),
            IndustryCategory = Optional(command.IndustryCategory, 128),
            Platform = Optional(command.Platform, 64),
            InventorySlotType = Optional(command.InventorySlotType, 64),
            ResearchQuestion = Required(
                command.ResearchQuestion, nameof(command.ResearchQuestion), 2000),
            RequestedBy = Required(command.RequestedBy, nameof(command.RequestedBy), 128),
            Status = EconomicsResearchRunStatuses.Queued,
            SourceSystem = source,
            IdempotencyKey = key,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.EconomicsResearchRuns.Add(run);
        await _db.SaveChangesAsync(cancellationToken);
        return new(await LoadRunAsync(run.Id, cancellationToken), run.Id, false);
    }

    public async Task<EconomicsResearchRunResult> StageCandidateAsync(
        StageEconomicsResearchCandidateCommand command,
        CancellationToken cancellationToken = default)
    {
        var source = Required(command.SourceSystem, nameof(command.SourceSystem), 64)
            .ToUpperInvariant();
        var key = Required(command.IdempotencyKey, nameof(command.IdempotencyKey), 128);
        var replay = await _db.EconomicsResearchCandidates.AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.SourceSystem == source && x.IdempotencyKey == key,
                cancellationToken);
        if (replay is not null)
        {
            var conflicts = new List<string>();
            if (replay.EconomicsResearchRunId != command.EconomicsResearchRunId) conflicts.Add("economicsResearchRunId");
            if (replay.NumericValue != command.NumericValue) conflicts.Add("numericValue");
            if (replay.RangeLow != command.RangeLow) conflicts.Add("rangeLow");
            if (replay.RangeHigh != command.RangeHigh) conflicts.Add("rangeHigh");
            if (replay.CurrencyCode != Normalize(command.CurrencyCode)?.ToUpperInvariant()) conflicts.Add("currencyCode");
            if (replay.SourceName != command.SourceName?.Trim()) conflicts.Add("sourceName");
            if (!Uri.TryCreate(command.SourceUrl?.Trim(), UriKind.Absolute, out var replayUri) || replayUri.AbsoluteUri != replay.SourceUrl)
                conflicts.Add("sourceUrl");
            if (replay.SourceType != command.SourceType?.Trim().ToUpperInvariant()) conflicts.Add("sourceType");
            if (replay.PublicationDate != command.PublicationDate) conflicts.Add("publicationDate");
            // PostgreSQL keeps microseconds; compare at that precision.
            if (replay.RetrievedAt.Ticks / 10 != command.RetrievedAt.ToUniversalTime().Ticks / 10) conflicts.Add("retrievedAt");
            if (replay.ConfidenceLevel != command.ConfidenceLevel?.Trim().ToUpperInvariant()) conflicts.Add("confidenceLevel");
            if (replay.VerificationStatus != command.VerificationStatus?.Trim().ToUpperInvariant()) conflicts.Add("verificationStatus");
            if (replay.ExtractionModel != command.ExtractionModel?.Trim()) conflicts.Add("extractionModel");
            if (!JsonCanonical.SemanticallyEqual(replay.RawPayloadJson, command.RawPayloadJson)) conflicts.Add("rawPayloadJson");
            EconomicsIdempotencyConflictException.ThrowIfAny(conflicts);
            return new(
                await LoadRunAsync(replay.EconomicsResearchRunId, cancellationToken),
                replay.Id,
                true);
        }

        var run = await _db.EconomicsResearchRuns.Include(x => x.GeographicMarket)
            .SingleOrDefaultAsync(
                x => x.Id == command.EconomicsResearchRunId,
                cancellationToken)
            ?? throw new InvalidOperationException(
                "EconomicsResearchRunId does not reference a research run.");
        if (run.Status is not EconomicsResearchRunStatuses.Queued
            and not EconomicsResearchRunStatuses.AwaitingReview)
        {
            throw new InvalidOperationException(
                "Only QUEUED or AWAITING_REVIEW runs can accept candidates.");
        }

        ValidateValueShape(command.NumericValue, command.RangeLow, command.RangeHigh);
        var url = ValidateHttpsUrl(command.SourceUrl);
        var confidence = Required(
            command.ConfidenceLevel, nameof(command.ConfidenceLevel), 32).ToUpperInvariant();
        if (confidence is not EconomicsConfidenceLevels.Low
            and not EconomicsConfidenceLevels.Medium
            and not EconomicsConfidenceLevels.Unknown)
        {
            throw new InvalidOperationException(
                "AI research candidate confidence must be LOW, MEDIUM, or UNKNOWN.");
        }
        var verification = Required(
            command.VerificationStatus, nameof(command.VerificationStatus), 32)
            .ToUpperInvariant();
        if (verification is not ObservationVerificationStatuses.Estimated
            and not ObservationVerificationStatuses.Inferred
            and not ObservationVerificationStatuses.Unknown)
        {
            throw new InvalidOperationException(
                "AI research candidates cannot be VERIFIED.");
        }
        ValidateDates(command.PublicationDate, command.RetrievedAt);
        var rawPayload = ValidateJson(command.RawPayloadJson);
        // AGM-015 section 05: a canonical Supplier Research document is validated strictly and must agree with this row.
        if (BenchmarkEvidenceProfile.Declares(rawPayload))
        {
            var (_, facts, errors) = BenchmarkEvidenceProfile.Parse(rawPayload);
            if (facts is null)
                throw new InvalidOperationException("Supplier Research benchmark document refused: " + string.Join(", ", errors));
            var mismatches = new List<string>();
            if (!Uri.TryCreate(facts.SourceUrl, UriKind.Absolute, out var documentUri) || documentUri.AbsoluteUri != url) mismatches.Add("sourceUrl");
            if (!string.Equals(facts.Publisher, command.SourceName?.Trim(), StringComparison.Ordinal)) mismatches.Add("publisher");
            if (!string.Equals(facts.Currency, Optional(command.CurrencyCode, 8)?.ToUpperInvariant(), StringComparison.Ordinal)) mismatches.Add("currency");
            if (facts.Value != command.NumericValue) mismatches.Add("value");
            if (facts.RangeLow != command.RangeLow) mismatches.Add("rangeLow");
            if (facts.RangeHigh != command.RangeHigh) mismatches.Add("rangeHigh");
            var profile = BenchmarkEvidenceProfile.Parse(rawPayload).Profile!;
            // Scope binding: the document answers this run's question in this run's market, and was captured by retrieval.
            if (profile.Metric != run.Metric) mismatches.Add("metric");
            if (profile.CountryCode is not null && profile.CountryCode != run.GeographicMarket?.CountryCode) mismatches.Add("countryCode");
            if (profile.ObservedDate > DateOnly.FromDateTime(command.RetrievedAt.ToUniversalTime())) mismatches.Add("observedDate");
            if (mismatches.Count > 0)
                throw new InvalidOperationException("Supplier Research benchmark document disagrees with the candidate: " + string.Join(", ", mismatches));
        }

        var now = DateTime.UtcNow;
        var candidate = new EconomicsResearchCandidate
        {
            Id = Guid.NewGuid(),
            EconomicsResearchRunId = run.Id,
            GeographicMarketId = run.GeographicMarketId,
            IndustryCategory = run.IndustryCategory,
            Platform = run.Platform,
            InventorySlotType = run.InventorySlotType,
            Metric = run.Metric,
            NumericValue = command.NumericValue,
            RangeLow = command.RangeLow,
            RangeHigh = command.RangeHigh,
            CurrencyCode = Optional(command.CurrencyCode, 8)?.ToUpperInvariant(),
            SourceName = Required(command.SourceName, nameof(command.SourceName), 256),
            SourceUrl = url,
            SourceType = Required(command.SourceType, nameof(command.SourceType), 64)
                .ToUpperInvariant(),
            PublicationDate = command.PublicationDate,
            RetrievedAt = command.RetrievedAt.ToUniversalTime(),
            ConfidenceLevel = confidence,
            VerificationStatus = verification,
            ExtractionModel = Required(
                command.ExtractionModel, nameof(command.ExtractionModel), 128),
            RawPayloadJson = rawPayload,
            Status = EconomicsResearchCandidateStatuses.Staged,
            SourceSystem = source,
            IdempotencyKey = key,
            CreatedAt = now,
            UpdatedAt = now
        };
        run.Status = EconomicsResearchRunStatuses.AwaitingReview;
        run.UpdatedAt = now;
        _db.EconomicsResearchCandidates.Add(candidate);
        await _db.SaveChangesAsync(cancellationToken);
        return new(await LoadRunAsync(run.Id, cancellationToken), candidate.Id, false);
    }

    private bool IsPostgres => _db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL";

    // The research source is keyed by URL without a unique index (existing schema), so two first promotions of one URL
    // could otherwise create duplicate sources and split their approval. On PostgreSQL each review runs in a transaction
    // holding an advisory lock per source URL; reviews of different sources stay concurrent.
    public async Task<EconomicsResearchRunResult> ReviewCandidateAsync(
        ReviewEconomicsResearchCandidateCommand command,
        CancellationToken cancellationToken = default)
    {
        if (!IsPostgres || _db.Database.CurrentTransaction is not null)
            return await ReviewCoreAsync(command, cancellationToken);
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var result = await ReviewCoreAsync(command, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    // The canonical source for a URL: the earliest, so pre-existing duplicates resolve deterministically.
    private Task<ResearchSource?> CanonicalSourceAsync(string url, CancellationToken cancellationToken) =>
        _db.ResearchSources.Where(x => x.SourceUrl == url).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<EconomicsResearchRunResult> ReviewCoreAsync(
        ReviewEconomicsResearchCandidateCommand command,
        CancellationToken cancellationToken)
    {
        // Reviews in one research run are serialized (ACCEPT and REJECT update the candidate and run rows in different
        // orders, which deadlocked under concurrency). Lock order is always run, then source URL. Taken before the replay
        // check so a concurrent same-key retry sees the committed decision and replays.
        if (IsPostgres)
        {
            var runId = await _db.EconomicsResearchCandidates.AsNoTracking()
                .Where(x => x.Id == command.EconomicsResearchCandidateId)
                .Select(x => (Guid?)x.EconomicsResearchRunId).SingleOrDefaultAsync(cancellationToken);
            if (runId is not null)
                await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))",
                    ["bliss:research-run:" + runId], cancellationToken);
        }
        var source = Required(command.SourceSystem, nameof(command.SourceSystem), 64)
            .ToUpperInvariant();
        var key = Required(command.IdempotencyKey, nameof(command.IdempotencyKey), 128);
        var replay = await _db.EconomicsResearchReviewDecisions.AsNoTracking()
            .Include(x => x.EconomicsResearchCandidate)
            .SingleOrDefaultAsync(
                x => x.SourceSystem == source && x.IdempotencyKey == key,
                cancellationToken);
        if (replay is not null)
        {
            var conflicts = new List<string>();
            if (replay.EconomicsResearchCandidateId != command.EconomicsResearchCandidateId) conflicts.Add("economicsResearchCandidateId");
            if (replay.Decision != command.Decision?.Trim().ToUpperInvariant()) conflicts.Add("decision");
            if (replay.ReviewerLabel != command.ReviewerLabel?.Trim()) conflicts.Add("reviewerLabel");
            if (replay.Rationale != command.Rationale?.Trim()) conflicts.Add("rationale");
            EconomicsIdempotencyConflictException.ThrowIfAny(conflicts);
            return new(
                await LoadRunAsync(
                    replay.EconomicsResearchCandidate.EconomicsResearchRunId,
                    cancellationToken),
                replay.Id,
                true);
        }

        var candidate = await _db.EconomicsResearchCandidates
            .Include(x => x.EconomicsResearchRun)
            .SingleOrDefaultAsync(
                x => x.Id == command.EconomicsResearchCandidateId,
                cancellationToken)
            ?? throw new InvalidOperationException(
                "EconomicsResearchCandidateId does not reference a candidate.");
        if (candidate.Status != EconomicsResearchCandidateStatuses.Staged)
        {
            throw new InvalidOperationException("Only STAGED candidates can be reviewed.");
        }
        var decisionCode = Required(command.Decision, nameof(command.Decision), 32)
            .ToUpperInvariant();
        if (decisionCode is not EconomicsResearchReviewDecisions.Accept
            and not EconomicsResearchReviewDecisions.AcceptVerified
            and not EconomicsResearchReviewDecisions.VerifyAndApproveSource
            and not EconomicsResearchReviewDecisions.Reject)
        {
            throw new InvalidOperationException("Decision must be ACCEPT, ACCEPT_VERIFIED, VERIFY_AND_APPROVE_SOURCE or REJECT.");
        }
        // AGM-015 section 05: the only paths to a VERIFIED benchmark. Both need a canonical Supplier Research document whose
        // evidence is complete for this run's market, and a reviewer independent of whoever requested the research.
        // Source approval is never implied by complete metadata: ACCEPT_VERIFIED requires an already approved source, and
        // VERIFY_AND_APPROVE_SOURCE is the reviewer's explicit, audited decision to approve it in the same review.
        if (IsPostgres && decisionCode is not EconomicsResearchReviewDecisions.Reject)
            await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))",
                ["bliss:research-source:" + candidate.SourceUrl], cancellationToken);
        var approveSource = decisionCode == EconomicsResearchReviewDecisions.VerifyAndApproveSource;
        var verify = approveSource || decisionCode == EconomicsResearchReviewDecisions.AcceptVerified;
        // Trust boundary: Bliss checks the excerpt digest, price-in-evidence and scope, but cannot authenticate the capture
        // itself (the capture reference is supplied by the caller). Until a capture attestation Bliss can verify exists,
        // VERIFIED promotion stays off unless explicitly enabled; staging, ESTIMATED acceptance and readback are unaffected.
        if (verify && !_options.VerifiedPromotionEnabled)
            throw new InvalidOperationException("VERIFIED_PROMOTION_DISABLED: capture authenticity cannot yet be verified by Bliss; "
                + "use ACCEPT (ESTIMATED) or REJECT.");
        if (verify)
        {
            var reviewer = Required(command.ReviewerLabel, nameof(command.ReviewerLabel), 128);
            if (string.Equals(reviewer.Trim(), candidate.EconomicsResearchRun.RequestedBy.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("REVIEWER_NOT_INDEPENDENT: the reviewer must differ from the research requester.");
            if (!BenchmarkEvidenceProfile.Declares(candidate.RawPayloadJson))
                throw new InvalidOperationException("EVIDENCE_PROFILE_INCOMPLETE: no canonical Supplier Research document.");
            var (profile, _, errors) = BenchmarkEvidenceProfile.Parse(candidate.RawPayloadJson);
            var marketCountry = await _db.GeographicMarkets.AsNoTracking()
                .Where(x => x.Id == candidate.GeographicMarketId).Select(x => x.CountryCode).SingleOrDefaultAsync(cancellationToken);
            var missing = profile is null ? errors
                : profile.MissingForVerified(marketCountry, candidate.NumericValue, candidate.RangeLow, candidate.RangeHigh);
            if (missing.Count > 0)
                throw new InvalidOperationException("EVIDENCE_PROFILE_INCOMPLETE: " + string.Join(", ", missing));
            if (!approveSource && (await CanonicalSourceAsync(candidate.SourceUrl, cancellationToken))?.IsApproved != true)
                throw new InvalidOperationException("SOURCE_NOT_APPROVED: use VERIFY_AND_APPROVE_SOURCE to approve it explicitly.");
        }

        MarketBenchmarkObservation? observation = null;
        if (decisionCode is EconomicsResearchReviewDecisions.Accept or EconomicsResearchReviewDecisions.AcceptVerified
            or EconomicsResearchReviewDecisions.VerifyAndApproveSource)
        {
            var researchSource = await CanonicalSourceAsync(candidate.SourceUrl, cancellationToken);
            if (researchSource is null)
            {
                researchSource = new ResearchSource
                {
                    Id = Guid.NewGuid(),
                    Name = candidate.SourceName,
                    SourceUrl = candidate.SourceUrl,
                    SourceType = candidate.SourceType,
                    IsApproved = false,
                    CreatedAt = DateTime.UtcNow
                };
                _db.ResearchSources.Add(researchSource);
            }
            observation = new MarketBenchmarkObservation
            {
                Id = Guid.NewGuid(),
                ResearchSourceId = researchSource.Id,
                GeographicMarketId = candidate.GeographicMarketId,
                IndustryCategory = candidate.IndustryCategory,
                Platform = candidate.Platform,
                InventorySlotType = candidate.InventorySlotType,
                Metric = candidate.Metric,
                NumericValue = candidate.NumericValue,
                RangeLow = candidate.RangeLow,
                RangeHigh = candidate.RangeHigh,
                CurrencyCode = candidate.CurrencyCode,
                PublicationDate = candidate.PublicationDate,
                RetrievedAt = candidate.RetrievedAt,
                ConfidenceLevel = candidate.ConfidenceLevel,
                VerificationStatus = verify ? ObservationVerificationStatuses.Verified : candidate.VerificationStatus,
                Notes = Truncate(
                    $"Promoted from research run {candidate.EconomicsResearchRunId}; "
                    + $"candidate {candidate.Id}; extraction model {candidate.ExtractionModel}; "
                    + (verify ? "verified by an independent reviewer with a complete Supplier Research evidence profile; " : "")
                    + (approveSource ? "the reviewer explicitly approved the research source; " : "")
                    + $"human rationale: {Required(command.Rationale, nameof(command.Rationale), 2000)}",
                    4000),
                CreatedAt = DateTime.UtcNow
            };
            if (approveSource) researchSource.IsApproved = true;   // explicit, audited by this review decision
            _db.MarketBenchmarkObservations.Add(observation);
            candidate.Status = EconomicsResearchCandidateStatuses.Promoted;
            candidate.PromotedObservationId = observation.Id;
        }
        else
        {
            candidate.Status = EconomicsResearchCandidateStatuses.Rejected;
        }

        var now = DateTime.UtcNow;
        candidate.UpdatedAt = now;
        var decision = new EconomicsResearchReviewDecision
        {
            Id = Guid.NewGuid(),
            EconomicsResearchCandidateId = candidate.Id,
            MarketBenchmarkObservationId = observation?.Id,
            Decision = decisionCode,
            ReviewerLabel = Required(
                command.ReviewerLabel, nameof(command.ReviewerLabel), 128),
            Rationale = Required(command.Rationale, nameof(command.Rationale), 2000),
            SourceSystem = source,
            IdempotencyKey = key,
            CreatedAt = now
        };
        var hasOtherStaged = await _db.EconomicsResearchCandidates.AsNoTracking()
            .AnyAsync(
                x => x.EconomicsResearchRunId == candidate.EconomicsResearchRunId
                    && x.Id != candidate.Id
                    && x.Status == EconomicsResearchCandidateStatuses.Staged,
                cancellationToken);
        candidate.EconomicsResearchRun.Status = hasOtherStaged
            ? EconomicsResearchRunStatuses.AwaitingReview
            : EconomicsResearchRunStatuses.Completed;
        candidate.EconomicsResearchRun.UpdatedAt = now;
        _db.EconomicsResearchReviewDecisions.Add(decision);
        await _db.SaveChangesAsync(cancellationToken);
        return new(
            await LoadRunAsync(candidate.EconomicsResearchRunId, cancellationToken),
            decision.Id,
            false);
    }

    public IQueryable<EconomicsResearchRun> ResearchGraph() =>
        _db.EconomicsResearchRuns
            .Include(x => x.GeographicMarket)
            .Include(x => x.Candidates).ThenInclude(x => x.ReviewDecisions)
            .Include(x => x.Candidates).ThenInclude(x => x.PromotedObservation)
            .AsSplitQuery();

    private async Task<EconomicsResearchRun> LoadRunAsync(
        Guid id,
        CancellationToken cancellationToken) =>
        await ResearchGraph().SingleAsync(x => x.Id == id, cancellationToken);

    private static void ValidateValueShape(
        decimal? numeric,
        decimal? low,
        decimal? high)
    {
        var hasNumeric = numeric.HasValue;
        var hasAnyRange = low.HasValue || high.HasValue;
        if (hasNumeric == hasAnyRange)
        {
            throw new InvalidOperationException(
                "Provide either NumericValue or a complete range, but not both.");
        }
        if (hasAnyRange && (!low.HasValue || !high.HasValue || low > high))
        {
            throw new InvalidOperationException(
                "RangeLow and RangeHigh are both required and low cannot exceed high.");
        }
    }

    private static string ValidateHttpsUrl(string value)
    {
        var result = Required(value, nameof(value), 2048);
        if (!Uri.TryCreate(result, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new InvalidOperationException(
                "SourceUrl must be an absolute HTTPS URL.");
        }
        return uri.AbsoluteUri;
    }

    private static void ValidateDates(DateOnly? publicationDate, DateTime retrievedAt)
    {
        if (retrievedAt == default || retrievedAt.ToUniversalTime() > DateTime.UtcNow.AddMinutes(5))
        {
            throw new InvalidOperationException(
                "RetrievedAt is required and cannot be in the future.");
        }
        if (publicationDate.HasValue
            && publicationDate > DateOnly.FromDateTime(retrievedAt.ToUniversalTime()))
        {
            throw new InvalidOperationException(
                "PublicationDate cannot be later than RetrievedAt.");
        }
    }

    private static string ValidateJson(string value)
    {
        var result = Required(value, nameof(value), 65_536);
        try
        {
            using var _ = JsonDocument.Parse(result);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("RawPayloadJson must be valid JSON.");
        }
        return result;
    }

    private static string Required(string? value, string name, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException($"{name} is required.");
        }
        if (trimmed.Length > maxLength)
        {
            throw new InvalidOperationException($"{name} cannot exceed {maxLength} characters.");
        }
        return trimmed;
    }

    private static string? Normalize(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static string? Optional(string? value, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return null;
        if (trimmed.Length > maxLength)
        {
            throw new InvalidOperationException(
                $"Value cannot exceed {maxLength} characters.");
        }
        return trimmed;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}

/// <summary>A different request under an idempotency key already used (HTTP 409); the earlier result is not returned.</summary>
public sealed class EconomicsIdempotencyConflictException(string message) : InvalidOperationException(message)
{
    public static void ThrowIfAny(IReadOnlyCollection<string> fields)
    {
        if (fields.Count > 0)
            throw new EconomicsIdempotencyConflictException("IDEMPOTENCY_CONFLICT: the key was already used for a different request ("
                + string.Join(", ", fields) + ").");
    }
}

/// <summary>JSON equality independent of formatting and object key order (jsonb storage normalizes both).</summary>
public static class JsonCanonical
{
    public static bool SemanticallyEqual(string? a, string? b)
    {
        if (a is null || b is null) return a is null && b is null;
        try
        {
            using var x = System.Text.Json.JsonDocument.Parse(a);
            using var y = System.Text.Json.JsonDocument.Parse(b);
            return Equal(x.RootElement, y.RootElement);
        }
        catch (System.Text.Json.JsonException) { return string.Equals(a, b, StringComparison.Ordinal); }
    }

    private static bool Equal(System.Text.Json.JsonElement a, System.Text.Json.JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        switch (a.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                var pa = a.EnumerateObject().ToList();
                var pb = b.EnumerateObject().ToList();
                if (pa.Count != pb.Count || pa.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != pa.Count) return false;
                return pa.All(p => b.TryGetProperty(p.Name, out var other) && Equal(p.Value, other));
            case System.Text.Json.JsonValueKind.Array:
                var ea = a.EnumerateArray().ToList();
                var eb = b.EnumerateArray().ToList();
                return ea.Count == eb.Count && ea.Zip(eb).All(t => Equal(t.First, t.Second));
            case System.Text.Json.JsonValueKind.Number:
                return a.TryGetDecimal(out var da) && b.TryGetDecimal(out var db) ? da == db : a.GetRawText() == b.GetRawText();
            case System.Text.Json.JsonValueKind.String:
                return a.GetString() == b.GetString();
            default:
                return true;
        }
    }
}

/// <summary>Economics research switches. VERIFIED promotion is off by default (Runtime:EconomicsResearch:VerifiedPromotionEnabled
/// = YES enables it) until Bliss can verify capture authenticity rather than trust a caller-supplied capture reference.</summary>
public sealed record EconomicsResearchOptions(bool VerifiedPromotionEnabled)
{
    public static EconomicsResearchOptions Default { get; } = new(false);
}
