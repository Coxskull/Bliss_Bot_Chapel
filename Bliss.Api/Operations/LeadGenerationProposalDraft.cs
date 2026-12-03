using System.Text.Json;
using Bliss.Domain.Entities;
namespace Bliss.Api.Operations;

// A reviewed private commercial draft, not a lead collection authorization,
// an advertiser agreement, an invoice, an attribution event or revenue.
public static class LeadGenerationProposalDraft
{
    public const string Action="LEAD_GENERATION_PARTNERSHIP_PROPOSAL_DRAFT";
    public sealed record Basis(Guid MatchId,Guid EvaluationId,Guid ReviewId,Guid OpportunityId,
        Guid CreatorId,Guid WorkspaceId,Guid ProgramId,string Market,string Language);
    public sealed record Terms(string PayableLeadDefinition,decimal Rate,string Currency,
        string AttributionTerms,string CollectionMethod,string DefinitionEvidenceSha256,
        string RateAttributionEvidenceSha256,string CollectionPermissionEvidenceSha256);
    public sealed record Draft(string Model,Basis Basis,Terms Terms,string Scope,string EvidenceSha256);
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private static bool Hash(string? value)=>value is {Length:64}&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Bounded(string? value,int max)=>value is not null&&value.Length<=max
        &&!string.IsNullOrWhiteSpace(value)&&value==value.Trim()&&!value.Any(char.IsControl);
    public static string? Canonical(Draft? draft)
    {
        if(draft is null||draft.Model!="LEAD_GENERATION_PARTNERSHIP"||draft.Basis is null||draft.Terms is null
            ||!Bounded(draft.Scope,500)||!Hash(draft.EvidenceSha256))return null;
        var b=draft.Basis;var t=draft.Terms;
        if(new[]{b.MatchId,b.EvaluationId,b.ReviewId,b.OpportunityId,b.CreatorId,b.WorkspaceId,b.ProgramId}.Any(x=>x==Guid.Empty)
            ||b.Market is not {Length:2}||b.Market.Any(c=>c is <'A' or >'Z')||!Bounded(b.Language,64)
            ||!Bounded(t.PayableLeadDefinition,500)||!Bounded(t.AttributionTerms,500)||!Bounded(t.CollectionMethod,500)
            ||t.Rate<=0m||t.Currency is not {Length:3}||t.Currency.Any(c=>c is <'A' or >'Z')
            ||!Hash(t.DefinitionEvidenceSha256)||!Hash(t.RateAttributionEvidenceSha256)
            ||!Hash(t.CollectionPermissionEvidenceSha256))return null;
        var detail=JsonSerializer.Serialize(draft,Json);
        return detail.Length<=4000?detail:null;
    }
    public static Guid Id(string detail)=>StarterArtworkDelivery.StableId(Action,ControlledAiService.Hash(detail));
    public static bool Matches(WeddingPlannerAuditEvent row,Guid advertiserId,Guid workspaceId,string detail)=>
        row.Id==Id(detail)&&row.AdvertiserId==advertiserId&&row.WorkspaceId==workspaceId&&row.Action==Action
        &&row.ActorType=="OPERATOR"&&row.Outcome=="DRAFT_HELD"&&!string.IsNullOrWhiteSpace(row.ActorLabel)&&row.Detail==detail;
}
