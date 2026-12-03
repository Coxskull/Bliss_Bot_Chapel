using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;
namespace Bliss.Tests.Api;
public sealed class CommercialMarriageAssessmentTests
{
    [Fact]
    public void All_five_models_keep_affiliate_terms_separate_from_sponsorship()
    {
        var basis=new CommercialMarriageAssessment.Basis(true,true,true,true,true,true,true,8m,null,"PERCENTAGE","RO","ro");
        var models=CommercialMarriageAssessment.Assess(basis);
        Assert.Equal(5,models.Length);
        Assert.Equal("PROPOSAL_RESEARCH_CANDIDATE",models[0].Status);
        Assert.Contains("CURRENT_PROGRAM_TERMS_AND_ATTRIBUTION_REVIEW",models[0].MissingEvidence);
        Assert.Contains("INDEPENDENT_FIXED_ADVERTISING_FEE",models[1].MissingEvidence);
        Assert.Contains("INDEPENDENT_FIXED_ADVERTISING_FEE",models[2].MissingEvidence);
        Assert.Contains("VERIFIED_PAYABLE_LEAD_DEFINITION",models[3].MissingEvidence);
        Assert.Contains("MULTIPLE_COMPATIBLE_CREATORS",models[4].MissingEvidence);
        Assert.All(CommercialMarriageAssessment.Assess(basis with{CurrentMatchApproved=false}),x=>Assert.Equal("EVIDENCE_REQUIRED",x.Status));
        Assert.All(CommercialMarriageAssessment.Assess(basis with{CreatorVerified=false}),x=>Assert.Contains("VERIFIED_CREATOR",x.MissingEvidence));
        Assert.Equal("EVIDENCE_REQUIRED",CommercialMarriageAssessment.Assess(basis with{ProgramAccessRecorded=false})[0].Status);
        var fixedFee=CommercialMarriageAssessment.Assess(basis with{CommissionPercentage=null,AffiliateFixedFee=20m,CommissionType="FIXED"})[0];
        Assert.Equal("EVIDENCE_REQUIRED",fixedFee.Status);
        Assert.Contains("FIXED_FEE_CURRENCY_AND_TAX_BASIS",fixedFee.MissingEvidence);
        Assert.Equal("EVIDENCE_REQUIRED",CommercialMarriageAssessment.Assess(basis with{AffiliateFixedFee=20m})[0].Status);
    }
    [Fact]
    public void Read_route_is_existing_staff_lane_only()
    {
        var path=new PathString("/api/internal/commercial-opportunities");
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",path));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET",path,staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",path,staffCreativePreparationEnabled:true));
        var affiliatePath=new PathString("/api/internal/commercial-proposal/affiliate");
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",affiliatePath));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",affiliatePath,staffCreativePreparationEnabled:true));
        var renderAuthorization=new PathString("/api/internal/starter-video/render-authorization");
        var renderDispatch=new PathString("/api/internal/starter-video/render-dispatch");
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",renderAuthorization));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",renderDispatch));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",renderAuthorization,staffCreativePreparationEnabled:true));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",renderDispatch,staffCreativePreparationEnabled:true));
    }
}
