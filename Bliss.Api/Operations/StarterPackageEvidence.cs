using System.Text.Json;
using Bliss.Domain.Entities;

namespace Bliss.Api.Operations;

// Operator-reported package evidence. This is not a file-transfer service,
// live Stripe check, customer acknowledgment or authorization to publish.
public static class StarterPackageEvidence
{
    public const string Action = "STARTER_PACKAGE_HANDOFF_REPORTED";
    public sealed record Output(string Id,string Sha256);
    public sealed record Manifest(Guid CampaignId,Guid OfferId,Guid ReconciliationId,Output[] Outputs);
    public sealed record Readback(Guid EvidenceId,string ManifestSha256,string Status,int OutputsReported);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static Guid Id(Guid offerId) => StarterArtworkDelivery.StableId(Action,offerId.ToString("N"));
    private static bool Hash(string? value) => value is {Length:64} && value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string? Canonical(StarterServiceOffer.Terms terms,Guid offerId,Guid reconciliationId,Output[]? outputs)
    {
        var package=StarterServiceOffer.Package(terms);
        if(package is null || terms.CampaignId==Guid.Empty || offerId==Guid.Empty || reconciliationId==Guid.Empty
            || outputs is not {Length:6} || outputs.Any(x=>x is null || !Hash(x.Sha256))
            || outputs.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()!=6
            || outputs.Select(x=>x.Sha256).Distinct(StringComparer.Ordinal).Count()!=6)return null;
        var ordered=package.Outputs.Select(x=>outputs.SingleOrDefault(o=>o.Id==x.Id)).ToArray();
        if(ordered.Any(x=>x is null))return null;
        return JsonSerializer.Serialize(new Manifest(terms.CampaignId,offerId,reconciliationId,ordered.Select(x=>x!).ToArray()),Json);
    }
    public static async Task<Readback?> Recorded(Bliss.Infrastructure.Persistence.BlissDbContext db,
        StarterServiceOffer.Terms terms,StarterServiceOffer.Accepted accepted,Guid? reconciliationId,CancellationToken ct)
    {
        if(reconciliationId is null || StarterServiceOffer.Package(terms) is null)return null;
        var id=Id(accepted.VersionId);
        var row=await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleOrDefaultAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(db.WeddingPlannerAuditEvents)
                .Where(x=>x.Id==id && x.AdvertiserId==accepted.AdvertiserId && x.WorkspaceId==accepted.WorkspaceId),ct);
        return Read(terms,accepted,reconciliationId.Value,row);
    }
    public static Readback? Read(StarterServiceOffer.Terms terms,StarterServiceOffer.Accepted accepted,Guid reconciliationId,WeddingPlannerAuditEvent? row)
    {
        if(row is null || row.Id!=Id(accepted.VersionId) || row.AdvertiserId!=accepted.AdvertiserId
            || row.WorkspaceId!=accepted.WorkspaceId || row.Action!=Action || row.ActorType!="OPERATOR"
            || row.Outcome!="REPORTED" || string.IsNullOrWhiteSpace(row.ActorLabel) || row.Detail is not {Length:>0 and <=2000})return null;
        try{
            var m=JsonSerializer.Deserialize<Manifest>(row.Detail,Json);
            if(m is null || m.CampaignId!=terms.CampaignId || m.OfferId!=accepted.VersionId || m.ReconciliationId!=reconciliationId
                || Canonical(terms,m.OfferId,m.ReconciliationId,m.Outputs)!=row.Detail)return null;
            return new(row.Id,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(row.Detail))).ToLowerInvariant(),"HANDOFF_REPORTED_NOT_CUSTOMER_ACKNOWLEDGED",6);
        }catch(JsonException){return null;}
    }
}
