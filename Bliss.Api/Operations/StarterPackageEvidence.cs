using System.Text.Json;
using Bliss.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Bliss.Infrastructure.Persistence;

namespace Bliss.Api.Operations;

// Operator-reported package evidence. This is not a file-transfer service,
// live Stripe check, customer acknowledgment or authorization to publish.
public static class StarterPackageEvidence
{
    public const string Action = "STARTER_PACKAGE_HANDOFF_REPORTED";
    public sealed record Output(string Id,string Sha256);
    public sealed record Manifest(Guid CampaignId,Guid OfferId,Guid ReconciliationId,Output[] Outputs);
    public sealed record Readback(Guid EvidenceId,string ManifestSha256,string Status,int OutputsReported,Output[] Outputs);
    public const string RevisionAction = "STARTER_PACKAGE_REVISION_REQUESTED";
    public const string RevisedAction = "STARTER_PACKAGE_REVISED_HANDOFF_REPORTED";
    public sealed record Revision(Guid RevisionId,Guid EvidenceId,string ManifestSha256,string Feedback);
    public static Guid RevisionId(Guid offerId)=>StarterArtworkDelivery.StableId(RevisionAction,offerId.ToString("N"));
    public static Guid RevisedId(Guid offerId)=>StarterArtworkDelivery.StableId(RevisedAction,offerId.ToString("N"));
    public static string? RevisionDetail(Readback original,string? feedback)
    {
        var text=feedback?.Trim();
        if(text is not {Length:>0 and <=400} || text.Any(char.IsControl))return null;
        return JsonSerializer.Serialize(new Revision(Guid.Empty,original.EvidenceId,original.ManifestSha256,text),Json);
    }
    public static Revision? ReadRevision(StarterServiceOffer.Accepted accepted,Readback original,WeddingPlannerAuditEvent? row)
    {
        if(row is null || row.Id!=RevisionId(accepted.VersionId)||row.AdvertiserId!=accepted.AdvertiserId||row.WorkspaceId!=accepted.WorkspaceId
            ||row.Action!=RevisionAction||row.ActorType!="ADVERTISER"||row.Outcome!="REQUESTED"||string.IsNullOrWhiteSpace(row.ActorLabel)
            ||row.Detail is not {Length:>0 and <=2000})return null;
        try{
            var value=JsonSerializer.Deserialize<Revision>(row.Detail,Json);
            return value is not null && RevisionDetail(original,value.Feedback)==row.Detail ? value with {RevisionId=row.Id}:null;
        }catch(JsonException){return null;}
    }
    public static async Task<Revision?> RecordedRevision(BlissDbContext db,StarterServiceOffer.Accepted accepted,Readback original,CancellationToken ct)
    {
        var id=RevisionId(accepted.VersionId);
        return ReadRevision(accepted,original,await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct));
    }
    public static async Task<Readback?> RecordedRevised(BlissDbContext db,StarterServiceOffer.Terms terms,StarterServiceOffer.Accepted accepted,Guid reconciliationId,Readback original,CancellationToken ct)
    {
        var id=RevisedId(accepted.VersionId);
        var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        var revised=Read(terms,accepted,reconciliationId,row,true);
        return revised is not null && revised.ManifestSha256!=original.ManifestSha256 ? revised:null;
    }
    public const string AcknowledgeAction = "STARTER_PACKAGE_RECEIPT_ACKNOWLEDGED";
    public sealed record Receipt(Guid ReceiptId,Guid EvidenceId,string ManifestSha256,string Status);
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
        var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id && x.AdvertiserId==accepted.AdvertiserId && x.WorkspaceId==accepted.WorkspaceId,ct);
        return Read(terms,accepted,reconciliationId.Value,row);
    }
    public static Guid ReceiptId(Guid evidenceId) => StarterArtworkDelivery.StableId(AcknowledgeAction,evidenceId.ToString("N"));
    public static string ReceiptDetail(Readback handoff) => $"{handoff.EvidenceId:N}:{handoff.ManifestSha256}";
    public static Receipt? ReadReceipt(StarterServiceOffer.Accepted accepted,Readback handoff,WeddingPlannerAuditEvent? row)
    {
        if(row is null || row.Id!=ReceiptId(handoff.EvidenceId) || row.AdvertiserId!=accepted.AdvertiserId
            || row.WorkspaceId!=accepted.WorkspaceId || row.Action!=AcknowledgeAction || row.ActorType!="ADVERTISER"
            || string.IsNullOrWhiteSpace(row.ActorLabel) || row.Outcome!="ACKNOWLEDGED"
            || row.Detail!=ReceiptDetail(handoff))return null;
        return new(row.Id,handoff.EvidenceId,handoff.ManifestSha256,"CUSTOMER_RECEIPT_ACKNOWLEDGED");
    }
    public static async Task<Receipt?> RecordedReceipt(BlissDbContext db,StarterServiceOffer.Accepted accepted,Readback handoff,CancellationToken ct)
    {
        var id=ReceiptId(handoff.EvidenceId);
        var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id
            && x.AdvertiserId==accepted.AdvertiserId && x.WorkspaceId==accepted.WorkspaceId,ct);
        return ReadReceipt(accepted,handoff,row);
    }
    public static Readback? Read(StarterServiceOffer.Terms terms,StarterServiceOffer.Accepted accepted,Guid reconciliationId,WeddingPlannerAuditEvent? row,bool revised=false)
    {
        if(row is null || row.Id!=(revised?RevisedId(accepted.VersionId):Id(accepted.VersionId)) || row.AdvertiserId!=accepted.AdvertiserId
            || row.WorkspaceId!=accepted.WorkspaceId || row.Action!=(revised?RevisedAction:Action) || row.ActorType!="OPERATOR"
            || row.Outcome!="REPORTED" || string.IsNullOrWhiteSpace(row.ActorLabel) || row.Detail is not {Length:>0 and <=2000})return null;
        try{
            var m=JsonSerializer.Deserialize<Manifest>(row.Detail,Json);
            if(m is null || m.CampaignId!=terms.CampaignId || m.OfferId!=accepted.VersionId || m.ReconciliationId!=reconciliationId
                || Canonical(terms,m.OfferId,m.ReconciliationId,m.Outputs)!=row.Detail)return null;
            return new(row.Id,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(row.Detail))).ToLowerInvariant(),"HANDOFF_REPORTED",6,m.Outputs);
        }catch(JsonException){return null;}
    }
}
