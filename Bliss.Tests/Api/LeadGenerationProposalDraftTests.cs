using Bliss.Api.Operations;
namespace Bliss.Tests.Api;
public sealed class LeadGenerationProposalDraftTests
{
    private static LeadGenerationProposalDraft.Draft Draft()=>new("LEAD_GENERATION_PARTNERSHIP",
        new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),"RO","ro"),
        new("Fictional agreed qualifying event",10m,"EUR","Fictional reviewed attribution terms",
            "Fictional permission-bound collection method",new string('a',64),new string('b',64),new string('c',64)),
        "Private fictional lead proposal",new string('d',64));
    [Fact] public void Draft_requires_explicit_reviewed_terms_and_does_not_substitute_affiliate_fees(){
        var d=Draft();var canonical=LeadGenerationProposalDraft.Canonical(d);Assert.NotNull(canonical);
        Assert.Equal(LeadGenerationProposalDraft.Id(canonical!),LeadGenerationProposalDraft.Id(LeadGenerationProposalDraft.Canonical(d)!));
        Assert.NotEqual(LeadGenerationProposalDraft.Id(canonical!),LeadGenerationProposalDraft.Id(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{Rate=11m}})!));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Model="AFFILIATE_PARTNERSHIP"}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{Rate=0m}}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{Currency=""}}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{PayableLeadDefinition=""}}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{AttributionTerms=""}}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{CollectionMethod=""}}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{CollectionPermissionEvidenceSha256="bad"}}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{DefinitionEvidenceSha256="bad"}}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Terms=d.Terms with{RateAttributionEvidenceSha256="bad"}}));
        Assert.Null(LeadGenerationProposalDraft.Canonical(d with{Basis=d.Basis with{MatchId=Guid.Empty}}));
    }
}
