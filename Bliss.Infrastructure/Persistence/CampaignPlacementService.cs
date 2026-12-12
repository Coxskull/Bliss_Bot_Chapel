using System.Text.Json;
using Bliss.Domain.Common;
using Bliss.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bliss.Infrastructure.Persistence;

public sealed record CampaignPlacementCommand(
    string SourceSystem,
    string IdempotencyKey,
    string OperatorLabel,
    Guid BlissMatchId,
    Guid CampaignId,
    Guid ContentItemId,
    Guid AdInventorySlotId);

public sealed record CampaignPlacementResult(
    Guid RunId,
    Guid CampaignPlacementId,
    Guid BlissMatchId,
    Guid CampaignId,
    Guid ContentItemId,
    Guid AdInventorySlotId,
    string SourceSystem,
    string IdempotencyKey,
    string OperatorLabel,
    string Status,
    string Outcome,
    DateTime CompletedAt,
    bool IsReplay);

/// <summary>A slot cannot take this planning intent: unavailable, planned for another campaign, or held for another
/// advertiser's offer. Nothing is written; the API answers 409.</summary>
public sealed class InventorySlotUnavailableException(string message) : InvalidOperationException(message);

public sealed class PlacementIdempotencyConflictException(string message) : InvalidOperationException(message);

/// <summary>AGM-015 T04: the commercial hold ledger lives in the API layer; it answers whether a slot may be planned for
/// this advertiser now (null) or why not. Absent (unit tests of this service alone) means no ledger check.</summary>
public interface IPlacementInventoryGuard
{
    Task<string?> RefusalAsync(Guid slotId, Guid advertiserId, Guid matchId, DateTime now, CancellationToken cancellationToken);
}

/// <summary>
/// Records explicit campaign planning intent. It does not schedule, deliver, measure, or settle media, and does not
/// mutate the slot. AGM-015 T04: one slot is never planned for two campaigns, never planned while its own flag is off,
/// and never planned while the hold ledger holds it for another advertiser (checks and insert in one serializable unit).
/// </summary>
public sealed class CampaignPlacementService
{
    private readonly BlissDbContext _db;
    private readonly IPlacementInventoryGuard? _guard;

    public CampaignPlacementService(BlissDbContext db, IPlacementInventoryGuard? guard = null)
    {
        _db = db;
        _guard = guard;
    }

    /// <summary>True when the hold-ledger guard is wired (every production instance; pinned by a DI test).</summary>
    public bool InventoryGuarded => _guard is not null;

    public async Task<CampaignPlacementResult> BindAsync(
        CampaignPlacementCommand command,
        CancellationToken cancellationToken = default)
    {
        // The availability reads and the insert share one serializable transaction: two concurrent plans for one slot
        // cannot both commit (the loser fails with a serialization error and nothing of it is written).
        await using var transaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken) : null;
        var prepared = await PrepareAsync(command, cancellationToken);
        if (prepared.IsReplay)
        {
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return prepared;
        }
        await _db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return prepared;
    }

    /// <summary>Validates and stages intent so a caller can atomically commit related lineage and audit.</summary>
    public async Task<CampaignPlacementResult> PrepareAsync(
        CampaignPlacementCommand command,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(command);
        if (_db.Database.IsRelational()
            && _db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.Serializable)
        {
            throw new InvalidOperationException("Campaign placement requires a SERIALIZABLE transaction.");
        }
        var replay = await _db.CampaignPlacementRuns
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.SourceSystem == normalized.SourceSystem
                    && x.IdempotencyKey == normalized.IdempotencyKey,
                cancellationToken);
        if (replay is not null)
        {
            if (replay.BlissMatchId != normalized.BlissMatchId
                || replay.CampaignId != normalized.CampaignId
                || replay.ContentItemId != normalized.ContentItemId
                || replay.AdInventorySlotId != normalized.AdInventorySlotId)
            {
                throw new PlacementIdempotencyConflictException("This idempotency key already identifies a different campaign placement.");
            }
            return ToResult(replay, true);
        }

        var match = await _db.BlissMatches
            .AsNoTracking()
            .Include(x => x.AdvertiserOpportunity)
            .SingleOrDefaultAsync(x => x.Id == normalized.BlissMatchId, cancellationToken);
        if (match is null)
        {
            throw new InvalidOperationException("BlissMatchId does not reference an existing match.");
        }
        if (!string.Equals(match.Status, EntityStatuses.Approved, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Only APPROVED matches can be bound to campaign inventory.");
        }
        if (!string.Equals(match.AdvertiserOpportunity.Status, EntityStatuses.Active, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The match opportunity must remain ACTIVE.");
        }

        var creatorAuthority = await _db.Creators
            .AsNoTracking()
            .Where(x => x.Id == match.CreatorId)
            .Select(x => x.AuthorityStatus)
            .SingleAsync(cancellationToken);
        var opportunityAuthority = match.AdvertiserOpportunity.AuthorityStatus;
        var isVerifiedLineage = creatorAuthority == RecordAuthorityStatuses.Verified
            && opportunityAuthority == RecordAuthorityStatuses.Verified;
        var isSyntheticLineage = creatorAuthority == RecordAuthorityStatuses.SyntheticFixture
            && opportunityAuthority == RecordAuthorityStatuses.SyntheticFixture;
        if (!isVerifiedLineage && !isSyntheticLineage)
        {
            throw new InvalidOperationException(
                "Campaign placement requires either independently VERIFIED creator and advertiser authority "
                + "or an entirely SYNTHETIC_FIXTURE lineage. Mixed and unverified lineage is refused.");
        }

        var campaign = await _db.Campaigns
            .SingleOrDefaultAsync(x => x.Id == normalized.CampaignId, cancellationToken);
        if (campaign is null)
        {
            throw new InvalidOperationException("CampaignId does not reference an existing campaign.");
        }
        if (!string.Equals(campaign.Status, EntityStatuses.Draft, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("CampaignId must reference a DRAFT campaign.");
        }
        if (!string.Equals(campaign.AuthorityStatus, creatorAuthority, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Campaign authority must match the creator and advertiser lineage.");
        }
        if (campaign.AdvertiserOpportunityId is { } campaignOpportunityId
            && campaignOpportunityId != match.AdvertiserOpportunityId)
        {
            throw new InvalidOperationException("Campaign opportunity does not match the approved match opportunity.");
        }

        var content = await _db.ContentItems
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == normalized.ContentItemId, cancellationToken);
        if (content is null)
        {
            throw new InvalidOperationException("ContentItemId does not reference existing content.");
        }
        if (content.CreatorId != match.CreatorId)
        {
            throw new InvalidOperationException("ContentItemId must belong to the approved match creator.");
        }

        var slot = await _db.AdInventorySlots
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == normalized.AdInventorySlotId, cancellationToken);
        if (slot is null)
        {
            throw new InvalidOperationException("AdInventorySlotId does not reference an existing slot.");
        }
        if (slot.ContentItemId != content.Id)
        {
            throw new InvalidOperationException("AdInventorySlotId must belong to the supplied content item.");
        }
        if (!slot.IsAvailable)
        {
            throw new InventorySlotUnavailableException("This inventory slot is not available.");
        }
        // Several intents for the same campaign stay allowed (Phase 7); another campaign's plan is a double booking. Historical
        // duplicates (two campaigns already planned on one slot) are never deleted or reassigned: every further plan is refused.
        if (await _db.CampaignPlacements.AnyAsync(x => x.AdInventorySlotId == slot.Id && x.Status == EntityStatuses.Planned
                && x.CampaignId != campaign.Id, cancellationToken))
        {
            throw new InventorySlotUnavailableException("This inventory slot is already planned for another campaign.");
        }
        if (_guard is not null)
        {
            var advertiserId = await _db.AdvertiserPrograms.AsNoTracking()
                .Where(x => x.Id == match.AdvertiserOpportunity.AdvertiserProgramId).Select(x => x.AdvertiserId).SingleAsync(cancellationToken);
            if (await _guard.RefusalAsync(slot.Id, advertiserId, match.Id, DateTime.UtcNow, cancellationToken) is { } refusal)
            {
                throw new InventorySlotUnavailableException(refusal);
            }
        }

        var startedAt = DateTime.UtcNow;
        campaign.AdvertiserOpportunityId ??= match.AdvertiserOpportunityId;
        var placement = new CampaignPlacement
        {
            Id = Guid.NewGuid(),
            CampaignId = campaign.Id,
            ContentItemId = content.Id,
            AdInventorySlotId = slot.Id,
            BlissMatchId = match.Id,
            Status = EntityStatuses.Planned
        };
        var run = new CampaignPlacementRun
        {
            Id = Guid.NewGuid(),
            CampaignPlacementId = placement.Id,
            BlissMatchId = match.Id,
            CampaignId = campaign.Id,
            CreatorId = match.CreatorId,
            AdvertiserOpportunityId = match.AdvertiserOpportunityId,
            ContentItemId = content.Id,
            AdInventorySlotId = slot.Id,
            SourceSystem = normalized.SourceSystem,
            IdempotencyKey = normalized.IdempotencyKey,
            OperatorLabel = normalized.OperatorLabel,
            Status = EntityStatuses.Completed,
            Outcome = EntityStatuses.Planned,
            StartedAt = startedAt,
            CompletedAt = DateTime.UtcNow,
            InputSnapshot = JsonSerializer.Serialize(new
            {
                normalized.SourceSystem, normalized.IdempotencyKey, normalized.OperatorLabel,
                normalized.BlissMatchId, normalized.CampaignId, normalized.ContentItemId, normalized.AdInventorySlotId,
                creatorAuthorityStatus = creatorAuthority,
                advertiserAuthorityStatus = opportunityAuthority,
                campaignAuthorityStatus = campaign.AuthorityStatus,
                lineageReadiness = isSyntheticLineage ? "SYNTHETIC_ONLY" : "VERIFIED_READY",
                delivery = "NOT_SENT"
            }, SnapshotOptions)
        };
        _db.CampaignPlacements.Add(placement);
        _db.CampaignPlacementRuns.Add(run);
        return ToResult(run, false);
    }

    private static CampaignPlacementCommand Normalize(CampaignPlacementCommand command)
    {
        var source = Required(command.SourceSystem, nameof(command.SourceSystem), 64).ToUpperInvariant();
        var key = Required(command.IdempotencyKey, nameof(command.IdempotencyKey), 128);
        var operatorLabel = Required(command.OperatorLabel, nameof(command.OperatorLabel), 128);
        if (command.BlissMatchId == Guid.Empty) throw new InvalidOperationException("BlissMatchId is required.");
        if (command.CampaignId == Guid.Empty) throw new InvalidOperationException("CampaignId is required.");
        if (command.ContentItemId == Guid.Empty) throw new InvalidOperationException("ContentItemId is required.");
        if (command.AdInventorySlotId == Guid.Empty) throw new InvalidOperationException("AdInventorySlotId is required.");
        return command with
        {
            SourceSystem = source,
            IdempotencyKey = key,
            OperatorLabel = operatorLabel
        };
    }

    private static string Required(string? value, string name, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) throw new InvalidOperationException($"{name} is required.");
        if (trimmed.Length > maxLength) throw new InvalidOperationException($"{name} cannot exceed {maxLength} characters.");
        return trimmed;
    }

    private static CampaignPlacementResult ToResult(CampaignPlacementRun run, bool isReplay) => new(
        run.Id,
        run.CampaignPlacementId,
        run.BlissMatchId,
        run.CampaignId,
        run.ContentItemId,
        run.AdInventorySlotId,
        run.SourceSystem,
        run.IdempotencyKey,
        run.OperatorLabel,
        run.Status,
        run.Outcome,
        run.CompletedAt,
        isReplay);

    private static readonly JsonSerializerOptions SnapshotOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}
