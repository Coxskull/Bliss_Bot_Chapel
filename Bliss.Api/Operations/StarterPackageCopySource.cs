using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Operator-reviewed advertising copy only, not an AI generation or publication
// grant. Bind exact UTF-8 bytes to the order and manifest; reuse the existing audit.
public static class StarterPackageCopySource
{
    public const string Action="STARTER_PACKAGE_COPY_APPROVED";
    public sealed record Input(string OutputId,string Text);
    public sealed record Source(Guid SourceId,string OutputId,string Sha256);
    private sealed record DetailRecord(Guid EvidenceId,string OutputId,string Sha256,string Text);
    public static bool IsCopy(string? id)=>id is "advertising_copy_set_1" or "advertising_copy_set_2" or "advertising_copy_set_3";
    public static Guid Id(Guid evidence,string output)=>StarterArtworkDelivery.StableId(Action,$"{evidence:N}:{output}");
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public static string? Detail(Guid evidence,Input? input,string expectedHash)
    {
        if(evidence==Guid.Empty||input is null||!IsCopy(input.OutputId)||input.Text is not {Length:>0 and <=1200}
            ||string.IsNullOrWhiteSpace(input.Text)||input.Text.Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t')))return null;
        try{
            var bytes=new UTF8Encoding(false,true).GetBytes(input.Text);
            if(!StarterPackageFileCustody.Valid(input.OutputId,expectedHash,bytes))return null;
            var detail=JsonSerializer.Serialize(new DetailRecord(evidence,input.OutputId,expectedHash,input.Text),Json);
            return detail.Length<=2000?detail:null;
        }catch(EncoderFallbackException){return null;}
    }
    public static byte[]? Read(WeddingPlannerAuditEvent? row,StarterServiceOffer.Accepted accepted,
        Guid evidence,string output,string hash)
    {
        if(row is null||!IsCopy(output)||row.Id!=Id(evidence,output)||row.AdvertiserId!=accepted.AdvertiserId
            ||row.WorkspaceId!=accepted.WorkspaceId||row.Action!=Action||row.ActorType!="OPERATOR"
            ||row.Outcome!="APPROVED"||string.IsNullOrWhiteSpace(row.ActorLabel)||row.Detail is not {Length:>0 and <=2000})return null;
        try{
            var saved=JsonSerializer.Deserialize<DetailRecord>(row.Detail,Json);
            return saved is not null&&saved.EvidenceId==evidence&&saved.OutputId==output&&saved.Sha256==hash
                &&Detail(evidence,new Input(output,saved.Text),hash)==row.Detail
                ?new UTF8Encoding(false,true).GetBytes(saved.Text):null;
        }catch(JsonException){return null;}
    }
    public static async Task<Source[]> Recorded(BlissDbContext db,StarterServiceOffer.Accepted accepted,
        StarterPackageEvidence.Readback package,CancellationToken ct)
    {
        var results=new List<Source>();
        foreach(var output in package.Outputs.Where(x=>IsCopy(x.Id))){
            var id=Id(package.EvidenceId,output.Id);
            var row=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
            if(Read(row,accepted,package.EvidenceId,output.Id,output.Sha256) is not null)results.Add(new(id,output.Id,output.Sha256));
        }
        return results.ToArray();
    }
}
