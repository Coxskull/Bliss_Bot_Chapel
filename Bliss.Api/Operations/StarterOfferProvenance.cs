using System.Security.Cryptography;
using System.Text;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Commercial order identification. One append-only, immutable event per offer version, bound to the
// exact offer, campaign, advertiser and workspace. Offers and history are never edited.
// Basis (what grounds the classification):
//  - ACCEPTED_REGISTERED_CUSTOMER (LIVE_CUSTOMER): production host; the current acceptance is by an active
//    member with a consented registration receipt who is not an approved test, operator or owner subject.
//    The evidence digest is computed by the server from those exact records.
//  - APPROVED_TEST_SUBJECT (TEST_OR_FIXTURE): the current acceptance is by a configured approved test subject.
//  - OWNER_EVIDENCE (TEST_OR_FIXTURE): no existing record proves it; the configured owner personally
//    approves with a private evidence digest. Nothing else may classify a historical unknown.
public static class StarterOfferProvenance
{
    public const string Action = "STARTER_OFFER_PROVENANCE_ATTESTED";
    public const string Live = "LIVE_CUSTOMER";
    public const string Test = "TEST_OR_FIXTURE";
    public const string CustomerBasis = "ACCEPTED_REGISTERED_CUSTOMER";
    public const string TestSubjectBasis = "APPROVED_TEST_SUBJECT";
    public const string OwnerBasis = "OWNER_EVIDENCE";
    public static Guid Id(Guid offerId) => StarterArtworkDelivery.StableId(Action, offerId.ToString("N"));
    public sealed record Binding(Guid OfferId, Guid CampaignId, Guid AdvertiserId, Guid WorkspaceId);
    public static string Detail(Binding b, string basis, string evidenceSha256) =>
        $"{b.OfferId:N}:{b.CampaignId:N}:{b.AdvertiserId:N}:{b.WorkspaceId:N}:{basis}:{evidenceSha256}";
    public static bool ValidEvidence(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string AcceptanceEvidence(Binding b, WeddingPlannerAuditEvent acceptance) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{b.OfferId:N}|{b.CampaignId:N}|{b.AdvertiserId:N}|{b.WorkspaceId:N}|{acceptance.Id:N}|{acceptance.Detail}|{acceptance.ActorLabel}"))).ToLowerInvariant();

    // Returns LIVE_CUSTOMER, TEST_OR_FIXTURE or null (unattested, malformed or not bound to this exact offer).
    public static string? Read(Binding b, WeddingPlannerAuditEvent? row)
    {
        if (row is null || row.Id != Id(b.OfferId) || row.Action != Action || row.ActorType != "OPERATOR"
            || row.AdvertiserId != b.AdvertiserId || row.WorkspaceId != b.WorkspaceId || string.IsNullOrWhiteSpace(row.ActorLabel)) return null;
        var parts = row.Detail?.Split(':');
        if (parts is not { Length: 6 } || parts[0] != b.OfferId.ToString("N") || parts[1] != b.CampaignId.ToString("N")
            || parts[2] != b.AdvertiserId.ToString("N") || parts[3] != b.WorkspaceId.ToString("N") || !ValidEvidence(parts[5])) return null;
        return (row.Outcome, parts[4]) switch
        {
            (Live, CustomerBasis) => Live,
            (Test, TestSubjectBasis or OwnerBasis) => Test,
            _ => null
        };
    }

    public static async Task<string?> Recorded(BlissDbContext db, Binding b, CancellationToken ct) =>
        Read(b, await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == Id(b.OfferId), ct));
}
