using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Commercial order identification (#383 AGM-CLAUDE-COMMERCIAL-COMPLETION-20261205 item 3).
// An operator records, once and append-only, whether an existing offer version is a genuine
// customer offer or a test/fixture record. Offer bytes, acceptance hashes and history are never
// changed; a new audit event is added beside them. Unattested unpaid offers stay unknown.
public static class StarterOfferProvenance
{
    public const string Action = "STARTER_OFFER_PROVENANCE_ATTESTED";
    public const string Live = "LIVE_CUSTOMER";
    public const string Test = "TEST_OR_FIXTURE";
    public static Guid Id(Guid offerId) => StarterArtworkDelivery.StableId(Action, offerId.ToString("N"));
    public static string Detail(Guid offerId, string evidenceSha256) => offerId.ToString("N") + ":" + evidenceSha256;
    public static bool ValidEvidence(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // Returns LIVE_CUSTOMER, TEST_OR_FIXTURE or null (unattested or malformed).
    public static string? Read(Guid offerId, Guid advertiserId, WeddingPlannerAuditEvent? row)
    {
        if (row is null || row.Id != Id(offerId) || row.Action != Action || row.ActorType != "OPERATOR"
            || row.AdvertiserId != advertiserId || string.IsNullOrWhiteSpace(row.ActorLabel)
            || row.Outcome is not (Live or Test)) return null;
        var parts = row.Detail?.Split(':');
        return parts is { Length: 2 } && parts[0] == offerId.ToString("N") && ValidEvidence(parts[1]) ? row.Outcome : null;
    }

    public static async Task<string?> Recorded(BlissDbContext db, Guid offerId, Guid advertiserId, CancellationToken ct) =>
        Read(offerId, advertiserId, await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == Id(offerId), ct));
}
