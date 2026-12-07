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
    public const string Infrastructure="INFRASTRUCTURE_INTERRUPTION",Qa="QA_FAILURE",Unconfirmed="UNCONFIRMED_CAUSE";
    public static readonly string[] Reasons=["RENDER_INTERRUPTED","STOP_UNVERIFIED","RENDER_PROCESS_FAILED","VIDEO_QA_FAILED","RENDER_FAILED"];
    private static readonly string[] FailureKeys=["schema","manifestSha256","order","state","authorizationId","authorizationSha256","renderId",
        "reason","failedAt","release","delivery"];
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);

    public sealed record Failure(string Reason,Guid RenderId,DateTimeOffset? FailedAt);
    // Only a confirmed infrastructure interruption may be proposed for a separately
    // authorized recovery. A QA failure never is; an unconfirmed cause needs staff review.
    public static (string Class,bool RecoveryEligible) Classify(string reason)=>reason switch
    {
        "RENDER_INTERRUPTED" or "STOP_UNVERIFIED"=>(Infrastructure,true),
        "VIDEO_QA_FAILED"=>(Qa,false),
        _=>(Unconfirmed,false)
    };

    private static string? Str(JsonElement o,string k)=>o.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    private static bool SameGuid(string? value,Guid expected)=>Guid.TryParseExact(value,"D",out var g)&&g==expected;
    private static bool ExactKeys(JsonElement o,IReadOnlyCollection<string> keys)=>o.ValueKind==JsonValueKind.Object
        &&o.EnumerateObject().Count()==keys.Count&&keys.All(k=>o.TryGetProperty(k,out _));

    // Bound to Bliss's own recorded authorization: manifest, every order id,
    // authorization id and digest. Anything else is not a failure receipt.
    public static Failure? ValidateFailure(StarterVideoRenderAuthorization.Authorization a,JsonElement r)
    {
        try
        {
            if(!ExactKeys(r,FailureKeys)||Str(r,"schema")!=FailureSchema||Str(r,"manifestSha256")!=a.ManifestSha256
                ||Str(r,"state")!="RENDER_FAILED"||Str(r,"release")!="HELD"||Str(r,"delivery")!="NOT_SENT")return null;
            var order=r.GetProperty("order");
            if(!ExactKeys(order,["offerId","campaignId","workspaceId","reconciliationId"])||!SameGuid(Str(order,"offerId"),a.OfferId)
                ||!SameGuid(Str(order,"campaignId"),a.CampaignId)||!SameGuid(Str(order,"workspaceId"),a.WorkspaceId)
                ||!SameGuid(Str(order,"reconciliationId"),a.ReconciliationId))return null;
            if(!SameGuid(Str(r,"authorizationId"),a.AuthorizationId)||Str(r,"authorizationSha256")!=StarterVideoRenderAuthorization.Digest(a)
                ||!Guid.TryParseExact(Str(r,"renderId"),"D",out var renderId)||renderId==Guid.Empty)return null;
            var reason=Str(r,"reason");
            if(reason is null||!Reasons.Contains(reason))return null;
            DateTimeOffset? failedAt=null;
            var failed=r.GetProperty("failedAt");
            if(failed.ValueKind==JsonValueKind.String)
            {
                if(!DateTimeOffset.TryParse(failed.GetString(),System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal,out var at))return null;
                failedAt=at.ToUniversalTime();
            }
            else if(failed.ValueKind!=JsonValueKind.Null)return null;
            return new(reason,renderId,failedAt);
        }
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException){return null;}
    }

    public sealed record Record(string Schema,Guid AuthorizationId,Guid OfferId,Guid ReconciliationId,string ManifestSha256,
        Guid RenderId,string Reason,string Class,bool RecoveryEligible,bool RecoveryAuthorized,bool AutomaticRetry,
        string Release,string Delivery,string RecordedBy,DateTimeOffset RecordedAt);
    public static Guid Id(Guid authorizationId)=>StarterArtworkDelivery.StableId(Action,authorizationId.ToString("N"));
    public static Record Build(StarterVideoRenderAuthorization.Authorization a,Failure f,string recordedBy,DateTimeOffset now)
    {
        var (cls,eligible)=Classify(f.Reason);
        return new(Schema,a.AuthorizationId,a.OfferId,a.ReconciliationId,a.ManifestSha256,f.RenderId,f.Reason,cls,eligible,
            false,false,"HELD","NOT_SENT",recordedBy,now);
    }
    public static string? Canonical(Record? r)
    {
        if(r is null||r.Schema!=Schema||r.AuthorizationId==Guid.Empty||r.OfferId==Guid.Empty||r.ReconciliationId==Guid.Empty
            ||r.RenderId==Guid.Empty||r.ManifestSha256 is not {Length:64}||!r.ManifestSha256.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')
            ||!Reasons.Contains(r.Reason)||Classify(r.Reason)!=(r.Class,r.RecoveryEligible)||r.RecoveryAuthorized||r.AutomaticRetry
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
        &&a.ReconciliationId==b.ReconciliationId&&a.ManifestSha256==b.ManifestSha256&&a.RenderId==b.RenderId&&a.Reason==b.Reason;
}
