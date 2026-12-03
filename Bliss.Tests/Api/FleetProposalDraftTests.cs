using Bliss.Api.Operations;
namespace Bliss.Tests.Api;
public sealed class FleetProposalDraftTests
{
    private static FleetProposalDraft.Placement Placement(decimal amount)=>new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),amount);
    private static FleetProposalDraft.Draft Draft(){
        var placements=new[]{Placement(100m),Placement(200m)}.OrderBy(x=>x.QuoteLineId).ToArray();
        return new("FLEET_PARTNERSHIP",new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            "RO","ro","EUR",300m,placements),"Fictional multi-creator plan",new string('a',64),new string('b',64));
    }
    [Fact] public void Fleet_requires_reconciled_quote_and_distinct_current_placements(){
        var d=Draft();var canonical=FleetProposalDraft.Canonical(d);Assert.NotNull(canonical);
        Assert.Equal(FleetProposalDraft.Id(canonical!),FleetProposalDraft.Id(FleetProposalDraft.Canonical(d)!));
        var b=d.Basis;var p=b.Placements[0];var q=b.Placements[1];
        Assert.Null(FleetProposalDraft.Canonical(d with{Basis=b with{PackageAmount=301m}}));
        Assert.Null(FleetProposalDraft.Canonical(d with{Basis=b with{Placements=[p]}}));
        Assert.Null(FleetProposalDraft.Canonical(d with{Basis=b with{Placements=[p,q with{CreatorId=p.CreatorId}]}}));
        Assert.Null(FleetProposalDraft.Canonical(d with{Basis=b with{Placements=[p,q with{InventorySlotId=p.InventorySlotId}]}}));
        Assert.Null(FleetProposalDraft.Canonical(d with{Basis=b with{Placements=[p,q with{MatchId=p.MatchId}]}}));
        Assert.Null(FleetProposalDraft.Canonical(d with{Basis=b with{Placements=[q,p]}}));
        Assert.Null(FleetProposalDraft.Canonical(d with{Basis=b with{Placements=[p,q with{ReviewId=Guid.Empty}]}}));
        Assert.Null(FleetProposalDraft.Canonical(d with{PlanEvidenceSha256="bad"}));
        Assert.Null(FleetProposalDraft.Canonical(d with{Model="HYBRID_PARTNERSHIP"}));
        Assert.Null(FleetProposalDraft.Canonical(d with{Basis=b with{Currency=""}}));
    }
}
