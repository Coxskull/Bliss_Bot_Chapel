using Bliss.Api.Operations;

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
}
