using System.Text.Json;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class StarterRenderExceptionTests
{
    // Canonical Factory failure receipt (Devin 7471229846 / #513).
    private static Dictionary<string,object?> Receipt(StarterVideoRenderAuthorization.Authorization a,string state="RENDER_FAILED",
        string reason="RENDER_INTERRUPTED",string cls="INFRASTRUCTURE_INTERRUPTION",string eligibility="ELIGIBLE_FOR_HELD_REVIEW")
    {
        var held=state=="SOURCE_HELD";var failed=state=="RENDER_FAILED";
        return new()
        {
            ["schema"]=StarterRenderException.FailureSchema,["manifestSha256"]=a.ManifestSha256,
            ["order"]=new Dictionary<string,object?>{["offerId"]=a.OfferId.ToString("D"),["campaignId"]=a.CampaignId.ToString("D"),
                ["workspaceId"]=a.WorkspaceId.ToString("D"),["reconciliationId"]=a.ReconciliationId.ToString("D")},
            ["revisionRound"]=0,["state"]=state,
            ["authorizationId"]=held?null:a.AuthorizationId.ToString("D"),
            ["authorizationSha256"]=held?null:StarterVideoRenderAuthorization.Digest(a),
            ["renderId"]=held?null:"0b7e5a2c-3f4d-4e5f-8a9b-0c1d2e3f4a5b",
            ["failure"]=failed?new Dictionary<string,object?>{["reason"]=reason,["class"]=cls,["failedAt"]="2026-12-07T04:00:00.000Z"}:null,
            ["recovery"]=new Dictionary<string,object?>{["eligibility"]=failed?eligibility:"NOT_APPLICABLE",["sameManifestRender"]="NEVER",
                ["automaticRetry"]=false,["recoveryRender"]="NOT_AVAILABLE_OWNER_DECISION_REQUIRED"},
            ["release"]="HELD",["delivery"]="NOT_SENT"
        };
    }
    private static StarterRenderException.Readback? Validate(StarterVideoRenderAuthorization.Authorization a,Dictionary<string,object?> r)=>
        StarterRenderException.ValidateFailure(a,JsonSerializer.SerializeToElement(r));

    [Theory]
    [InlineData("RENDER_INTERRUPTED","INFRASTRUCTURE_INTERRUPTION","ELIGIBLE_FOR_HELD_REVIEW",true)]
    [InlineData("RENDER_INTERRUPTED","INTERRUPTION_NOT_CONFIRMED","NOT_ELIGIBLE",false)]
    [InlineData("STOP_UNVERIFIED","SAFETY_STOP_NOT_VERIFIED","NOT_ELIGIBLE",false)]
    [InlineData("VIDEO_QA_FAILED","OUTPUT_QA_FAILED","NOT_ELIGIBLE",false)]
    [InlineData("RENDER_PROCESS_FAILED","RENDERER_PROCESS_FAILED","NOT_ELIGIBLE",false)]
    [InlineData("RENDER_FAILED","UNCLASSIFIED","NOT_ELIGIBLE",false)]
    [InlineData("UNRECOGNIZED","UNCLASSIFIED","NOT_ELIGIBLE",false)]
    public void Canonical_classification_is_adopted_and_only_confirmed_interruption_opens_a_held_review(string reason,string cls,string eligibility,bool held)
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        var readback=Validate(a,Receipt(a,reason:reason,cls:cls,eligibility:eligibility));
        Assert.NotNull(readback);Assert.Equal("RENDER_FAILED",readback!.State);
        var record=StarterRenderException.Build(a,readback.Failure!,"owner-subject",DateTimeOffset.Parse("2026-12-07T04:01:00Z"));
        Assert.Equal(held,record.HeldReviewEligible);Assert.Equal((reason,cls,eligibility),(record.Reason,record.Class,record.Eligibility));
        Assert.False(record.RecoveryAuthorized);Assert.False(record.AutomaticRetry);Assert.Equal("HELD",record.Release);
        var detail=StarterRenderException.Canonical(record);
        Assert.NotNull(detail);Assert.True(detail!.Length<=2000);Assert.Equal(record,StarterRenderException.Parse(detail));
        Assert.Null(StarterRenderException.Canonical(record with{RecoveryAuthorized=true}));
        Assert.Null(StarterRenderException.Canonical(record with{AutomaticRetry=true}));
        Assert.Null(StarterRenderException.Canonical(record with{HeldReviewEligible=!held}));
        Assert.Null(StarterRenderException.Canonical(record with{Release="RELEASED"}));
    }

    [Theory]
    [InlineData("STOP_UNVERIFIED","INFRASTRUCTURE_INTERRUPTION","ELIGIBLE_FOR_HELD_REVIEW")]
    [InlineData("RENDER_INTERRUPTED","INTERRUPTION_NOT_CONFIRMED","ELIGIBLE_FOR_HELD_REVIEW")]
    [InlineData("VIDEO_QA_FAILED","OUTPUT_QA_FAILED","ELIGIBLE_FOR_HELD_REVIEW")]
    [InlineData("RENDER_INTERRUPTED","INFRASTRUCTURE_INTERRUPTION","NOT_ELIGIBLE")]
    [InlineData("ffmpeg exited 1","UNCLASSIFIED","NOT_ELIGIBLE")]
    public void Any_reason_class_eligibility_combination_outside_the_table_is_unknown(string reason,string cls,string eligibility)
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        Assert.Null(Validate(a,Receipt(a,reason:reason,cls:cls,eligibility:eligibility)));
    }

    [Theory]
    [InlineData("SOURCE_HELD")]
    [InlineData("RENDER_QUEUED")]
    [InlineData("RENDERED")]
    public void Non_failed_states_carry_no_failure_and_not_applicable_eligibility(string state)
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        var readback=Validate(a,Receipt(a,state));
        Assert.NotNull(readback);Assert.Equal(state,readback!.State);Assert.Null(readback.Failure);
        var withFailure=Receipt(a,state);withFailure["failure"]=new Dictionary<string,object?>{["reason"]="RENDER_FAILED",["class"]="UNCLASSIFIED",["failedAt"]=null};
        Assert.Null(Validate(a,withFailure));
        var eligible=Receipt(a,state);((Dictionary<string,object?>)eligible["recovery"]!)["eligibility"]="NOT_ELIGIBLE";
        Assert.Null(Validate(a,eligible));
    }

    [Theory]
    [InlineData("offer")]
    [InlineData("reconciliation")]
    [InlineData("authorization")]
    [InlineData("digest")]
    [InlineData("manifest")]
    [InlineData("revision_round")]
    [InlineData("state")]
    [InlineData("extra_key")]
    [InlineData("failure_extra_key")]
    [InlineData("render_id")]
    [InlineData("failed_at")]
    [InlineData("same_manifest_render")]
    [InlineData("automatic_retry")]
    [InlineData("recovery_render")]
    [InlineData("delivery")]
    [InlineData("held_with_authorization")]
    public void Failure_receipt_not_bound_to_bliss_authorization_or_constants_is_rejected(string fault)
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        var r=Receipt(a,fault=="held_with_authorization"?"SOURCE_HELD":"RENDER_FAILED");
        var order=(Dictionary<string,object?>)r["order"]!;var recovery=(Dictionary<string,object?>)r["recovery"]!;
        switch(fault)
        {
            case "offer":order["offerId"]=Guid.NewGuid().ToString("D");break;
            case "reconciliation":order["reconciliationId"]=Guid.NewGuid().ToString("D");break;
            case "authorization":r["authorizationId"]=Guid.NewGuid().ToString("D");break;
            case "digest":r["authorizationSha256"]=new string('f',64);break;
            case "manifest":r["manifestSha256"]=new string('f',64);break;
            case "revision_round":r["revisionRound"]=1;break;
            case "state":r["state"]="RENDER_INTERRUPTED";break;
            case "extra_key":r["detail"]="stack trace";break;
            case "failure_extra_key":((Dictionary<string,object?>)r["failure"]!)["message"]="ffmpeg exited";break;
            case "render_id":r["renderId"]=null;break;
            case "failed_at":((Dictionary<string,object?>)r["failure"]!)["failedAt"]="yesterday";break;
            case "same_manifest_render":recovery["sameManifestRender"]="ONCE";break;
            case "automatic_retry":recovery["automaticRetry"]=true;break;
            case "recovery_render":recovery["recoveryRender"]="AVAILABLE";break;
            case "delivery":r["delivery"]="SENT";break;
            case "held_with_authorization":r["authorizationId"]=a.AuthorizationId.ToString("D");break;
        }
        Assert.Null(Validate(a,r));
    }

    [Fact]
    public void Durable_row_is_owner_admin_bound_and_replay_decision_never_overwrites()
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        var record=StarterRenderException.Build(a,Validate(a,Receipt(a))!.Failure!,"owner-subject",DateTimeOffset.Parse("2026-12-07T04:01:00Z"));
        Guid advertiser=Guid.NewGuid();
        var row=new Bliss.Domain.Entities.WeddingPlannerAuditEvent{Id=StarterRenderException.Id(a.AuthorizationId),AdvertiserId=advertiser,
            WorkspaceId=a.WorkspaceId,Action=StarterRenderException.Action,ActorType="OWNER_ADMIN",ActorLabel="owner-subject",
            Outcome=StarterRenderException.Outcome,Detail=StarterRenderException.Canonical(record)};
        var stored=StarterRenderException.Read(row,advertiser,a.WorkspaceId);
        Assert.Equal(record,stored);
        Assert.Null(StarterRenderException.Read(row,Guid.NewGuid(),a.WorkspaceId));
        var later=StarterRenderException.Build(a,Validate(a,Receipt(a))!.Failure!,"other-owner",DateTimeOffset.Parse("2026-12-07T05:00:00Z"));
        Assert.Equal(StarterRenderException.ReplayDecision.Insert,StarterRenderException.Decide(false,null,record));
        Assert.Equal(StarterRenderException.ReplayDecision.Replay,StarterRenderException.Decide(true,stored,later));
        var reclassified=StarterRenderException.Build(a,Validate(a,Receipt(a,cls:"INTERRUPTION_NOT_CONFIRMED",eligibility:"NOT_ELIGIBLE"))!.Failure!,"owner-subject",DateTimeOffset.UnixEpoch.AddDays(1));
        Assert.Equal(StarterRenderException.ReplayDecision.Conflict,StarterRenderException.Decide(true,stored,reclassified));
        Assert.Equal(StarterRenderException.ReplayDecision.Conflict,StarterRenderException.Decide(true,null,record)); // unreadable prior row
        row.ActorType="ADVERTISER";Assert.Null(StarterRenderException.Read(row,advertiser,a.WorkspaceId));
    }

    [Fact]
    public async Task Failure_lookup_without_keys_is_unknown_without_network()
    {
        using var client=new HttpClient(new NoNetwork());
        Assert.Null(await new StarterFactoryVideoTransfer(client).ReadFailure(StarterVideoRenderAuthorizationTests.Sample(),CancellationToken.None));
    }

    [Fact]
    public void Render_exception_route_is_exact_post_only()
    {
        const string path="/api/internal/starter-video/render-exception";
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("POST",new Microsoft.AspNetCore.Http.PathString(path)));
        Assert.True(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("POST",new Microsoft.AspNetCore.Http.PathString(path),staffCreativePreparationEnabled:true));
        Assert.False(Bliss.Api.Runtime.PublicAdvertiserRegistrationGate.IsAllowed("GET",new Microsoft.AspNetCore.Http.PathString(path),staffCreativePreparationEnabled:true));
    }
    private sealed class NoNetwork:HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>throw new Exception("Network must not be called");
    }
}
