using Bliss.Api.Operations;
namespace Bliss.Tests.Api;
public sealed class AffiliateProposalDraftTests
{
    private static Guid[] Ids(int count)=>Enumerable.Range(1,count).Select(_=>Guid.NewGuid()).OrderBy(x=>x).ToArray();
    private static AffiliateProposalDraft.Draft Draft()=>new("AFFILIATE_PARTNERSHIP",
        new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            Ids(2),Ids(1),Ids(1),"RO","ro","PERCENTAGE",12.5m,new string('a',64)),
        "Affiliate promotion with exact approved attribution terms.",new string('b',64));
    [Fact] public void Canonical_requires_percentage_terms_and_current_access_evidence(){
        var d=Draft();var canonical=AffiliateProposalDraft.Canonical(d);Assert.NotNull(canonical);
        Assert.Equal(AffiliateProposalDraft.Id(canonical!),AffiliateProposalDraft.Id(canonical!));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{Model="HYBRID_PARTNERSHIP"}));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{Basis=d.Basis with{CommissionPercentage=0}}));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{Basis=d.Basis with{CommissionPercentage=101}}));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{Basis=d.Basis with{CommissionType="FIXED"}}));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{Basis=d.Basis with{ProgramAccessIds=[]}}));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{Basis=d.Basis with{NetworkAccessIds=[Guid.Empty]}}));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{EvidenceSha256="bad"}));
    }
    [Fact] public void Canonical_requires_sorted_distinct_access_ids(){
        var d=Draft();var ids=Ids(2);
        Assert.NotNull(AffiliateProposalDraft.Canonical(d with{Basis=d.Basis with{ProgramAccessIds=ids}}));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{Basis=d.Basis with{ProgramAccessIds=[ids[1],ids[0]]}}));
        Assert.Null(AffiliateProposalDraft.Canonical(d with{Basis=d.Basis with{ProgramAccessIds=[ids[0],ids[0]]}}));
    }
}
