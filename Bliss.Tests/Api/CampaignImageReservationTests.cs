using Bliss.Api.Operations;
using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;
using System.Text.Json;

namespace Bliss.Tests.Api;
public sealed class CampaignImageReservationTests
{
    [Fact]
    public void Provider_input_requires_exact_receipt_and_recipe_and_excludes_local_metadata()
    {
        var grant = new CampaignImageAuthorization.Grant(Guid.NewGuid(), new string('a',64),Guid.NewGuid(),new string('b',64),"Original creative recipe");
        string Snapshot(Guid receipt, string recipe) => JsonSerializer.Serialize(new { consentReceiptId = receipt,
            recipeSha256 = grant.RecipeDigest, productionRecipe = recipe, briefId = Guid.NewGuid() });
        Assert.Null(CampaignImageAuthorization.ProviderInput(Snapshot(Guid.NewGuid(),grant.Recipe),grant));
        Assert.Null(CampaignImageAuthorization.ProviderInput(Snapshot(grant.ReceiptId,"changed"),grant));
        var input = CampaignImageAuthorization.ProviderInput(Snapshot(grant.ReceiptId,grant.Recipe),grant);
        Assert.NotNull(input);
        Assert.DoesNotContain(grant.ReceiptId.ToString(),input!);
        Assert.DoesNotContain("briefId",input!);
        Assert.Contains(grant.Recipe,input!);
    }
    [Fact]
    public void Paid_starter_review_requires_exact_order_payment_consent_and_static_output()
    {
        var request = new StaffImageReservationRequest(Guid.NewGuid(), new string('a',64), Guid.NewGuid(),
            Guid.NewGuid(), "REVIEW_PAID_STARTER", Guid.NewGuid(), false, Guid.NewGuid(), Guid.NewGuid(),
            "static_or_carousel_creative_1");
        Assert.True(StaffCreativeImageReservationController.ValidPaidStarterReview(request));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReview(request with { OfferId = null }));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReview(request with { ReconciliationId = Guid.Empty }));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReview(request with { ConsentReceiptId = null }));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReview(request with { OutputId = "short_vertical_or_social_video" }));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReview(request with { OperatorBudgetApproved = true }));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReview(request with { Action = "RESERVE" }));
        var key = StaffCreativeImageReservationController.PaidStarterPreparationKey(request.OfferId!.Value,request.ReconciliationId!.Value,request.OutputId!);
        Assert.Matches("^[a-f0-9]{64}$",key);
        Assert.Equal(key,StaffCreativeImageReservationController.PaidStarterPreparationKey(request.OfferId.Value,request.ReconciliationId.Value,request.OutputId!));
        Assert.NotEqual(key,StaffCreativeImageReservationController.PaidStarterPreparationKey(request.OfferId.Value,request.ReconciliationId.Value,"static_or_carousel_creative_2"));
        Assert.NotEqual(key,StaffCreativeImageReservationController.PaidStarterPreparationKey(Guid.NewGuid(),request.ReconciliationId.Value,request.OutputId!));
    }

    [Fact]
    public void Paid_starter_reservation_uses_existing_configured_capacity_and_distinct_output_keys()
    {
        var request=new StaffImageReservationRequest(Guid.NewGuid(),new string('a',64),Guid.NewGuid(),Guid.NewGuid(),
            "RESERVE_PAID_STARTER",Guid.NewGuid(),true,Guid.NewGuid(),Guid.NewGuid(),"static_or_carousel_creative_1",true);
        Assert.True(StaffCreativeImageReservationController.ValidPaidStarterReservation(request));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReservation(request with{CompleteIntakeReviewed=false}));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReservation(request with{OperatorBudgetApproved=false}));
        Assert.False(StaffCreativeImageReservationController.ValidPaidStarterReview(request));
        Assert.NotEqual(PaidStarterReservation.Key(request.OfferId!.Value,request.ReconciliationId!.Value,request.OutputId!),
            PaidStarterReservation.Key(request.OfferId.Value,request.ReconciliationId.Value,"static_or_carousel_creative_2"));
        Assert.Equal("HELD_PAID_STARTER",PaidStarterReservation.Held);
        var options=new ControlledAiOptions{Enabled=true,MaxCallsPerDay=2,ImageReservationUsd=.25m,DailyBudgetUsd=.50m,TotalBudgetUsd=.50m};
        Assert.True(PaidStarterReservation.Capacity(options,1,.25m,.25m));
        Assert.False(PaidStarterReservation.Capacity(options,2,.5m,.5m));
        options.Enabled=false;Assert.False(PaidStarterReservation.Capacity(options,0,0,0));
    }
    [Fact]
    public void Paid_starter_consent_is_model_recipe_and_offer_specific()
    {
        var campaign=Guid.NewGuid(); var brief=Guid.NewGuid(); var offer=Guid.NewGuid();
        var campaignDigest=new string('a',64); var recipeDigest=new string('b',64);
        var scope=AdvertiserCampaignDraftsController.PaidStarterConsentScope(campaign,campaignDigest,brief,recipeDigest,offer);
        Assert.Matches("^[a-f0-9]{64}$",scope);
        Assert.Equal("gpt-image-2.6-sunburst",AdvertiserCampaignDraftsController.PaidStarterConsentModel);
        Assert.Equal("high",AdvertiserCampaignDraftsController.PaidStarterConsentQuality);
        Assert.NotEqual(scope,AdvertiserCampaignDraftsController.ProviderConsentScope(campaign,campaignDigest,brief,recipeDigest));
        Assert.NotEqual(scope,AdvertiserCampaignDraftsController.PaidStarterConsentScope(campaign,campaignDigest,brief,recipeDigest,Guid.NewGuid()));
        Assert.NotEqual(scope,AdvertiserCampaignDraftsController.PaidStarterConsentScope(campaign,campaignDigest,brief,new string('c',64),offer));
        Assert.NotEqual(scope,AdvertiserCampaignDraftsController.PaidStarterConsentScope(campaign,campaignDigest,Guid.NewGuid(),recipeDigest,offer));
    }

    [Fact]
    public void Paid_worker_binds_exact_reserved_snapshot_and_distinct_composition_slots()
    {
        var grant=new CampaignImageAuthorization.Grant(Guid.NewGuid(),new string('a',64),Guid.NewGuid(),ControlledAiService.Hash("Approved recipe"),"Approved recipe");
        var offer=Guid.NewGuid();var rec=Guid.NewGuid();var brief=Guid.NewGuid();
        var output="static_or_carousel_creative_1";
        var snapshot=JsonSerializer.Serialize(new{offerId=offer,reconciliationId=rec,outputId=output,revisionRound=0,
            campaignId=grant.CampaignId,campaignDigest=grant.CampaignDigest,briefId=brief,recipeSha256=grant.RecipeDigest,
            productionRecipe=grant.Recipe,consentReceiptId=grant.ReceiptId,staffIntakeReviewed=true});
        var run=new Bliss.Domain.Entities.ControlledAiRun{Kind="IMAGE",Provider="OpenAI",Model=ConfiguredControlledAiProvider.PaidStarterModel,
            BriefId=brief,IdempotencyKey=PaidStarterReservation.Key(offer,rec,output),ReservedUsd=.25m,
            InputSnapshotJson=snapshot,InputSha256=ControlledAiService.Hash(snapshot),RequestSha256=ControlledAiService.Hash(snapshot)};
        var binding=PaidStarterExecution.Parse(run);Assert.NotNull(binding);
        var first=PaidStarterExecution.ProviderInput(binding!,grant);
        var second=PaidStarterExecution.ProviderInput(binding! with{OutputId="static_or_carousel_creative_2"},grant);
        Assert.NotNull(first);Assert.NotEqual(first,second);Assert.Contains(grant.Recipe,first!);
        Assert.DoesNotContain(offer.ToString(),first!);Assert.DoesNotContain(rec.ToString(),first!);
        var now=DateTime.UtcNow;
        run.Status=PaidStarterExecution.Running;run.DeadlineAt=now.AddSeconds(-1);
        Assert.True(PaidStarterExecution.ExpiredClaim(run,now));
        run.DeadlineAt=now;Assert.False(PaidStarterExecution.ExpiredClaim(run,now));
        run.DeadlineAt=now.AddSeconds(1);Assert.False(PaidStarterExecution.ExpiredClaim(run,now));
        run.DeadlineAt=now.AddSeconds(-1);run.Status=PaidStarterReservation.Held;
        Assert.False(PaidStarterExecution.ExpiredClaim(run,now));
        run.Status=PaidStarterExecution.Running;
        run.InputSha256=new string('f',64);Assert.Null(PaidStarterExecution.Parse(run));
        Assert.False(PaidStarterExecution.ExpiredClaim(run,now));
        Assert.False(new ControlledAiOptions().PaidStarterDispatchConfigured);
    }
    [Fact]
    public void Reservation_is_exact_post_only_and_dispatch_defaults_off()
    {
        const string route = "/api/internal/creative-image-reservation";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(route)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(route),staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",new PathString(route),staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(route+"/other"),staffCreativePreparationEnabled:true));
        var pin = new RestrictedImageRunOptions();
        Assert.False(pin.DispatchRequested);
        Assert.False(pin.ExternalBillingReconciled);
    }
}
