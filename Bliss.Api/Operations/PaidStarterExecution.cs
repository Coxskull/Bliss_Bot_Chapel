using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Reuse the existing hosted worker, exact restricted-run pin and AI ledger.
// The paid lane has distinct states so the legacy queue never claims it.
public sealed class PaidStarterExecution(BlissDbContext db,BlissRuntimeOptions runtime,
    BlissAuthenticationOptions auth,IControlledAiProvider provider,StarterLivePaymentReadback stripe)
{
    public const string Running="RUNNING_PAID_STARTER";
    private static long nextPreflightTicks,nextRecoveryTicks;
    private static bool PreflightDue()
    {
        var now=DateTime.UtcNow.Ticks;var next=Interlocked.Read(ref nextPreflightTicks);
        return now>=next&&Interlocked.CompareExchange(ref nextPreflightTicks,now+TimeSpan.FromSeconds(30).Ticks,next)==next;
    }
    // RevisionRound 1 is the one bounded correction retry (Task 5): bound to the rejected original run and the hashed,
    // code-owned correction lines derived from that original's recorded QA. Round 0 is the unchanged original.
    public sealed record OrderBinding(Guid OfferId,Guid ReconciliationId,Guid CampaignId,string CampaignDigest,
        Guid BriefId,string OutputId,Guid ConsentReceiptId,string RecipeDigest,string Recipe,
        int RevisionRound=0,Guid? RetryOfRunId=null,string? CorrectionPlanSha256=null,string[]? CorrectionLines=null);
    private sealed record Readback(OrderBinding Binding,StarterStripeReceipt Receipt,string ProviderInput);

    public static OrderBinding? Parse(ControlledAiRun run)
    {
        if(run.Kind!="IMAGE"||run.Provider!="OpenAI"||run.Model!=ConfiguredControlledAiProvider.PaidStarterModel
            ||!run.IdempotencyKey.StartsWith(PaidStarterReservation.Prefix,StringComparison.Ordinal)
            ||run.InputSnapshotJson.Length>24000||ControlledAiService.Hash(run.InputSnapshotJson)!=run.InputSha256
            ||run.RequestSha256!=run.InputSha256||run.ReservedUsd<=0)return null;
        try
        {
            using var doc=JsonDocument.Parse(run.InputSnapshotJson);var x=doc.RootElement;
            if(x.ValueKind!=JsonValueKind.Object)return null;
            var round=x.GetProperty("revisionRound").GetInt32();
            if(!(round==0&&x.EnumerateObject().Count()==11||round==1&&x.EnumerateObject().Count()==14)
                ||!x.GetProperty("staffIntakeReviewed").GetBoolean())return null;
            Guid? retryOf=null;string? planSha=null;string[]? lines=null;
            if(round==1){
                retryOf=x.GetProperty("retryOfRunId").GetGuid();planSha=x.GetProperty("correctionPlanSha256").GetString();
                var arr=x.GetProperty("correctionLines");
                if(retryOf==Guid.Empty||retryOf==run.Id||!CreatorCompensationProposal.ValidDocumentHash(planSha)
                    ||arr.ValueKind!=JsonValueKind.Array||arr.GetArrayLength() is <1 or >PaidStarterCorrectionPlan.MaxLines)return null;
                lines=arr.EnumerateArray().Select(l=>l.GetString()!).ToArray();
                // Only fixed code-owned lines, never free text, each once.
                if(lines.Any(l=>!PaidStarterCorrectionPlan.AllowedLines.Contains(l))||lines.Distinct(StringComparer.Ordinal).Count()!=lines.Length)return null;
            }
            var b=new OrderBinding(x.GetProperty("offerId").GetGuid(),x.GetProperty("reconciliationId").GetGuid(),
                x.GetProperty("campaignId").GetGuid(),x.GetProperty("campaignDigest").GetString()!,x.GetProperty("briefId").GetGuid(),
                x.GetProperty("outputId").GetString()!,x.GetProperty("consentReceiptId").GetGuid(),
                x.GetProperty("recipeSha256").GetString()!,x.GetProperty("productionRecipe").GetString()!,round,retryOf,planSha,lines);
            if(b.OfferId==Guid.Empty||b.ReconciliationId==Guid.Empty||b.CampaignId==Guid.Empty||b.ConsentReceiptId==Guid.Empty
                ||b.BriefId==Guid.Empty||b.BriefId!=run.BriefId||b.OutputId is not ("static_or_carousel_creative_1" or "static_or_carousel_creative_2")
                ||string.IsNullOrWhiteSpace(b.Recipe)||ControlledAiService.Hash(b.Recipe)!=b.RecipeDigest
                ||run.IdempotencyKey!=(round==0?PaidStarterReservation.Key(b.OfferId,b.ReconciliationId,b.OutputId)
                    :PaidStarterReservation.RetryKey(b.OfferId,b.ReconciliationId,b.OutputId)))return null;
            return b;
        }
        catch(Exception e) when(e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException){return null;}
    }
    public static string? ProviderInput(OrderBinding b,CampaignImageAuthorization.Grant grant)
    {
        if(b.CampaignId!=grant.CampaignId||b.CampaignDigest!=grant.CampaignDigest||b.ConsentReceiptId!=grant.ReceiptId
            ||b.RecipeDigest!=grant.RecipeDigest||b.Recipe!=grant.Recipe)return null;
        // The accepted package expressly includes two static/carousel creatives.
        // Preserve the approved recipe verbatim and distinguish composition slots.
        var direction=b.OutputId switch{
            "static_or_carousel_creative_1"=>"Produce the first distinct static advertising creative of the accepted two-creative package.",
            "static_or_carousel_creative_2"=>"Produce the second distinct static advertising creative of the accepted two-creative package; use a different composition from the first while preserving the approved brief.",
            _=>null};
        if(direction is null)return null;
        // Retry: append only the hashed, code-owned correction lines bound in the reservation (never staff free text).
        var corrections=b.RevisionRound==1&&b.CorrectionLines is {Length:>0} c
            ?"\n\nCorrections required by the recorded quality review:\n- "+string.Join("\n- ",c):"";
        return JsonSerializer.Serialize(new{productionRecipe=b.Recipe+"\n\n"+direction+corrections});
    }
    private async Task<Readback?> Current(ControlledAiRun run,CancellationToken ct)
    {
        var b=Parse(run);if(b is null)return null;
        var accepted=await StarterServiceOffer.CurrentAccepted(db,b.CampaignId,b.OfferId,ct);
        if(accepted is null||accepted.WorkspaceId!=run.WorkspaceId)return null;
        var grant=await CampaignImageAuthorization.Current(db,run.WorkspaceId,b.BriefId,ct,b.OfferId);
        var input=grant is null?null:ProviderInput(b,grant);if(input is null||input.Length>24000)return null;
        var progress=await StarterServiceOffer.OrderProgressReference(db,accepted,b.CampaignId,ct);
        if(progress.ReconciliationId!=b.ReconciliationId)return null;
        var reconciliation=await StarterArtworkDelivery.Reconciliation(db,accepted.AdvertiserId,accepted.WorkspaceId,b.CampaignId,b.ReconciliationId,ct);
        if(reconciliation is null||string.IsNullOrWhiteSpace(reconciliation.RequestId))return null;
        var receipt=await StarterArtworkDelivery.FindSignedReceipt(db,reconciliation.RequestId,ct);
        if(receipt is null||!StarterArtworkDelivery.MatchesSignedReceipt(reconciliation,b.OfferId,b.CampaignId,receipt)
            ||!await StarterPayerEvidence.Recorded(db,accepted,b.ReconciliationId,receipt,ct))return null;
        var original=StarterPackageEvidence.Id(b.OfferId);var revision=StarterPackageEvidence.RevisionId(b.OfferId);
        var revised=StarterPackageEvidence.RevisedId(b.OfferId);
        if(await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x=>x.Id==original||x.Id==revision||x.Id==revised,ct)
            ||await db.ControlledAiRuns.AsNoTracking().AnyAsync(x=>x.WorkspaceId==run.WorkspaceId&&x.IdempotencyKey==CampaignImageAuthorization.RunKey(b.BriefId),ct))return null;
        var detail=PaidStarterReservation.AuditDetail(run.Id,b);
        // A retry stays bound to its rejected original: the original's recorded QA must still yield the exact plan.
        if(b.RevisionRound==1&&!await PaidStarterArtworkReview.RetryStillBound(db,accepted,run,b,ct))return null;
        if(!await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x=>x.AdvertiserId==accepted.AdvertiserId&&x.WorkspaceId==run.WorkspaceId
            &&x.Action=="STARTER_PAID_ARTWORK_RESERVED"&&x.ActorType=="OPERATOR"&&x.ActorLabel==run.ActorLabel
            &&x.Outcome=="RESERVED_HELD"&&x.Detail==detail,ct))return null;
        return new(b,receipt,input);
    }
    private void Event(ControlledAiRun run,string action)=>db.Add(new ControlledAiEvent{Id=Guid.NewGuid(),RunId=run.Id,
        Action=action,ActorLabel="AI_RUNNER",CreatedAt=DateTime.UtcNow});
    // Recover already-claimed work independently of the current dispatch pin. This is
    // a storage-only transition; it cannot reserve, requeue or invoke a provider.
    public static bool ExpiredClaim(ControlledAiRun run,DateTime now) =>
        run.Status==Running&&run.DeadlineAt is DateTime deadline&&deadline<now&&Parse(run) is not null;

    private async Task<bool> RecoverExpired(CancellationToken ct)
    {
        var now=DateTime.UtcNow;
        // Bound the read to existing paid Starter claims. Never touch legacy image runs.
        var candidates=await db.ControlledAiRuns.AsNoTracking().Where(x=>x.Status==Running
            &&x.Kind=="IMAGE"&&x.Provider=="OpenAI"&&x.Model==ConfiguredControlledAiProvider.PaidStarterModel
            &&x.IdempotencyKey.StartsWith(PaidStarterReservation.Prefix)&&x.DeadlineAt<now)
            .OrderBy(x=>x.DeadlineAt).ThenBy(x=>x.Id).Take(16).ToListAsync(ct);
        var candidate=candidates.FirstOrDefault(x=>ExpiredClaim(x,now));
        if(candidate is null)return false;
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var run=await db.ControlledAiRuns.SingleOrDefaultAsync(x=>x.Id==candidate.Id,ct);
        if(run is null||!ExpiredClaim(run,now))return false;
        run.Status="UNKNOWN";run.FailureCode="PAID_STARTER_EXECUTION_DEADLINE_EXPIRED";run.FinishedAt=now;
        Event(run,"UNKNOWN");await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> RunOne(CancellationToken ct)
    {
        // The existing hosted worker may still be running after a pin rotates.
        // Close uncertain past attempts before considering any new dispatch.
        var ticks=DateTime.UtcNow.Ticks;var recoveryAt=Interlocked.Read(ref nextRecoveryTicks);
        if(ticks>=recoveryAt&&Interlocked.CompareExchange(ref nextRecoveryTicks,ticks+TimeSpan.FromSeconds(30).Ticks,recoveryAt)==recoveryAt
            &&await RecoverExpired(ct))return true;
        var options=runtime.ControlledAi;var pin=options.RestrictedImageRun;
        if(!options.PaidStarterDispatchConfigured||!auth.Enabled||!auth.SupabaseEnabled
            ||!auth.StaffCreativePreparationRequested||!auth.AdvertiserCreativeProviderConsentRequested
            ||!auth.StarterServiceOfferRequested||!auth.StarterPaymentReconciliationRequested
            ||provider is not ConfiguredControlledAiProvider adapter)return false;
        var run=await db.ControlledAiRuns.SingleOrDefaultAsync(x=>x.Id==pin.RunId&&x.WorkspaceId==pin.WorkspaceId
            &&x.BriefId==pin.BriefId&&x.InputSha256==pin.InputSha256&&x.Model==ConfiguredControlledAiProvider.PaidStarterModel,ct);
        if(run is null||Parse(run) is null)return false;
        if(run.Status!=PaidStarterReservation.Held||run.ReservedUsd!=options.ImageReservationUsd||!PreflightDue())return false;
        Readback? preflight;
        // Signed receipt readback deliberately requires a database transaction.
        // Use a consistent local snapshot, then close it before the external read.
        await using(var snapshot=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct))
        {
            await db.Entry(run).ReloadAsync(ct);
            if(run.Status!=PaidStarterReservation.Held||run.InputSha256!=pin.InputSha256||run.ReservedUsd!=options.ImageReservationUsd)return false;
            preflight=await Current(run,ct);
            if(preflight is null)return false;
            await snapshot.CommitAsync(ct);
        }
        var payment=await stripe.Read(preflight.Receipt,ct);
        if(!AdvertiserOperatorReviewController.FreshPaymentEvidence(payment,DateTimeOffset.UtcNow))return false;
        // Atomic claim after remote read. No database transaction crosses provider I/O.
        await using(var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct))
        {
            await db.Entry(run).ReloadAsync(ct);
            if(run.Status!=PaidStarterReservation.Held||run.InputSha256!=pin.InputSha256||run.ReservedUsd!=options.ImageReservationUsd
                ||!AdvertiserOperatorReviewController.FreshPaymentEvidence(payment,DateTimeOffset.UtcNow))return false;
            var current=await Current(run,ct);
            if(current!=preflight||await db.ControlledAiRuns.AsNoTracking().AnyAsync(x=>x.Id!=run.Id&&
                (x.CostStatus=="OVER_RESERVATION"||(x.Model==ConfiguredControlledAiProvider.PaidStarterModel
                    &&x.Status!=PaidStarterReservation.Held&&x.CostStatus!="PROVIDER_REPORTED"&&x.CostStatus!=PaidStarterCostReconciliation.Reconciled)
                 ||(options.ImagePilotEnabled&&x.Kind=="IMAGE"&&x.Model=="gpt-image-2.5-flare"
                    &&x.Status!="QUEUED"&&x.Status!="RUNNING"&&x.CostStatus!="PROVIDER_REPORTED")),ct))return false;
            if(!AdvertiserOperatorReviewController.FreshPaymentEvidence(payment,DateTimeOffset.UtcNow))return false;
            run.Status=Running;run.StartedAt=DateTime.UtcNow;run.DeadlineAt=run.StartedAt.Value.AddSeconds(options.TimeoutSeconds+15);
            run.ExecutionConfigSha256=ControlledAiService.Hash("paid-starter-execution/v1\n"+options.PaidStarterEligibilityEvidenceSha256+"\n"+run.InputSha256);
            Event(run,Running);await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
        }
        AiProviderResult? result=null;string status="UNKNOWN",failure="PROVIDER_OUTCOME_UNCERTAIN",requestId="";
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            try
            {
                result=await adapter.ExecutePaidStarterAsync(new AiProviderRequest(run.Id,"IMAGE",run.Model,preflight.ProviderInput,options.MaxOutputTokens),timeout.Token).WaitAsync(timeout.Token);
                requestId=result.RequestId;
                if(result.Image is not {Length:>=24} image||System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(image.AsSpan(16,4))!=1024
                    ||System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(image.AsSpan(20,4))!=1024)
                    failure="PAID_STARTER_ARTWORK_DIMENSIONS_INVALID";
                else {status="SUCCEEDED_PENDING_REVIEW";failure="";}
            }
            catch(AiProviderException e){failure=e.Code;requestId=e.ProviderRequestId??"";}
            catch(OperationCanceledException){failure="PAID_STARTER_CALL_INTERRUPTED";}
            catch(Exception){failure="PROVIDER_OUTCOME_UNCERTAIN";}
        }
        // One provider attempt only. If persistence fails the RUNNING deadline
        // becomes UNKNOWN; never reset to HELD or repeat the generation.
        // Serialize final persistence with deadline recovery; a recovered UNKNOWN
        // must never be overwritten by a late completion from another worker.
        await using var finishTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,CancellationToken.None);
        await db.Entry(run).ReloadAsync(CancellationToken.None);
        if(run.Status!=Running)return true;
        run.Status=status;run.FailureCode=failure;run.FinishedAt=DateTime.UtcNow;run.ProviderRequestId=requestId;
        if(result is not null)
        {
            run.InputTokens=result.InputTokens;run.OutputTokens=result.OutputTokens;
            if(status=="SUCCEEDED_PENDING_REVIEW"&&result.Image is not null)
            {run.OutputImage=result.Image;run.OutputSha256=Convert.ToHexString(SHA256.HashData(result.Image)).ToLowerInvariant();}
        }
        run.ActualUsd=null;run.CostStatus="UNRECORDED";
        Event(run,status);await db.SaveChangesAsync(CancellationToken.None);await finishTx.CommitAsync(CancellationToken.None);return true;
    }
}
