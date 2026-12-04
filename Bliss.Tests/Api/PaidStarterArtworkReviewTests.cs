using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Domain.CreativeAcademy;

namespace Bliss.Tests.Api;
public sealed class PaidStarterArtworkReviewTests
{
    [Fact]
    public void All_four_academy_gates_and_no_critical_defect_required_for_pass()
    {
        var review=new PaidStarterArtworkReview.Judgment("PASS","PASS","PASS","PASS","PASS",false,"Reviewed exact fictional artwork.");
        Assert.True(PaidStarterArtworkReview.Valid(review));
        Assert.False(PaidStarterArtworkReview.Valid(review with{QualityParity="FAIL"}));
        Assert.False(PaidStarterArtworkReview.Valid(review with{CriticalDefect=true}));
        Assert.False(PaidStarterArtworkReview.Valid(review with{Rationale=""}));
        Assert.False(PaidStarterArtworkReview.Valid(review with{Originality="UNKNOWN"}));
        Assert.True(PaidStarterArtworkReview.Valid(review with{Decision="REVISE",Originality="FAIL"}));
        Assert.NotEqual(PaidStarterArtworkReview.Id(Guid.NewGuid()),PaidStarterArtworkReview.Id(Guid.NewGuid()));
        Assert.False(PaidStarterArtworkReview.ValidArtwork(new Bliss.Domain.Entities.ControlledAiRun()));
    }

    [Fact]
    public void Rejection_codes_come_only_from_the_academy_taxonomy_and_only_on_non_pass()
    {
        var pass=new PaidStarterArtworkReview.Judgment("PASS","PASS","PASS","PASS","PASS",false,"Reviewed exact fictional artwork.");
        var revise=pass with{Decision="REVISE",GeographicAuthenticity="FAIL",RejectionCodes=["GENERIC_AI_LOOK","BRAND_DNA_VIOLATION"]};
        Assert.Equal(16,ReferenceLibrary.DoNotProduce.Count);
        Assert.True(PaidStarterArtworkReview.Valid(revise));
        Assert.True(PaidStarterArtworkReview.ValidForRecording(revise));
        Assert.True(PaidStarterArtworkReview.ValidForRecording(pass));
        Assert.True(PaidStarterArtworkReview.ValidForRecording(revise with{Decision="FAIL",RejectionCodes=["QR_FAILURE"]}));
        // A new REVISE or FAIL must say why; earlier records without reasons still read back (Valid).
        Assert.True(PaidStarterArtworkReview.Valid(revise with{RejectionCodes=null}));
        Assert.False(PaidStarterArtworkReview.ValidForRecording(revise with{RejectionCodes=null}));
        foreach(var bad in new string[][]{[],["NOT_A_CODE"],["flat_lighting"],["FLAT_LIGHTING","FLAT_LIGHTING"],[null!],
            ["FLAT_LIGHTING","MUDDY_COLORS","WEAK_CONTRAST","GENERIC_AI_LOOK","UNREALISTIC_SKIN","ANATOMY_FAILURE","POOR_HIERARCHY"]})
        {
            Assert.False(PaidStarterArtworkReview.Valid(revise with{RejectionCodes=bad}));
            Assert.False(PaidStarterArtworkReview.ValidForRecording(revise with{RejectionCodes=bad}));
        }
        Assert.False(PaidStarterArtworkReview.Valid(pass with{RejectionCodes=["FLAT_LIGHTING"]}));
        Assert.False(PaidStarterArtworkReview.ValidForRecording(pass with{RejectionCodes=["FLAT_LIGHTING"]}));
    }

    [Fact]
    public void Reviews_stored_before_rejection_codes_round_trip_unchanged()
    {
        var run=Guid.Parse("11111111-1111-4111-8111-111111111111");
        var legacy=JsonSerializer.Serialize(new{RunId=run,OutputId="static_or_carousel_creative_1",ArtworkSha256=new string('a',64),
            Review=new{Decision="REVISE",Customization="PASS",QualityParity="FAIL",Originality="PASS",GeographicAuthenticity="PASS",CriticalDefect=false,Rationale="Flat."}});
        var parsed=JsonSerializer.Deserialize<PaidStarterArtworkReview.Evidence>(legacy)!;
        Assert.Null(parsed.Review.RejectionCodes);
        Assert.Equal(legacy,JsonSerializer.Serialize(parsed));
        var coded=parsed with{Review=parsed.Review with{RejectionCodes=["FLAT_LIGHTING"]}};
        var json=JsonSerializer.Serialize(coded);
        Assert.EndsWith("\"RejectionCodes\":[\"FLAT_LIGHTING\"]}}",json);
        Assert.Equal(json,JsonSerializer.Serialize(JsonSerializer.Deserialize<PaidStarterArtworkReview.Evidence>(json)));
    }

    [Fact]
    public void Worst_case_encoded_review_is_refused_before_the_audit_insert()
    {
        // System.Text.Json escapes non-ASCII and quotes, so 400 visible characters can exceed the 2000-character record.
        var review=new PaidStarterArtworkReview.Judgment("REVISE","PASS","PASS","PASS","FAIL",false,new string('ñ',400),["BRAND_DNA_VIOLATION"]);
        Assert.True(PaidStarterArtworkReview.ValidForRecording(review));
        var json=JsonSerializer.Serialize(new PaidStarterArtworkReview.Evidence(Guid.NewGuid(),"static_or_carousel_creative_1",new string('a',64),review));
        Assert.True(json.Length>PaidStarterArtworkReview.MaxDetailLength);
        var source=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"..","..","..","..","Bliss.Api","Controllers","StaffCreativeImageReservationController.cs"));
        Assert.Contains("detail.Length>PaidStarterArtworkReview.MaxDetailLength",source);
        Assert.Contains("ValidForRecording(request.ArtworkReview)",source);
    }
}
