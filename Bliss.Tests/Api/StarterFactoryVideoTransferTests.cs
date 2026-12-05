using System.Text;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Bliss.Api.Operations;
namespace Bliss.Tests.Api;
public sealed class StarterFactoryVideoTransferTests
{
    private static StarterVideoManifest.Manifest Manifest(byte[] png){
        var spec=new StarterVideoManifest.Spec(1080,1920,10000,"h264");
        return new(StarterVideoManifest.Schema,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            StarterFactoryVideoTransfer.Hash(png),Guid.NewGuid(),Guid.NewGuid(),new string('a',64),new string('b',64),
            StarterVideoManifest.OutputId,0,spec,StarterVideoManifest.SpecDigest(spec),"PREPARATION_ONLY","HELD","NOT_SENT",false,false);
    }
    [Fact]
    public void Source_framing_and_signature_match_factory_contract()
    {
        var png=new byte[33];new byte[]{137,80,78,71,13,10,26,10}.CopyTo(png,0);"IHDR"u8.CopyTo(png.AsSpan(12));
        var m=Manifest(png);var body=StarterFactoryVideoTransfer.SourceBody(m,png)!;
        var length=(int)BinaryPrimitives.ReadUInt32BigEndian(body);
        Assert.Equal(StarterVideoManifest.Serialize(m),Encoding.UTF8.GetString(body,4,length));
        Assert.Equal(png,body[(4+length)..]);
        var key=new string('a',64);var domain="alpha-bliss-starter-video-source-v1";var ts="1796274000";
        var expected=Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(key),Encoding.UTF8.GetBytes(domain+"\n"+ts+"\n").Concat(body).ToArray())).ToLowerInvariant();
        Assert.Equal(expected,StarterFactoryVideoTransfer.Sign(key,domain,ts,body));
        png[32]=1;Assert.Null(StarterFactoryVideoTransfer.SourceBody(m,png));
    }
    [Fact]
    public void Rendered_status_requires_exact_measured_spec_and_receipt_hash()
    {
        var m=Manifest([]);var video=new string('c',64);
        var qa=new StarterFactoryVideoTransfer.Qa(1080,1920,"h264",10000,240,1000,video);
        var hash=ControlledAiService.Hash(System.Text.Json.JsonSerializer.Serialize(qa,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var s=new StarterFactoryVideoTransfer.Status("alpha.henry-ford.starter-video-status/v1",ControlledAiService.Hash(StarterVideoManifest.Serialize(m)),m.SpecSha256,"RENDERED",video,1000,hash,qa,"HELD","NOT_SENT",StarterVideoRenderAuthorization.TreatmentSha256);
        Assert.True(StarterFactoryVideoTransfer.ValidStatus(m,s));
        // A valid digest does not make an incorrect frame count acceptable.
        foreach(var count in new[]{1,239,241,480})
        {
            var wrong=qa with{FrameCount=count};
            var wrongHash=ControlledAiService.Hash(System.Text.Json.JsonSerializer.Serialize(wrong,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
            Assert.False(StarterFactoryVideoTransfer.ValidStatus(m,s with{QaReceipt=wrong,QaReceiptSha256=wrongHash}));
        }
        Assert.False(StarterFactoryVideoTransfer.ValidStatus(m,s with{TreatmentSha256=null}));
        Assert.False(StarterFactoryVideoTransfer.ValidStatus(m,s with{TreatmentSha256=new string('e',64)}));
        Assert.False(StarterFactoryVideoTransfer.ValidStatus(m,s with{QaReceipt=qa with{Width=1920}}));
        Assert.False(StarterFactoryVideoTransfer.ValidStatus(m,s with{QaReceiptSha256=new string('d',64)}));
        Assert.False(StarterFactoryVideoTransfer.ValidStatus(m,s with{State="SOURCE_HELD"}));
        Assert.True(StarterFactoryVideoTransfer.ValidStatus(m,s with{State="SOURCE_HELD",VideoSha256=null,VideoBytes=null,QaReceiptSha256=null,QaReceipt=null,TreatmentSha256=null}));
        var queued=s with{State="RENDER_QUEUED",VideoSha256=null,VideoBytes=null,QaReceiptSha256=null,QaReceipt=null};
        Assert.True(StarterFactoryVideoTransfer.ValidStatus(m,queued));
        Assert.True(StarterFactoryVideoTransfer.ValidStatus(m,queued with{State="RENDER_FAILED"}));
        Assert.False(StarterFactoryVideoTransfer.ValidStatus(m,queued with{TreatmentSha256=null}));
    }
}
