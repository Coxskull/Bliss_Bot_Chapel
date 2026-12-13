using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Bliss.Api.Operations;

/// <summary>
/// AGM-015 T02: an explicit, staff-reviewed link from one exact customer budget statement (stated on the customer's own
/// draft or opportunity) to a SEPARATE, already VERIFIED commercial opportunity of the SAME advertiser, so the Commercial
/// Desk can evaluate that opportunity's quotes against the customer's own budget. Nothing is promoted or created: the
/// draft keeps its DRAFT/UNVERIFIED authority, the target keeps its own, and no quote, order, payment or benchmark status
/// changes. Links are append-only rows in the existing audited authority store (WeddingPlannerAuditEvents, actor
/// OPERATOR); the latest LINKED/UNLINKED event for a target opportunity decides. Each link pins the statement id and its
/// exact amount, currency and market (the staff-confirmed version), requires the stating customer's live membership with
/// the original registration consent, and requires the target's recorded market to equal the statement's market.
/// </summary>
public static class CustomerBudgetLinks
{
    public const string Action = "CUSTOMER_BUDGET_LINK";
    public const string Linked = "LINKED", Unlinked = "UNLINKED";
    public const string Schema = "alpha.customer-budget-link/v1";
    public const string LinkedSource = "STAFF_LINKED_ADVERTISER_BUDGET_STATEMENT";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record LinkRequest(Guid StatementId, Guid TargetOpportunityId, long ExpectedAmountMinor, string? ExpectedCurrency,
        string? ExpectedMarketCountry, bool BudgetReviewed, string? IdempotencyKey);
    public sealed record UnlinkRequest(Guid TargetOpportunityId, Guid LinkId, string? Rationale, string? IdempotencyKey);

    public sealed record Detail(string Schema, string Outcome, Guid TargetOpportunityId, Guid? StatementId, Guid? SourceOpportunityId,
        Guid? SourceCampaignId, string? MarketCountry, string? Currency, long? AmountMinor, int? CurrencyExponent, DateTime? StatedAt,
        string? StatedBySubjectSha256, bool ConsentVerified, bool BudgetReviewed, Guid? SupersedesLinkId, string? Rationale);

    public sealed record Result(int Status, string? Error, Guid? LinkId = null, bool Replay = false, Detail? Recorded = null);

    public static string TargetKey(Guid targetOpportunityId) => "budget-link-target:" + targetOpportunityId.ToString("N");

    /// <summary>Deterministic event id per staff subject and idempotency key: a replay collides on the primary key.</summary>
    public static Guid EventId(string staffSubject, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("alpha:customer-budget-link:" + staffSubject + "\n" + idempotencyKey));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool Key(string? key) => key is { Length: >= 8 and <= 128 } && key == key.Trim() && !key.Any(char.IsControl);

    // The context's own connection and current transaction (opened if needed), so link checks and the budget read share
    // one snapshot with the caller (for example the issuing transaction).
    private static async Task<(NpgsqlConnection Connection, NpgsqlTransaction? Tx)> AmbientAsync(BlissDbContext db, CancellationToken ct)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await db.Database.OpenConnectionAsync(ct);
        return (connection, db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction);
    }

    public static Task<WeddingPlannerAuditEvent?> LatestAsync(BlissDbContext db, Guid advertiserId, Guid targetOpportunityId, CancellationToken ct) =>
        db.WeddingPlannerAuditEvents.AsNoTracking()
            .Where(x => x.AdvertiserId == advertiserId && x.Action == Action && x.ActorType == "OPERATOR"
                && x.RequestId == TargetKey(targetOpportunityId))
            .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct);

    public static Detail? Parse(WeddingPlannerAuditEvent? e)
    {
        if (e?.Detail is null) return null;
        try
        {
            var d = JsonSerializer.Deserialize<Detail>(e.Detail, Json);
            return d is not null && d.Schema == Schema && d.Outcome == e.Outcome ? d : null;
        }
        catch (JsonException) { return null; }
    }

    // Read-time states of the latest link decision for a target opportunity. Only CURRENT makes the linked statement the
    // budget; every REVIEW_REQUIRED_* state withholds it (the desk shows NOT_EVALUATED with the reason) without changing
    // any record. The link itself stays an immutable historical record of what staff reviewed.
    public const string None = "NONE", Current = "CURRENT";
    public const string ReviewPin = "REVIEW_REQUIRED_PIN_MISMATCH", ReviewConsent = "REVIEW_REQUIRED_CUSTOMER_CONSENT";
    public const string ReviewTarget = "REVIEW_REQUIRED_TARGET_NOT_ELIGIBLE", ReviewNewer = "REVIEW_REQUIRED_NEWER_STATEMENT";

    public sealed record Evaluation(string State, CustomerBudgetStatements.Statement? Statement, DateTime? DecidedAt, Guid? LinkId);

    /// <summary>
    /// Re-validates the latest link decision for a target opportunity on every read, in the caller's transaction: the
    /// pinned version (statement id, advertiser, source opportunity and campaign, amount, currency, exponent, market and
    /// stating-subject digest), the stating customer's CURRENT membership and original consent, the target's CURRENT
    /// authority (same advertiser, VERIFIED, ACTIVE, same market), and that the customer has not stated a newer budget
    /// for the source scope since (a newer statement needs a new staff review; it never silently replaces the pin).
    /// </summary>
    public static async Task<Evaluation> EvaluateAsync(BlissDbContext db, Guid advertiserId, Guid targetOpportunityId, CancellationToken ct)
    {
        var latest = await LatestAsync(db, advertiserId, targetOpportunityId, ct);
        if (latest is null || latest.Outcome != Linked) return new(None, null, latest?.OccurredAt, latest?.Id);
        var d = Parse(latest);
        var (connection, tx) = await AmbientAsync(db, ct);
        var statement = d?.StatementId is Guid id ? await CustomerBudgetStatements.ByIdAsync(connection, tx, id, ct) : null;
        Evaluation Review(string state) => new(state, null, latest.OccurredAt, latest.Id);
        if (d is null || statement is null || d.TargetOpportunityId != targetOpportunityId || statement.AdvertiserId != advertiserId
            || statement.OpportunityId != d.SourceOpportunityId || statement.CampaignId != d.SourceCampaignId
            || statement.AmountMinor != d.AmountMinor || statement.CurrencyCode != d.Currency
            || statement.CurrencyExponent != d.CurrencyExponent || statement.MarketCountryCode != d.MarketCountry)
            return Review(ReviewPin);
        var subject = await StatedBySubjectAsync(connection, tx, statement.Id, ct);
        if (subject is null || Sha256(subject) != d.StatedBySubjectSha256) return Review(ReviewPin);
        if (!await StarterServiceOffer.ActiveMember(db, advertiserId, subject, ct)) return Review(ReviewConsent);
        var targetEligible = await db.AdvertiserOpportunities.AsNoTracking().AnyAsync(o => o.Id == targetOpportunityId
            && o.AdvertiserProgram.AdvertiserId == advertiserId && o.AuthorityStatus == "VERIFIED" && o.Status == "ACTIVE"
            && o.MarketCountryCode == statement.MarketCountryCode, ct);
        if (!targetEligible) return Review(ReviewTarget);
        var newest = await CustomerBudgetStatements.LatestAsync(connection, tx, advertiserId, statement.OpportunityId, ct);
        if (newest is null || newest.Id != statement.Id) return Review(ReviewNewer);
        return new(Current, statement, latest.OccurredAt, latest.Id);
    }

    public static async Task<Result> LinkAsync(BlissDbContext db, string staffSubject, LinkRequest r, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(staffSubject)) return new(403, null);
        if (!Key(r.IdempotencyKey) || r.StatementId == Guid.Empty || r.TargetOpportunityId == Guid.Empty)
            return new(400, "LINK_SCOPE_REQUIRED");
        if (!r.BudgetReviewed) return new(400, "BUDGET_REVIEW_REQUIRED");
        var (connection, tx) = await AmbientAsync(db, ct);
        var statement = await CustomerBudgetStatements.ByIdAsync(connection, tx, r.StatementId, ct);
        if (statement is null) return new(404, "STATEMENT_NOT_FOUND");
        // The staff member confirms the exact version they reviewed; anything else is refused, never re-read silently.
        if (statement.AmountMinor != r.ExpectedAmountMinor || statement.CurrencyCode != r.ExpectedCurrency
            || statement.MarketCountryCode != r.ExpectedMarketCountry) return new(409, "STATEMENT_CHANGED");
        var target = await db.AdvertiserOpportunities.AsNoTracking()
            .Where(o => o.Id == r.TargetOpportunityId)
            .Select(o => new { o.Id, o.AuthorityStatus, o.Status, o.MarketCountryCode, o.AdvertiserProgram.AdvertiserId })
            .SingleOrDefaultAsync(ct);
        if (target is null || target.AdvertiserId != statement.AdvertiserId) return new(404, "TARGET_OPPORTUNITY_NOT_FOUND");
        if (target.Id == statement.OpportunityId) return new(409, "TARGET_IS_STATEMENT_SCOPE");
        if (target.AuthorityStatus != "VERIFIED" || target.Status != "ACTIVE") return new(409, "TARGET_OPPORTUNITY_NOT_VERIFIED_ACTIVE");
        if (target.MarketCountryCode != statement.MarketCountryCode) return new(409, "MARKET_MISMATCH");
        var subject = await StatedBySubjectAsync(connection, tx, statement.Id, ct);
        if (subject is null || !await StarterServiceOffer.ActiveMember(db, statement.AdvertiserId, subject, ct))
            return new(409, "CUSTOMER_CONSENT_NOT_CURRENT");
        // Only the customer's current statement for its scope can be reviewed and linked.
        var newest = await CustomerBudgetStatements.LatestAsync(connection, tx, statement.AdvertiserId, statement.OpportunityId, ct);
        if (newest?.Id != statement.Id) return new(409, "STATEMENT_SUPERSEDED");

        var previous = await LatestAsync(db, statement.AdvertiserId, target.Id, ct);
        var detail = new Detail(Schema, Linked, target.Id, statement.Id, statement.OpportunityId, statement.CampaignId,
            statement.MarketCountryCode, statement.CurrencyCode, statement.AmountMinor, statement.CurrencyExponent, statement.StatedAt,
            Sha256(subject), ConsentVerified: true, BudgetReviewed: true,
            previous?.Outcome == Linked ? previous.Id : null, null);
        return await WriteAsync(db, staffSubject, r.IdempotencyKey!, statement.AdvertiserId, target.Id, Linked, detail, now, ct);
    }

    public static async Task<Result> UnlinkAsync(BlissDbContext db, string staffSubject, UnlinkRequest r, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(staffSubject)) return new(403, null);
        if (!Key(r.IdempotencyKey) || r.TargetOpportunityId == Guid.Empty || r.LinkId == Guid.Empty) return new(400, "LINK_SCOPE_REQUIRED");
        if (r.Rationale is not { Length: > 0 and <= 500 } || r.Rationale.Any(char.IsControl)) return new(400, "RATIONALE_REQUIRED");
        var link = await db.WeddingPlannerAuditEvents.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == r.LinkId && x.Action == Action && x.RequestId == TargetKey(r.TargetOpportunityId), ct);
        if (link is null || link.Outcome != Linked) return new(404, "LINK_NOT_FOUND");
        var current = await LatestAsync(db, link.AdvertiserId, r.TargetOpportunityId, ct);
        var replayId = EventId(staffSubject, r.IdempotencyKey!);
        if (current?.Id != link.Id && current?.Id != replayId) return new(409, "LINK_NOT_CURRENT");
        var detail = new Detail(Schema, Unlinked, r.TargetOpportunityId, null, null, null, null, null, null, null, null, null,
            ConsentVerified: false, BudgetReviewed: false, link.Id, r.Rationale);
        return await WriteAsync(db, staffSubject, r.IdempotencyKey!, link.AdvertiserId, r.TargetOpportunityId, Unlinked, detail, now, ct);
    }

    private static async Task<Result> WriteAsync(BlissDbContext db, string staffSubject, string key, Guid advertiserId, Guid targetId,
        string outcome, Detail detail, DateTime now, CancellationToken ct)
    {
        var id = EventId(staffSubject, key);
        var json = JsonSerializer.Serialize(detail, Json);
        var prior = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (prior is not null)
        {
            // A key names one decision: the same decision replays; anything else is refused.
            var same = Parse(prior) is { } p && prior.Action == Action && prior.ActorLabel == staffSubject && prior.Outcome == outcome
                && prior.RequestId == TargetKey(targetId) && p.StatementId == detail.StatementId && p.Rationale == detail.Rationale
                && (outcome == Unlinked ? p.SupersedesLinkId == detail.SupersedesLinkId : true);
            return same ? new(200, null, prior.Id, true, Parse(prior)) : new(409, "IDEMPOTENCY_KEY_REUSED");
        }
        db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent
        {
            Id = id, AdvertiserId = advertiserId, Action = Action, ActorType = "OPERATOR", ActorLabel = staffSubject,
            Outcome = outcome, RequestId = TargetKey(targetId), Detail = json, OccurredAt = now
        });
        await db.SaveChangesAsync(ct);
        return new(201, null, id, false, detail);
    }

    private static async Task<string?> StatedBySubjectAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid statementId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT stated_by_subject FROM {CustomerBudgetStatements.TableName} WHERE id = @id", connection, tx);
        command.Parameters.AddWithValue("id", statementId);
        return await command.ExecuteScalarAsync(ct) as string;
    }
}
