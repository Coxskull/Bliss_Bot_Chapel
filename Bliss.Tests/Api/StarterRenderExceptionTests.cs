using System.Text.Json;
using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class StarterRenderExceptionTests
{
    private static Dictionary<string,object?> Receipt(StarterVideoRenderAuthorization.Authorization a,string reason="RENDER_INTERRUPTED")=>new()
    {
        ["schema"]=StarterRenderException.FailureSchema,["manifestSha256"]=a.ManifestSha256,
        ["order"]=new Dictionary<string,object?>{["offerId"]=a.OfferId.ToString("D"),["campaignId"]=a.CampaignId.ToString("D"),
            ["workspaceId"]=a.WorkspaceId.ToString("D"),["reconciliationId"]=a.ReconciliationId.ToString("D")},
        ["state"]="RENDER_FAILED",["authorizationId"]=a.AuthorizationId.ToString("D"),
        ["authorizationSha256"]=StarterVideoRenderAuthorization.Digest(a),["renderId"]="0b7e5a2c-3f4d-4e5f-8a9b-0c1d2e3f4a5b",
        ["reason"]=reason,["failedAt"]="2026-12-07T04:00:00.000Z",["release"]="HELD",["delivery"]="NOT_SENT"
    };
    private static StarterRenderException.Failure? Validate(StarterVideoRenderAuthorization.Authorization a,Dictionary<string,object?> r)=>
        StarterRenderException.ValidateFailure(a,JsonSerializer.SerializeToElement(r));

    [Theory]
    [InlineData("RENDER_INTERRUPTED","INFRASTRUCTURE_INTERRUPTION",true)]
    [InlineData("STOP_UNVERIFIED","INFRASTRUCTURE_INTERRUPTION",true)]
    [InlineData("VIDEO_QA_FAILED","QA_FAILURE",false)]
    [InlineData("RENDER_PROCESS_FAILED","UNCONFIRMED_CAUSE",false)]
    [InlineData("RENDER_FAILED","UNCONFIRMED_CAUSE",false)]
    public void Only_confirmed_infrastructure_interruption_is_recovery_eligible_and_nothing_is_authorized(string reason,string cls,bool eligible)
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        var failure=Validate(a,Receipt(a,reason));
        Assert.NotNull(failure);
        var record=StarterRenderException.Build(a,failure,"owner-subject",DateTimeOffset.Parse("2026-12-07T04:01:00Z"));
        Assert.Equal((cls,eligible),(record.Class,record.RecoveryEligible));
        Assert.False(record.RecoveryAuthorized);Assert.False(record.AutomaticRetry);Assert.Equal("HELD",record.Release);
        var detail=StarterRenderException.Canonical(record);
        Assert.NotNull(detail);Assert.True(detail!.Length<=2000);
        Assert.Equal(record,StarterRenderException.Parse(detail));
        Assert.Null(StarterRenderException.Canonical(record with{RecoveryAuthorized=true}));
        Assert.Null(StarterRenderException.Canonical(record with{AutomaticRetry=true}));
        Assert.Null(StarterRenderException.Canonical(record with{RecoveryEligible=!eligible}));
        Assert.Null(StarterRenderException.Canonical(record with{Release="RELEASED"}));
    }

    [Theory]
    [InlineData("offer")]
    [InlineData("reconciliation")]
    [InlineData("authorization")]
    [InlineData("digest")]
    [InlineData("manifest")]
    [InlineData("state")]
    [InlineData("reason_free_text")]
    [InlineData("extra_key")]
    [InlineData("render_id")]
    [InlineData("failed_at")]
    [InlineData("delivery")]
    public void Failure_receipt_not_bound_to_bliss_authorization_is_rejected(string fault)
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();var r=Receipt(a);var order=(Dictionary<string,object?>)r["order"]!;
        switch(fault)
        {
            case "offer":order["offerId"]=Guid.NewGuid().ToString("D");break;
            case "reconciliation":order["reconciliationId"]=Guid.NewGuid().ToString("D");break;
            case "authorization":r["authorizationId"]=Guid.NewGuid().ToString("D");break;
            case "digest":r["authorizationSha256"]=new string('f',64);break;
            case "manifest":r["manifestSha256"]=new string('f',64);break;
            case "state":r["state"]="RENDERED";break;
            case "reason_free_text":r["reason"]="ffmpeg exited with code 1 at /data/x";break;
            case "extra_key":r["detail"]="stack trace";break;
            case "render_id":r["renderId"]=null;break;
            case "failed_at":r["failedAt"]="yesterday";break;
            case "delivery":r["delivery"]="SENT";break;
        }
        Assert.Null(Validate(a,r));
    }

    [Fact]
    public void Durable_row_is_owner_admin_bound_and_replay_of_the_same_failure_is_the_same_review()
    {
        var a=StarterVideoRenderAuthorizationTests.Sample();
        var record=StarterRenderException.Build(a,Validate(a,Receipt(a))!,"owner-subject",DateTimeOffset.Parse("2026-12-07T04:01:00Z"));
        Guid advertiser=Guid.NewGuid();
        var row=new Bliss.Domain.Entities.WeddingPlannerAuditEvent{Id=StarterRenderException.Id(a.AuthorizationId),AdvertiserId=advertiser,
            WorkspaceId=a.WorkspaceId,Action=StarterRenderException.Action,ActorType="OWNER_ADMIN",ActorLabel="owner-subject",
            Outcome=StarterRenderException.Outcome,Detail=StarterRenderException.Canonical(record)};
        Assert.Equal(record,StarterRenderException.Read(row,advertiser,a.WorkspaceId));
        Assert.Null(StarterRenderException.Read(row,Guid.NewGuid(),a.WorkspaceId));
        row.ActorType="ADVERTISER";Assert.Null(StarterRenderException.Read(row,advertiser,a.WorkspaceId));
        row.ActorType="OWNER_ADMIN";row.ActorLabel="someone-else";Assert.Null(StarterRenderException.Read(row,advertiser,a.WorkspaceId));
        var later=StarterRenderException.Build(a,Validate(a,Receipt(a))!,"other-owner",DateTimeOffset.Parse("2026-12-07T05:00:00Z"));
        Assert.True(StarterRenderException.SameFailure(record,later));
        Assert.False(StarterRenderException.SameFailure(record,StarterRenderException.Build(a,Validate(a,Receipt(a,"VIDEO_QA_FAILED"))!,"owner-subject",DateTimeOffset.UnixEpoch.AddDays(1))));
    }

    [Fact]
    public async Task Failure_lookup_without_keys_is_unavailable_without_network()
    {
        using var client=new HttpClient(new NoNetwork());
        var (status,failure)=await new StarterFactoryVideoTransfer(client).ReadFailure(StarterVideoRenderAuthorizationTests.Sample(),CancellationToken.None);
        Assert.Equal(StarterFactoryVideoTransfer.FailureUnavailable,status);Assert.Null(failure);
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
