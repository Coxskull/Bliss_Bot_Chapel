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
    public void Approved_economics_quote_advances_sponsored_and_hybrid_triage_only()
    {
        var basis=new CommercialMarriageAssessment.Basis(true,true,true,true,true,true,true,8m,null,"PERCENTAGE","RO","ro",
            ApprovedPlacementQuoteAvailable:true,ApprovedPackageQuoteAvailable:true);
        var models=CommercialMarriageAssessment.Assess(basis);
        Assert.Equal("PROPOSAL_RESEARCH_CANDIDATE",models[1].Status);
        Assert.DoesNotContain("INDEPENDENT_FIXED_ADVERTISING_FEE",models[1].MissingEvidence);
        Assert.Contains("COMMERCIAL_SCOPE_AND_EVIDENCE_REVIEW",models[1].MissingEvidence);
        Assert.Equal("PROPOSAL_RESEARCH_CANDIDATE",models[2].Status);
        Assert.Contains("CURRENT_PROGRAM_TERMS_AND_ATTRIBUTION_REVIEW",models[2].MissingEvidence);
        Assert.Equal("EVIDENCE_REQUIRED",models[3].Status);
        Assert.Equal("EVIDENCE_REQUIRED",models[4].Status);
        Assert.DoesNotContain("ECONOMICS_PACKAGE_QUOTE",models[4].MissingEvidence);
        Assert.Contains("MULTIPLE_COMPATIBLE_CREATORS",models[4].MissingEvidence);
        // Hybrid still needs reviewed percentage affiliate terms; a quote never substitutes.
        var noAffiliate=CommercialMarriageAssessment.Assess(basis with{ProgramAccessRecorded=false});
        Assert.Equal("PROPOSAL_RESEARCH_CANDIDATE",noAffiliate[1].Status);
        Assert.Equal("EVIDENCE_REQUIRED",noAffiliate[2].Status);
        // A quote never overrides missing match approval or verification.
        Assert.All(CommercialMarriageAssessment.Assess(basis with{CurrentMatchApproved=false}),x=>Assert.Equal("EVIDENCE_REQUIRED",x.Status));
        Assert.All(CommercialMarriageAssessment.Assess(basis with{CreatorVerified=false}),x=>Assert.Equal("EVIDENCE_REQUIRED",x.Status));
    }
    [Fact]
    public void Read_route_offers_only_quotes_the_proposal_posts_accept()
    {
        // Single and fleet proposal POSTs both require the newest approval
        // decision to approve the exact current version and the quoted slot to
        // belong to the quoted creator/content. The read route must not offer a
        // quote the POST would reject with 409.
        var source=File.ReadAllText(Path.Combine(Phase20ProductionPostureEvaluatorTests.RepoRoot(),
            "Bliss.Api","Controllers","StaffCommercialOpportunityController.cs"));
        const string latestApproval=".Take(1).Any(a=>a.QuoteVersionId==x.v.Id&&a.Decision==\"APPROVED\")";
        Assert.Equal(2,source.Split(latestApproval).Length-1);
        Assert.Contains("l.RateRecommendation.AdInventorySlot.ContentItem.CreatorId==l.RateRecommendation.CreatorId",source);
        Assert.Contains("x.l.RateRecommendation.AdInventorySlot.ContentItemId==x.l.RateRecommendation.ContentItemId",source);
        Assert.Contains("l.RateRecommendation.AdInventorySlot.ContentItemId==l.RateRecommendation.ContentItemId",source);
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
