using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Domain.Entities;

namespace Bliss.Tests.Api;
public sealed class PaidStarterCostReconciliationTests
{
    private static ControlledAiRun Run()
    {
        var offer=Guid.NewGuid();var rec=Guid.NewGuid();var brief=Guid.NewGuid();var output="static_or_carousel_creative_1";
        var recipe="Approved fixture";
        var snapshot=JsonSerializer.Serialize(new{offerId=offer,reconciliationId=rec,outputId=output,revisionRound=0,
            campaignId=Guid.NewGuid(),campaignDigest=new string('a',64),briefId=brief,recipeSha256=ControlledAiService.Hash(recipe),
            productionRecipe=recipe,consentReceiptId=Guid.NewGuid(),staffIntakeReviewed=true});
        return new(){Id=Guid.NewGuid(),Kind="IMAGE",Provider="OpenAI",Model=ConfiguredControlledAiProvider.PaidStarterModel,
            BriefId=brief,IdempotencyKey=PaidStarterReservation.Key(offer,rec,output),ReservedUsd=.25m,
            InputSnapshotJson=snapshot,InputSha256=ControlledAiService.Hash(snapshot),RequestSha256=ControlledAiService.Hash(snapshot),
            Status="SUCCEEDED_PENDING_REVIEW",StartedAt=DateTime.UtcNow.AddMinutes(-1),FinishedAt=DateTime.UtcNow,ProviderRequestId="req_fixture"};
    }
    [Fact]
    public void Records_only_exact_reviewed_charge_and_does_not_fabricate_unknown_cost()
    {
        var run=Run();var evidence=new PaidStarterCostReconciliation.Input("req_fixture",.123456m,"USD",new string('a',64),true);
        Assert.NotNull(PaidStarterCostReconciliation.Detail(run,evidence));
        Assert.Null(PaidStarterCostReconciliation.Detail(run,evidence with{ActualUsd=null}));
        Assert.Null(PaidStarterCostReconciliation.Detail(run,evidence with{ProviderRequestId="req_other"}));
        Assert.Null(PaidStarterCostReconciliation.Detail(run,evidence with{ExactRequestChargeReviewed=false}));
        Assert.Null(PaidStarterCostReconciliation.Detail(run,evidence with{ActualUsd=.1234567m}));
        Assert.Equal("EXTERNAL_RECONCILED",PaidStarterCostReconciliation.Status(.123456m,.25m));
        Assert.Equal("OVER_RESERVATION",PaidStarterCostReconciliation.Status(.26m,.25m));
        run.Status=PaidStarterReservation.Held;Assert.Null(PaidStarterCostReconciliation.Detail(run,evidence));
        run.Status="UNKNOWN";run.ProviderRequestId="";Assert.Null(PaidStarterCostReconciliation.Detail(run,evidence));
    }
}
