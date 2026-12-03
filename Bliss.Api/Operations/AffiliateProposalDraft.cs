using System.Text.Json;
using Bliss.Domain.Entities;
namespace Bliss.Api.Operations;
// Private percentage-based affiliate draft; no network approval, contract,
// customer contact, tracked attribution or recognized commission revenue.
public static class AffiliateProposalDraft
{
    public const string Action="AFFILIATE_PARTNERSHIP_PROPOSAL_DRAFT";
    public sealed record Basis(Guid MatchId,Guid EvaluationId,Guid ReviewId,Guid OpportunityId,Guid CreatorId,
        Guid WorkspaceId,Guid ProgramId,Guid[] ProgramAccessIds,Guid[] NetworkAccessIds,Guid[] AffiliateNetworkIds,
        string Market,string Language,string CommissionType,decimal CommissionPercentage,string TermsEvidenceSha256);
    public sealed record Draft(string Model,Basis Basis,string Scope,string EvidenceSha256);
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private static bool Hash(string? value)=>value is {Length:64}&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Ids(Guid[]? ids)=>ids is {Length:>0 and <=32}&&ids.All(x=>x!=Guid.Empty)
        &&ids.Distinct().Count()==ids.Length&&ids.SequenceEqual(ids.OrderBy(x=>x));
    public static string? Canonical(Draft? draft)
    {
        if(draft is null||draft.Model!="AFFILIATE_PARTNERSHIP"||draft.Basis is null
            ||draft.Scope is not {Length:>0 and <=500}||string.IsNullOrWhiteSpace(draft.Scope)||draft.Scope.Any(char.IsControl)
            ||!Hash(draft.EvidenceSha256))return null;
        var b=draft.Basis;
        if(new[]{b.MatchId,b.EvaluationId,b.ReviewId,b.OpportunityId,b.CreatorId,b.WorkspaceId,b.ProgramId}.Any(x=>x==Guid.Empty)
            ||!Ids(b.ProgramAccessIds)||!Ids(b.NetworkAccessIds)||!Ids(b.AffiliateNetworkIds)
            ||b.NetworkAccessIds.Length!=b.AffiliateNetworkIds.Length
            ||b.Market is not {Length:2}||b.Market.Any(c=>c is <'A' or >'Z')
            ||b.Language is not {Length:>0 and <=64}||b.Language.Any(char.IsControl)
            ||b.CommissionType!="PERCENTAGE"||b.CommissionPercentage is not (>0 and <=100)
            ||!Hash(b.TermsEvidenceSha256))return null;
        var detail=JsonSerializer.Serialize(draft,Json);
        return detail.Length<=4000?detail:null;
    }
    public static Guid Id(string detail)=>StarterArtworkDelivery.StableId(Action,ControlledAiService.Hash(detail));
    public static bool Matches(WeddingPlannerAuditEvent row,Guid advertiserId,Guid workspaceId,string detail)=>
        row.Id==Id(detail)&&row.AdvertiserId==advertiserId&&row.WorkspaceId==workspaceId&&row.Action==Action
        &&row.ActorType=="OPERATOR"&&row.Outcome=="DRAFT_HELD"&&!string.IsNullOrWhiteSpace(row.ActorLabel)&&row.Detail==detail;
}
