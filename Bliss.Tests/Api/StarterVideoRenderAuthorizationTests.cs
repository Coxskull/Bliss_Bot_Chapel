using Bliss.Api.Operations;
namespace Bliss.Tests.Api;
public sealed class StarterVideoRenderAuthorizationTests
{
    [Fact] public void Owner_treatment_is_exact_and_bound_to_one_round_zero_render(){
        Assert.Equal("6b2324319a305bebabb9b4c3b50548c4326d8db28dd1a10a17199b27fcdf2449",
            ControlledAiService.Hash(StarterVideoRenderAuthorization.TreatmentJson));
        var spec=new StarterVideoManifest.Spec(1080,1920,10000,"h264");
        Assert.Equal("8d7b75f65de2ae7b33bb588acaaa2f9955d3fe8fd07ad02079a8b024e2419eac",
            StarterVideoManifest.SpecDigest(spec));
        Assert.Contains("\"audio\":\"NONE\"",StarterVideoRenderAuthorization.TreatmentJson);
        Assert.Contains("\"addedText\":\"NONE\"",StarterVideoRenderAuthorization.TreatmentJson);
        Assert.Contains("\"addedLogo\":\"NONE\"",StarterVideoRenderAuthorization.TreatmentJson);
    }
    [Fact] public void Render_body_contains_exact_owner_treatment_and_immutable_authorization_hash(){
        var sourceRunId=Guid.NewGuid();
        var manifest=new StarterVideoManifest.Manifest(StarterVideoManifest.Schema,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            Guid.NewGuid(),sourceRunId,new string('a',64),PaidStarterArtworkReview.Id(sourceRunId),Guid.NewGuid(),new string('b',64),new string('c',64),
            StarterVideoManifest.OutputId,0,new(1080,1920,10000,"h264"),"8d7b75f65de2ae7b33bb588acaaa2f9955d3fe8fd07ad02079a8b024e2419eac",
            "PREPARATION_ONLY","HELD","NOT_SENT",false,false);
        var a=StarterVideoRenderAuthorization.Build(manifest,new string('d',64),new string('e',64),"owner-subject",DateTimeOffset.Parse("2026-12-03T10:00:00Z"));
        var detail=StarterVideoRenderAuthorization.Canonical(a);Assert.NotNull(detail);
        var body=System.Text.Encoding.UTF8.GetString(StarterVideoRenderAuthorization.RenderBody(a));
        Assert.Contains("\"schema\":\"alpha-starter-video-render-authorization/v1\"",body);
        Assert.Contains("\"authorizationSha256\":\""+StarterVideoRenderAuthorization.Digest(a)+"\"",body);
        Assert.Contains(StarterVideoRenderAuthorization.TreatmentJson,body);
        Assert.Equal(StarterVideoRenderAuthorization.Id(a.ManifestSha256,0),a.AuthorizationId);
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{MaxIncrementalProviderCostUsd=0.01m}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{RenderLimit=2}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{TreatmentSha256=new string('f',64)}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{SpecSha256=new string('f',64)}));
        Assert.Null(StarterVideoRenderAuthorization.Canonical(a with{SourceQaId=Guid.NewGuid()}));
        Assert.True(StarterVideoRenderAuthorization.MatchesManifest(manifest));
        Assert.False(StarterVideoRenderAuthorization.MatchesManifest(manifest with{VideoSpec=new(720,1280,10000,"h264")}));
    }
    internal static StarterVideoRenderAuthorization.Authorization Sample(string authorizedBy="owner-subject"){
        var sourceRunId=Guid.NewGuid();
        var manifest=new StarterVideoManifest.Manifest(StarterVideoManifest.Schema,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            Guid.NewGuid(),sourceRunId,new string('a',64),PaidStarterArtworkReview.Id(sourceRunId),Guid.NewGuid(),new string('b',64),new string('c',64),
            StarterVideoManifest.OutputId,0,new(1080,1920,10000,"h264"),"8d7b75f65de2ae7b33bb588acaaa2f9955d3fe8fd07ad02079a8b024e2419eac",
            "PREPARATION_ONLY","HELD","NOT_SENT",false,false);
        return StarterVideoRenderAuthorization.Build(manifest,new string('d',64),new string('e',64),authorizedBy,DateTimeOffset.Parse("2026-12-03T10:00:00Z"));
    }
    [Fact] public void Stored_form_fits_audit_column_and_rebuilds_exact_canonical_authorization(){
        // Worst case: maximum 128-character owner subject.
        var a=Sample(new string('s',128));
        var canonical=StarterVideoRenderAuthorization.Canonical(a)!;
        Assert.True(canonical.Length>2000,"precondition: the full canonical form does not fit varchar(2000)");
        var stored=StarterVideoRenderAuthorization.StoredDetail(a);
        Assert.NotNull(stored);
        Assert.True(stored!.Length<=2000,$"stored length {stored.Length}");
        Assert.Contains("\"treatmentJson\":\""+StarterVideoRenderAuthorization.StoredTreatmentReference+"\"",stored);
        Assert.Contains("\"treatmentSha256\":\""+StarterVideoRenderAuthorization.TreatmentSha256+"\"",stored);
        var loaded=StarterVideoRenderAuthorization.ParseStored(stored);
        Assert.NotNull(loaded);
        Assert.Equal(a,loaded);
        Assert.Equal(canonical,StarterVideoRenderAuthorization.Canonical(loaded));
        Assert.Equal(StarterVideoRenderAuthorization.Digest(a),StarterVideoRenderAuthorization.Digest(loaded!));
        Assert.Equal(StarterVideoRenderAuthorization.RenderBody(a),StarterVideoRenderAuthorization.RenderBody(loaded!));
        // Every stored field remains evidence: any edit, a different treatment
        // reference or digest, or the unstored full form is refused.
        // A different well-formed value loads as different evidence: its digest no longer
        // matches the authorizationSha256 that dispatch and the Factory request bind to.
        var edited=StarterVideoRenderAuthorization.ParseStored(stored.Replace(new string('e',64),new string('f',64)));
        Assert.NotNull(edited);
        Assert.NotEqual(StarterVideoRenderAuthorization.Digest(a),StarterVideoRenderAuthorization.Digest(edited!));
        Assert.Null(StarterVideoRenderAuthorization.ParseStored(stored.Replace(new string('e',64),new string('E',64))));
        Assert.Null(StarterVideoRenderAuthorization.ParseStored(stored.Replace(StarterVideoRenderAuthorization.StoredTreatmentReference,"INLINE")));
        Assert.Null(StarterVideoRenderAuthorization.ParseStored(stored.Replace(StarterVideoRenderAuthorization.TreatmentSha256,new string('0',64))));
        Assert.Null(StarterVideoRenderAuthorization.ParseStored(stored.Replace("\"renderLimit\":1","\"renderLimit\":2")));
        Assert.Null(StarterVideoRenderAuthorization.ParseStored(stored+" "));
        Assert.Null(StarterVideoRenderAuthorization.ParseStored(canonical));
        Assert.Null(StarterVideoRenderAuthorization.StoredDetail(a with{RenderLimit=2}));
    }
}
