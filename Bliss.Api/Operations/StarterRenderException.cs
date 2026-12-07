using System.Text.Json;
using Bliss.Domain.Entities;

namespace Bliss.Api.Operations;

// AGM-019-T10: durable held review of a terminal Factory render failure.
// The one-render-per-manifest invariant is unchanged: nothing here retries, issues a
// round-1 manifest or relaxes authorization. Recovery eligibility is a proposal for an
// owner decision; RecoveryAuthorized is always false.
public static class StarterRenderException
{
    public const string Action="STARTER_VIDEO_RENDER_EXCEPTION";
    public const string Outcome="HELD_FOR_REVIEW";
    public const string Schema="alpha-starter-video-render-exception/v1";
    public const string FailureSchema="alpha.henry-ford.starter-video-failure/v1";
    // Canonical Factory contract (Devin 7471229846, amended by #513): reason → class → eligibility.
    // Only RENDER_INTERRUPTED + INFRASTRUCTURE_INTERRUPTION + ELIGIBLE_FOR_HELD_REVIEW may open a
    // held-review proposal; a start marker is admission evidence, not proof the renderer ran.
    public const string Eligible="ELIGIBLE_FOR_HELD_REVIEW",NotEligible="NOT_ELIGIBLE",NotApplicable="NOT_APPLICABLE";
    public static readonly (string Reason,string Class,string Eligibility)[] Table=
    [
        ("RENDER_INTERRUPTED","INFRASTRUCTURE_INTERRUPTION",Eligible),
        ("RENDER_INTERRUPTED","INTERRUPTION_NOT_CONFIRMED",NotEligible),
        ("STOP_UNVERIFIED","SAFETY_STOP_NOT_VERIFIED",NotEligible),
        ("VIDEO_QA_FAILED","OUTPUT_QA_FAILED",NotEligible),
        ("RENDER_PROCESS_FAILED","RENDERER_PROCESS_FAILED",NotEligible),
        ("RENDER_FAILED","UNCLASSIFIED",NotEligible),
        ("UNRECOGNIZED","UNCLASSIFIED",NotEligible)
    ];
    public static bool ValidTriple(string? reason,string? cls,string? eligibility)=>Table.Contains((reason!,cls!,eligibility!));
    public static readonly string[] States=["SOURCE_HELD","RENDER_QUEUED","RENDER_FAILED","RENDERED"];
    private static readonly string[] FailureKeys=["schema","manifestSha256","order","revisionRound","state","authorizationId",
        "authorizationSha256","renderId","failure","recovery","release","delivery"];
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);

    public sealed record Failure(string Reason,string Class,string Eligibility,Guid RenderId,DateTimeOffset? FailedAt);
    public sealed record Readback(string State,Failure? Failure);

    private static string? Str(JsonElement o,string k)=>o.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    private static bool Null(JsonElement o,string k)=>o.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Null;
    private static bool SameGuid(string? value,Guid expected)=>Guid.TryParseExact(value,"D",out var g)&&g==expected;
    private static bool ExactKeys(JsonElement o,IReadOnlyCollection<string> keys)=>o.ValueKind==JsonValueKind.Object
        &&o.EnumerateObject().Count()==keys.Count&&keys.All(k=>o.TryGetProperty(k,out _));

    // Bound to Bliss's own recorded authorization: manifest, revision round, every order id,
    // authorization id and digest, exact nested constants. Anything else is reason unknown (null).
    public static Readback? ValidateFailure(StarterVideoRenderAuthorization.Authorization a,JsonElement r)
    {
        try
        {
            if(!ExactKeys(r,FailureKeys)||Str(r,"schema")!=FailureSchema||Str(r,"manifestSha256")!=a.ManifestSha256
                ||Str(r,"release")!="HELD"||Str(r,"delivery")!="NOT_SENT")return null;
            var round=r.GetProperty("revisionRound");
            if(round.ValueKind!=JsonValueKind.Number||!round.TryGetInt32(out var n)||n!=a.RevisionRound)return null;
            var order=r.GetProperty("order");
            if(!ExactKeys(order,["offerId","campaignId","workspaceId","reconciliationId"])||!SameGuid(Str(order,"offerId"),a.OfferId)
                ||!SameGuid(Str(order,"campaignId"),a.CampaignId)||!SameGuid(Str(order,"workspaceId"),a.WorkspaceId)
                ||!SameGuid(Str(order,"reconciliationId"),a.ReconciliationId))return null;
            var state=Str(r,"state");
            if(state is null||!States.Contains(state))return null;
            Guid renderId=Guid.Empty;
            if(state=="SOURCE_HELD")
            {
                if(!Null(r,"authorizationId")||!Null(r,"authorizationSha256")||!Null(r,"renderId"))return null;
            }
            else if(!SameGuid(Str(r,"authorizationId"),a.AuthorizationId)||Str(r,"authorizationSha256")!=StarterVideoRenderAuthorization.Digest(a)
                ||!Guid.TryParseExact(Str(r,"renderId"),"D",out renderId)||renderId==Guid.Empty)return null;
            var recovery=r.GetProperty("recovery");
            if(!ExactKeys(recovery,["eligibility","sameManifestRender","automaticRetry","recoveryRender"])
                ||Str(recovery,"sameManifestRender")!="NEVER"||recovery.GetProperty("automaticRetry").ValueKind!=JsonValueKind.False
                ||Str(recovery,"recoveryRender")!="NOT_AVAILABLE_OWNER_DECISION_REQUIRED")return null;
            var eligibility=Str(recovery,"eligibility");
            if(state!="RENDER_FAILED")
                return Null(r,"failure")&&eligibility==NotApplicable?new(state,null):null;
            var failure=r.GetProperty("failure");
            if(!ExactKeys(failure,["reason","class","failedAt"]))return null;
            var reason=Str(failure,"reason");var cls=Str(failure,"class");
            if(!ValidTriple(reason,cls,eligibility))return null;
            DateTimeOffset? failedAt=null;
            var at=failure.GetProperty("failedAt");
            if(at.ValueKind==JsonValueKind.String)
            {
                if(!DateTimeOffset.TryParse(at.GetString(),System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal,out var parsed))return null;
                failedAt=parsed.ToUniversalTime();
            }
            else if(at.ValueKind!=JsonValueKind.Null)return null;
            return new(state,new(reason!,cls!,eligibility!,renderId,failedAt));
        }
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException){return null;}
    }

    // HeldReviewEligible is a proposal flag for an owner decision; RecoveryAuthorized is always false.
    public sealed record Record(string Schema,Guid AuthorizationId,Guid OfferId,Guid ReconciliationId,string ManifestSha256,
        Guid RenderId,string Reason,string Class,string Eligibility,bool HeldReviewEligible,bool RecoveryAuthorized,bool AutomaticRetry,
        string Release,string Delivery,string RecordedBy,DateTimeOffset RecordedAt);
    public static Guid Id(Guid authorizationId)=>StarterArtworkDelivery.StableId(Action,authorizationId.ToString("N"));
    public static Record Build(StarterVideoRenderAuthorization.Authorization a,Failure f,string recordedBy,DateTimeOffset now)
        =>new(Schema,a.AuthorizationId,a.OfferId,a.ReconciliationId,a.ManifestSha256,f.RenderId,f.Reason,f.Class,f.Eligibility,
            f.Eligibility==Eligible,false,false,"HELD","NOT_SENT",recordedBy,now);
    public static string? Canonical(Record? r)
    {
        if(r is null||r.Schema!=Schema||r.AuthorizationId==Guid.Empty||r.OfferId==Guid.Empty||r.ReconciliationId==Guid.Empty
            ||r.RenderId==Guid.Empty||r.ManifestSha256 is not {Length:64}||!r.ManifestSha256.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')
            ||!ValidTriple(r.Reason,r.Class,r.Eligibility)||r.HeldReviewEligible!=(r.Eligibility==Eligible)||r.RecoveryAuthorized||r.AutomaticRetry
            ||r.Release!="HELD"||r.Delivery!="NOT_SENT"||string.IsNullOrWhiteSpace(r.RecordedBy)||r.RecordedBy.Length>128
            ||r.RecordedAt==default)return null;
        var detail=JsonSerializer.Serialize(r,Json);
        return detail.Length<=2000?detail:null;
    }
    public static Record? Parse(string? detail)
    {
        if(string.IsNullOrWhiteSpace(detail)||detail.Length>2000)return null;
        try{var r=JsonSerializer.Deserialize<Record>(detail,Json);return Canonical(r)==detail?r:null;}
        catch(JsonException){return null;}
    }
    public static Record? Read(WeddingPlannerAuditEvent? row,Guid advertiserId,Guid workspaceId)
    {
        if(row is null||row.Action!=Action||row.Outcome!=Outcome||row.ActorType!="OWNER_ADMIN"||row.AdvertiserId!=advertiserId
            ||row.WorkspaceId!=workspaceId)return null;
        var r=Parse(row.Detail);
        return r is not null&&row.Id==Id(r.AuthorizationId)&&row.ActorLabel==r.RecordedBy?r:null;
    }
    // Same failure observed again is the same held review; a different one is a conflict.
    public static bool SameFailure(Record a,Record b)=>a.AuthorizationId==b.AuthorizationId&&a.OfferId==b.OfferId
        &&a.ReconciliationId==b.ReconciliationId&&a.ManifestSha256==b.ManifestSha256&&a.RenderId==b.RenderId&&a.Reason==b.Reason
        &&a.Class==b.Class&&a.Eligibility==b.Eligibility;
    // Controller decision for a durable record: no prior row inserts; an unreadable prior row or
    // a different failure conflicts; the same failure replays the stored record unchanged.
    public enum ReplayDecision{Insert,Replay,Conflict}
    public static ReplayDecision Decide(bool priorRowExists,Record? prior,Record candidate)=>
        !priorRowExists?ReplayDecision.Insert:prior is not null&&SameFailure(prior,candidate)?ReplayDecision.Replay:ReplayDecision.Conflict;
}
