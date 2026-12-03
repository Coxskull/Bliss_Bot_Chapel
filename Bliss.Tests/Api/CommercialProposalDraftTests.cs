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

    [Fact]
    public void Saved_draft_readback_requires_exact_scope_identity_and_canonical_evidence()
    {
        var b=Basis();var d=new CommercialProposalDraft.Draft("SPONSORED_PARTNERSHIP",b,"One reviewed advertising placement.",new string('a',64));
        var canonical=CommercialProposalDraft.Canonical(d)!;
        var advertiser=Guid.NewGuid();
        var row=new Bliss.Domain.Entities.WeddingPlannerAuditEvent{Id=CommercialProposalDraft.Id(canonical),AdvertiserId=advertiser,WorkspaceId=b.WorkspaceId,Action=CommercialProposalDraft.Action,ActorType="OPERATOR",ActorLabel="staff",Outcome="DRAFT_HELD",Detail=canonical,OccurredAt=DateTime.UtcNow};
        var saved=Bliss.Api.Controllers.StaffCommercialDraftReadbackController.ReadDraft(row,advertiser,b.WorkspaceId);
        Assert.NotNull(saved);
        Assert.Equal(row.Id,saved.ProposalId);
        Assert.Equal("SPONSORED_PARTNERSHIP",saved.Proposal.GetProperty("model").GetString());
        Assert.Null(Bliss.Api.Controllers.StaffCommercialDraftReadbackController.ReadDraft(row,Guid.NewGuid(),b.WorkspaceId));
        Assert.Null(Bliss.Api.Controllers.StaffCommercialDraftReadbackController.ReadDraft(row,advertiser,Guid.NewGuid()));
        row.Detail=canonical+" ";
        Assert.Null(Bliss.Api.Controllers.StaffCommercialDraftReadbackController.ReadDraft(row,advertiser,b.WorkspaceId));
        row.Detail=canonical;row.Outcome="APPROVED";
        Assert.Null(Bliss.Api.Controllers.StaffCommercialDraftReadbackController.ReadDraft(row,advertiser,b.WorkspaceId));
    }
    [Fact]
    public void Saved_proposal_gate_is_staff_read_only()
    {
        var path=new PathString("/api/internal/commercial-proposal/drafts");
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",path));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET",path,staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",path,staffCreativePreparationEnabled:true));
    }
}
