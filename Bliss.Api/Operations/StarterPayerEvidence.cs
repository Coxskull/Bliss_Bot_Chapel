using System.Security.Claims;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// A recorded email match connects the accepting authenticated subject to an exact
// settled checkout. It is not proof of cardholder identity or a current payment check.
// Store only opaque references, never email, email hashes or raw Stripe responses.
public static class StarterPayerEvidence
{
    public const string Action="STARTER_PAYER_EMAIL_MATCH_RECORDED";
    public static string? VerifiedEmail(ClaimsPrincipal principal)
    {
        if(principal.Identity?.IsAuthenticated!=true)return null;
        var verified=principal.FindAll("email_verified").ToArray();
        var email=principal.FindAll("email").ToArray();
        if(verified.Length!=1||email.Length!=1||!string.Equals(verified[0].Value,"true",StringComparison.OrdinalIgnoreCase))return null;
        return Normalize(email[0].Value);
    }
    private static string? Normalize(string? email)
    {
        var value=email?.Trim();
        if(value is not {Length:>0 and <=254}||value.Any(char.IsWhiteSpace)||value.Any(char.IsControl)
            ||value.Count(c=>c=='@')!=1||value.StartsWith('@')||value.EndsWith('@'))return null;
        return value.ToLowerInvariant();
    }
    public static bool EmailMatches(string? verified,string? checkout)
    {
        var value=Normalize(verified);return value is not null&&value==Normalize(checkout);
    }
    public static Guid Id(Guid offerId,Guid reconciliationId)=>StarterArtworkDelivery.StableId(Action,$"{offerId:N}:{reconciliationId:N}");
    public static string Detail(Guid offerId,Guid reconciliationId,StarterStripeReceipt receipt)=>
        $"{offerId:N}:{reconciliationId:N}:{ControlledAiService.Hash(receipt.SessionId+"\n"+receipt.PaymentIntentId)}";
    public static bool Matches(WeddingPlannerAuditEvent? row,StarterServiceOffer.Accepted accepted,Guid reconciliationId,
        StarterStripeReceipt receipt,string subject)=>
        row is not null&&row.Id==Id(accepted.VersionId,reconciliationId)&&row.AdvertiserId==accepted.AdvertiserId
        &&row.WorkspaceId==accepted.WorkspaceId&&row.Action==Action&&row.ActorType=="ADVERTISER"&&row.ActorLabel==subject
        &&row.Outcome=="MATCHED_AT_READ_TIME"&&row.Detail==Detail(accepted.VersionId,reconciliationId,receipt);
    public static async Task<bool> Recorded(BlissDbContext db,StarterServiceOffer.Accepted accepted,Guid reconciliationId,
        StarterStripeReceipt receipt,CancellationToken ct)
    {
        var subject=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Id==StarterServiceOffer.AcceptanceId(accepted.VersionId))
            .Select(x=>x.ActorLabel).SingleOrDefaultAsync(ct);
        if(string.IsNullOrWhiteSpace(subject)||!await StarterServiceOffer.ActiveMember(db,accepted.AdvertiserId,subject,ct))return false;
        var id=Id(accepted.VersionId,reconciliationId);
        var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        return Matches(row,accepted,reconciliationId,receipt,subject);
    }
}
