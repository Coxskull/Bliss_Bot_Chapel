using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;
namespace Bliss.Tests.Api;
public sealed class CommercialProposalDraftTests
{
    private static CommercialProposalDraft.Basis Basis()=>new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
        Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),"RO","ro","EUR",149m,null,null);
    [Fact]
    public void Sponsored_and_hybrid_have_distinct_reviewed_terms_and_stable_draft_identity()
    {
        var b=Basis();var d=new CommercialProposalDraft.Draft("SPONSORED_PARTNERSHIP",b,"One reviewed advertising placement.",new string('a',64));
        var canonical=CommercialProposalDraft.Canonical(d);Assert.NotNull(canonical);
        Assert.Equal(CommercialProposalDraft.Id(canonical!),CommercialProposalDraft.Id(CommercialProposalDraft.Canonical(d)!));
        Assert.Null(CommercialProposalDraft.Canonical(d with{Model="HYBRID_PARTNERSHIP"}));
        var hybrid=d with{Model="HYBRID_PARTNERSHIP",Basis=b with{AffiliatePercentage=8m,AffiliateEvidenceSha256=new string('b',64)}};
        var second=CommercialProposalDraft.Canonical(hybrid);Assert.NotNull(second);
        Assert.NotEqual(CommercialProposalDraft.Id(canonical!),CommercialProposalDraft.Id(second!));
        Assert.Null(CommercialProposalDraft.Canonical(d with{Basis=b with{FixedAdvertisingFee=0}}));
        Assert.Null(CommercialProposalDraft.Canonical(d with{Basis=b with{Currency=""}}));
        Assert.Null(CommercialProposalDraft.Canonical(d with{Basis=b with{WorkspaceId=Guid.Empty}}));
    }
    [Fact]
    public void Proposal_action_uses_existing_staff_post_gate()
    {
        var path=new PathString("/api/internal/commercial-proposal");
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",path));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",path,staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",path,staffCreativePreparationEnabled:true));
    }
}
