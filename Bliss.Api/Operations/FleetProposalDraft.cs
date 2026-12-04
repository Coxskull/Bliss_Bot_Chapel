using System.Text.Json;
using Bliss.Domain.Entities;
namespace Bliss.Api.Operations;

// One private fleet proposal from an approved multi-creator Economics quote.
// No inventory reservation, contract, payment, outreach or revenue.
public static class FleetProposalDraft
{
    public const string Action="FLEET_PARTNERSHIP_PROPOSAL_DRAFT";
    // Column limit of WeddingPlannerAuditEvents.Detail where the held draft is stored.
    public const int MaxStoredDetailLength=2000;
    public sealed record Placement(Guid MatchId,Guid EvaluationId,Guid ReviewId,Guid CreatorId,
        Guid QuoteLineId,Guid InventorySlotId,decimal Amount);
    public sealed record Basis(Guid OpportunityId,Guid WorkspaceId,Guid QuoteId,Guid QuoteVersionId,
        Guid QuoteApprovalId,string Market,string Language,string Currency,decimal PackageAmount,Placement[] Placements);
    public sealed record Draft(string Model,Basis Basis,string Scope,string EvidenceSha256,string PlanEvidenceSha256);
    public static string? Canonical(Draft? d)
    {
        if(d is null||d.Model!="FLEET_PARTNERSHIP"||d.Basis is null
            ||d.Scope is not {Length:>0 and <=500}||string.IsNullOrWhiteSpace(d.Scope)||d.Scope.Any(char.IsControl)
            ||!CreatorCompensationProposal.ValidDocumentHash(d.EvidenceSha256)
            ||!CreatorCompensationProposal.ValidDocumentHash(d.PlanEvidenceSha256))return null;
        var b=d.Basis;
        if(new[]{b.OpportunityId,b.WorkspaceId,b.QuoteId,b.QuoteVersionId,b.QuoteApprovalId}.Any(x=>x==Guid.Empty)
            ||b.Market is not {Length:2}||b.Market.Any(c=>c is <'A' or >'Z')
            ||b.Currency is not {Length:3}||b.Currency.Any(c=>c is <'A' or >'Z')
            ||b.Language is not {Length:>0 and <=64}||string.IsNullOrWhiteSpace(b.Language)||b.Language.Any(char.IsControl)
            ||b.PackageAmount<=0||b.Placements is not {Length:>=2 and <=10})return null;
        if(b.Placements.Any(p=>p is null||p.Amount<=0
            ||new[]{p.MatchId,p.EvaluationId,p.ReviewId,p.CreatorId,p.QuoteLineId,p.InventorySlotId}.Any(x=>x==Guid.Empty)))return null;
        var ps=b.Placements;
        if(ps.Select(p=>p.CreatorId).Distinct().Count()!=ps.Length||ps.Select(p=>p.MatchId).Distinct().Count()!=ps.Length
            ||ps.Select(p=>p.QuoteLineId).Distinct().Count()!=ps.Length||ps.Select(p=>p.InventorySlotId).Distinct().Count()!=ps.Length
            ||!ps.Select(p=>p.QuoteLineId).SequenceEqual(ps.Select(p=>p.QuoteLineId).OrderBy(x=>x)))return null;
        try{if(ps.Sum(p=>p.Amount)!=b.PackageAmount)return null;}catch(OverflowException){return null;}
        var detail=JsonSerializer.Serialize(d,new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return detail.Length<=8192?detail:null;
    }
    public static Guid Id(string detail)=>StarterArtworkDelivery.StableId(Action,ControlledAiService.Hash(detail));
    public static bool Matches(WeddingPlannerAuditEvent row,Guid advertiserId,Guid workspaceId,string detail)=>
        row.Id==Id(detail)&&row.AdvertiserId==advertiserId&&row.WorkspaceId==workspaceId&&row.Action==Action
        &&row.ActorType=="OPERATOR"&&row.Outcome=="DRAFT_HELD"&&!string.IsNullOrWhiteSpace(row.ActorLabel)&&row.Detail==detail;
}
