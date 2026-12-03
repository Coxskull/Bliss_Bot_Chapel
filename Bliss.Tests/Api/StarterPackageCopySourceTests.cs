using System.Security.Cryptography;
using System.Text;
using Bliss.Api.Operations;
using Bliss.Domain.Entities;

namespace Bliss.Tests.Api;
public sealed class StarterPackageCopySourceTests
{
    [Fact]
    public void Exact_reviewed_copy_is_manifest_bound_and_not_reusable_across_orders()
    {
        var accepted=new StarterServiceOffer.Accepted(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        var evidence=Guid.NewGuid();var output="advertising_copy_set_1";var text="Oferta especial.\nDescubre más hoy.";
        var bytes=Encoding.UTF8.GetBytes(text);var hash=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var detail=StarterPackageCopySource.Detail(evidence,new(output,text),hash);
        Assert.NotNull(detail);
        var row=new WeddingPlannerAuditEvent{Id=StarterPackageCopySource.Id(evidence,output),AdvertiserId=accepted.AdvertiserId,
            WorkspaceId=accepted.WorkspaceId,Action=StarterPackageCopySource.Action,ActorType="OPERATOR",ActorLabel="fixture",
            Outcome="APPROVED",Detail=detail};
        Assert.Equal(bytes,StarterPackageCopySource.Read(row,accepted,evidence,output,hash));
        Assert.Null(StarterPackageCopySource.Read(row,accepted,Guid.NewGuid(),output,hash));
        Assert.Null(StarterPackageCopySource.Read(row,accepted with{WorkspaceId=Guid.NewGuid()},evidence,output,hash));
        Assert.Null(StarterPackageCopySource.Detail(evidence,new(output,"Different text"),hash));
        Assert.Null(StarterPackageCopySource.Detail(evidence,new("short_vertical_or_social_video",text),hash));
        Assert.Null(StarterPackageCopySource.Detail(evidence,new(output,new string('a',1201)),hash));
    }
}
