using Bliss.Api.Operations;
using System.Text.Json;
namespace Bliss.Tests.Api;
public sealed class StarterVideoRenderAuthorizationTests
{
    private static StarterVideoManifest.Manifest Manifest(){
        var sourceRunId=Guid.NewGuid();
        return new(StarterVideoManifest.Schema,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),sourceRunId,
            new string('a',64),PaidStarterArtworkReview.Id(sourceRunId),Guid.NewGuid(),new string('b',64),new string('c',64),
            StarterVideoManifest.OutputId,0,new StarterVideoManifest.Spec(1080,1920,10000,"h264"),
            StarterVideoManifest.SpecDigest(new StarterVideoManifest.Spec(1080,1920,10000,"h264")),
            "PREPARATION_ONLY","HELD","NOT_SENT",false,false);
    }
    [Fact] public void Authorization_is_exactly_one_owner_bound_local_render(){
        var m=Manifest();var a=StarterVideoRenderAuthorization.Build(m,new string('d',64),new string('e',64),"owner-subject",DateTimeOffset.UtcNow);
        var detail=StarterVideoRenderAuthorization.Canonical(a);Assert.NotNull(detail);
        Assert.Equal(a.AuthorizationId,StarterVideoRenderAuthorization.Id(a.ManifestSha256,0));
        Assert.Equal(detail,StarterVideoRenderAuthorization.Canonical(StarterVideoRenderAuthorization.Parse(detail)));
        Assert.Equal(0m,a.MaxIncrementalProviderCostUsd);Assert.Equal(1,a.RenderLimit);
        Assert.False(a.DispatchAuthorized);Assert.False(a.PaymentAuthorized);
        Assert.True(StarterVideoRenderAuthorization.MatchesManifest(m));
    }
    [Fact] public void Authorization_rejects_changed_spec_source_custody_and_dispatch_flags(){
        var m=Manifest();var a=StarterVideoRenderAuthorization.Build(m,new string('d',64),new string('e',64),"owner-subject",DateTimeOffset.UtcNow);
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{RevisionRound=1}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{MaxIncrementalProviderCostUsd=0.01m}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{RenderLimit=2}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{DispatchAuthorized=true}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{PaymentAuthorized=true}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{TreatmentJson=a.TreatmentJson+" "}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{SourceQaId=Guid.NewGuid()}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{SourceCustodyReceiptSha256="bad"}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{PaymentReceiptSha256="bad"}));
        Assert.False(StarterVideoRenderAuthorization.MatchesManifest(m with{VideoSpec=new(720,1280,10000,"h264")}));
    }
    [Fact] public void Render_body_contains_exact_treatment_and_opaque_authorization(){
        var a=StarterVideoRenderAuthorization.Build(Manifest(),new string('d',64),new string('e',64),"owner-subject",DateTimeOffset.UtcNow);
        using var body=JsonDocument.Parse(StarterVideoRenderAuthorization.RenderBody(a));
        Assert.Equal(a.AuthorizationId,body.RootElement.GetProperty("authorizationId").GetGuid());
        Assert.Equal(StarterVideoRenderAuthorization.Digest(a),body.RootElement.GetProperty("authorizationSha256").GetString());
        Assert.Equal(StarterVideoRenderAuthorization.TreatmentSha256,body.RootElement.GetProperty("treatmentSha256").GetString());
        Assert.Equal(5,body.RootElement.EnumerateObject().Count());
        Assert.False(body.RootElement.TryGetProperty("schema",out _));
        Assert.Equal(StarterVideoRenderAuthorization.TreatmentJson,body.RootElement.GetProperty("treatment").GetRawText());
    }
    [Fact] public void Source_and_payment_receipt_digests_are_stable(){
        const string raw="""{"schema":"alpha.henry-ford.starter-video-source-custody/v1","status":"HELD_SOURCE_STORED","release":"HELD","delivery":"NOT_SENT"}""";
        using var doc=JsonDocument.Parse(raw);
        Assert.Equal(ControlledAiService.Hash(raw),StarterVideoRenderAuthorization.SourceReceiptSha256(doc.RootElement));
        var receipt=new StarterStripeReceipt("evt_123","cs_live_123","pi_123","00000000-0000-4000-8000-000000000001",14900,"usd","checkout.session.completed");
        Assert.Equal(StarterVideoRenderAuthorization.PaymentReceiptSha256(receipt),StarterVideoRenderAuthorization.PaymentReceiptSha256(receipt));
    }
}
