using System.Text.Json;
using Bliss.Domain.Entities;

namespace Bliss.Api.Operations;

// A private commercial draft derived from the existing quote ledger.
// No customer communication, acceptance, booking, revenue or payment.
public static class CommercialProposalDraft
{
    public const string Action="COMMERCIAL_PROPOSAL_DRAFT";
    public sealed record Basis(Guid MatchId,Guid EvaluationId,Guid ReviewId,Guid OpportunityId,Guid CreatorId,
        Guid WorkspaceId,Guid QuoteId,Guid QuoteVersionId,Guid QuoteApprovalId,Guid QuoteLineId,Guid InventorySlotId,
        string Market,string Language,string Currency,decimal FixedAdvertisingFee,decimal? AffiliatePercentage,string? AffiliateEvidenceSha256);
    public sealed record Draft(string Model,Basis Basis,string Scope,string EvidenceSha256);
    public static Guid Id(string detail)=>StarterArtworkDelivery.StableId(Action,ControlledAiService.Hash(detail));
    public static string? Canonical(Draft? draft)
    {
        if(draft is null||draft.Model is not ("SPONSORED_PARTNERSHIP" or "HYBRID_PARTNERSHIP")||draft.Basis is null
            ||draft.Scope is not {Length:>0 and <=500}||string.IsNullOrWhiteSpace(draft.Scope)||draft.Scope.Any(char.IsControl)
            ||!CreatorCompensationProposal.ValidDocumentHash(draft.EvidenceSha256))return null;
        var b=draft.Basis;
        if(new[]{b.MatchId,b.EvaluationId,b.ReviewId,b.OpportunityId,b.CreatorId,b.WorkspaceId,b.QuoteId,
            b.QuoteVersionId,b.QuoteApprovalId,b.QuoteLineId,b.InventorySlotId}.Any(x=>x==Guid.Empty)
            ||b.Currency is not {Length:3}||b.Currency.Any(c=>c is <'A' or >'Z')
            ||b.Market is not {Length:2}||b.Market.Any(c=>c is <'A' or >'Z')
            ||string.IsNullOrWhiteSpace(b.Language)||b.Language.Length>64||b.FixedAdvertisingFee<=0)return null;
        if(draft.Model=="HYBRID_PARTNERSHIP"){
            if(b.AffiliatePercentage is not (>0 and <=100)||!CreatorCompensationProposal.ValidDocumentHash(b.AffiliateEvidenceSha256))return null;
        }else if(b.AffiliatePercentage.HasValue||b.AffiliateEvidenceSha256 is not null)return null;
        var detail=JsonSerializer.Serialize(draft,new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return detail.Length<=2000?detail:null;
    }
    public static bool Matches(WeddingPlannerAuditEvent row,Guid advertiserId,Guid workspaceId,string detail)=>
        row.Id==Id(detail)&&row.AdvertiserId==advertiserId&&row.WorkspaceId==workspaceId&&row.Action==Action
        &&row.ActorType=="OPERATOR"&&row.Outcome=="DRAFT_HELD"&&!string.IsNullOrWhiteSpace(row.ActorLabel)&&row.Detail==detail;
}
