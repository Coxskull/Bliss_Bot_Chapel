using System.Text.Json;
using Bliss.Domain.Entities;

namespace Bliss.Api.Operations;

// Operator-reviewed external provider billing, distinct from a provider API
// reported amount. The original reservation is retained in the usage ledger.
public static class PaidStarterCostReconciliation
{
    public const string Action="STARTER_PAID_COST_RECONCILED";
    public const string Reconciled="EXTERNAL_RECONCILED";
    public const string Over="OVER_RESERVATION";
    public sealed record Input(string ProviderRequestId,decimal? ActualUsd,string Currency,string EvidenceSha256,bool ExactRequestChargeReviewed);
    private sealed record Record(Guid RunId,string InputSha256,string ProviderRequestId,decimal ActualUsd,
        decimal ReservedUsd,string Currency,string EvidenceSha256);
    public static Guid Id(Guid runId)=>StarterArtworkDelivery.StableId(Action,runId.ToString("N"));
    public static string? Detail(ControlledAiRun run,Input? input)
    {
        if(PaidStarterExecution.Parse(run) is null||run.Status is not ("SUCCEEDED_PENDING_REVIEW" or "UNKNOWN")
            ||run.StartedAt is null||run.FinishedAt is null||run.FinishedAt<run.StartedAt
            ||input is null||!input.ExactRequestChargeReviewed||input.Currency!="USD"
            ||input.ActualUsd is not decimal amount||amount<0||amount>1000000m||decimal.Round(amount,6)!=amount
            ||!CreatorCompensationProposal.ValidDocumentHash(input.EvidenceSha256)
            ||string.IsNullOrWhiteSpace(run.ProviderRequestId)||run.ProviderRequestId!=input.ProviderRequestId
            ||run.ProviderRequestId.Length>200||run.ProviderRequestId.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('_' or '-')))return null;
        return JsonSerializer.Serialize(new Record(run.Id,run.InputSha256,run.ProviderRequestId,amount,run.ReservedUsd,"USD",input.EvidenceSha256));
    }
    public static string Status(decimal amount,decimal reserve)=>amount>reserve?Over:Reconciled;
    public static bool Matches(WeddingPlannerAuditEvent row,StarterServiceOffer.Accepted accepted,ControlledAiRun run,Input input)=>
        row.Id==Id(run.Id)&&row.AdvertiserId==accepted.AdvertiserId&&row.WorkspaceId==accepted.WorkspaceId
        &&row.Action==Action&&row.ActorType=="OPERATOR"&&!string.IsNullOrWhiteSpace(row.ActorLabel)
        &&row.Outcome==Status(input.ActualUsd!.Value,run.ReservedUsd)&&row.Detail==Detail(run,input)
        &&row.Detail is not null&&run.ActualUsd==input.ActualUsd&&run.CostStatus==row.Outcome;
}
