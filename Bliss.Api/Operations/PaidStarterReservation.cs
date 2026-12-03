using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Bliss.Domain.Entities;
using Bliss.Domain.WeddingPlanner;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Uses the existing serializable order transaction and shared AI ledger. A
// HELD_PAID_STARTER row cannot be selected by the current QUEUED-only worker.
public static class PaidStarterReservation
{
    public const string Held="HELD_PAID_STARTER";
    public const string Prefix="starter-paid:";
    public static string Key(Guid offer,Guid reconciliation,string output) =>
        Prefix+StaffCreativeImageReservationController.PaidStarterPreparationKey(offer,reconciliation,output);
    public static bool Capacity(ControlledAiOptions options,int calls,decimal daily,decimal total) =>
        options.Enabled && options.ImageReservationUsd>0 && decimal.Round(options.ImageReservationUsd,6)==options.ImageReservationUsd
        && calls<options.MaxCallsPerDay && daily+options.ImageReservationUsd<=options.DailyBudgetUsd
        && total+options.ImageReservationUsd<=options.TotalBudgetUsd;
    public static async Task<(ControlledAiRun Run,bool Replay)> Reserve(BlissDbContext db,ControlledAiOptions options,
        StarterServiceOffer.Accepted accepted,CampaignImageAuthorization.Grant grant,Guid briefId,Guid reconciliationId,
        string output,string actor,CancellationToken ct)
    {
        if(db.Database.CurrentTransaction is null||briefId==Guid.Empty||reconciliationId==Guid.Empty
            ||output is not ("static_or_carousel_creative_1" or "static_or_carousel_creative_2")
            ||string.IsNullOrWhiteSpace(actor)||actor.Length>128)throw new WeddingPlannerConflictException("Exact paid artwork reservation required.");
        var key=Key(accepted.VersionId,reconciliationId,output);
        var snapshot=JsonSerializer.Serialize(new{offerId=accepted.VersionId,reconciliationId,outputId=output,revisionRound=0,
            campaignId=grant.CampaignId,campaignDigest=grant.CampaignDigest,briefId,recipeSha256=grant.RecipeDigest,
            productionRecipe=grant.Recipe,consentReceiptId=grant.ReceiptId,staffIntakeReviewed=true});
        if(snapshot.Length>24000||CampaignImageAuthorization.ProviderInput(snapshot,grant) is null)
            throw new WeddingPlannerConflictException("Exact bounded recipe required.");
        var fingerprint=ControlledAiService.Hash(snapshot);
        var existing=await db.ControlledAiRuns.AsNoTracking().SingleOrDefaultAsync(x=>x.WorkspaceId==accepted.WorkspaceId&&x.IdempotencyKey==key,ct);
        if(existing is not null)
        {
            if(existing.Kind!="IMAGE"||existing.Model!=AdvertiserCampaignDraftsController.PaidStarterConsentModel
                ||existing.BriefId!=briefId||existing.RequestSha256!=fingerprint||existing.InputSha256!=fingerprint
                ||ControlledAiService.Hash(existing.InputSnapshotJson)!=fingerprint)
                throw new WeddingPlannerConflictException("Reservation key already bound to different input.");
            return(existing,true);
        }
        if(await db.ControlledAiRuns.AnyAsync(x=>x.CostStatus=="OVER_RESERVATION"
            ||(x.Model==AdvertiserCampaignDraftsController.PaidStarterConsentModel&&x.Status!="HELD_PAID_STARTER"&&x.CostStatus!="PROVIDER_REPORTED"&&x.CostStatus!=PaidStarterCostReconciliation.Reconciled)
            ||(options.ImagePilotEnabled&&x.Kind=="IMAGE"&&x.Model=="gpt-image-2.5-flare"
                &&x.Status!="QUEUED"&&x.Status!="RUNNING"&&x.CostStatus!="PROVIDER_REPORTED"),ct))
            throw new AiQuotaException("Unresolved paid artwork billing.");
        var day=DateTime.UtcNow.Date;
        var daily=await db.ControlledAiDailyUsage.SingleOrDefaultAsync(x=>x.Day==day,ct);
        var ledger=await db.ControlledAiBudgetLedgers.SingleOrDefaultAsync(x=>x.Id==1,ct);
        if(!Capacity(options,daily?.Calls??0,daily?.ReservedUsd??0,ledger?.ReservedUsd??0))
            throw new AiQuotaException("Configured budget capacity unavailable.");
        if(daily is null){daily=new ControlledAiDailyUsage{Day=day};db.Add(daily);}
        if(ledger is null){ledger=new ControlledAiBudgetLedger();db.Add(ledger);}
        daily.Calls++;daily.ReservedUsd+=options.ImageReservationUsd;daily.Revision++;
        ledger.Calls++;ledger.ReservedUsd+=options.ImageReservationUsd;ledger.Revision++;
        var run=new ControlledAiRun{Id=Guid.NewGuid(),WorkspaceId=accepted.WorkspaceId,BriefId=briefId,
            Kind="IMAGE",Status=Held,Provider="OpenAI",Model=AdvertiserCampaignDraftsController.PaidStarterConsentModel,
            InputSnapshotJson=snapshot,InputSha256=fingerprint,RequestSha256=fingerprint,
            // No executable provider configuration is granted at reservation time.
            ExecutionConfigSha256=ControlledAiService.Hash("PAID_STARTER_HELD_NO_DISPATCH"),
            IdempotencyKey=key,ActorLabel=actor,ReservedUsd=options.ImageReservationUsd,CreatedAt=DateTime.UtcNow};
        db.Add(run);db.Add(new ControlledAiEvent{Id=Guid.NewGuid(),RunId=run.Id,Action=Held,ActorLabel=actor,CreatedAt=run.CreatedAt});
        db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent{Id=Guid.NewGuid(),AdvertiserId=accepted.AdvertiserId,
            WorkspaceId=accepted.WorkspaceId,Action="STARTER_PAID_ARTWORK_RESERVED",ActorType="OPERATOR",ActorLabel=actor,
            Outcome="RESERVED_HELD",Detail=$"{run.Id:N}:{accepted.VersionId:N}:{reconciliationId:N}:{output}",OccurredAt=run.CreatedAt});
        await db.SaveChangesAsync(ct);return(run,false);
    }
}
