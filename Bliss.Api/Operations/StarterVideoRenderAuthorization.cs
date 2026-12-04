using System.Text.Json;
using Bliss.Domain.Entities;
namespace Bliss.Api.Operations;

// Immutable one-render authorization. It binds a single accepted order and
// original PASS artwork to the owner-selected no-audio/no-text local FFmpeg treatment.
public static class StarterVideoRenderAuthorization
{
    public const string Action="STARTER_VIDEO_RENDER_AUTHORIZATION";
    public const string Schema="alpha-starter-video-render-authorization/v1";
    public const string CostBasis="LOCAL_FFMPEG_ONLY_NO_PAID_PROVIDER_CALLS";
    public const string TreatmentSha256="6b2324319a305bebabb9b4c3b50548c4326d8db28dd1a10a17199b27fcdf2449";
    public const string TreatmentJson="""{"schema":"alpha-starter-video-treatment/v1","treatmentId":"vertical-blurred-backdrop-push-in","width":1080,"height":1920,"durationMilliseconds":10000,"framesPerSecond":24,"codec":"h264","pixelFormat":"yuv420p","audio":"NONE","foreground":{"source":"APPROVED_ARTWORK_UNCROPPED","width":1080,"height":1080,"offsetY":420,"zoomStartPermille":1000,"zoomEndPermille":1060},"backdrop":{"source":"APPROVED_ARTWORK_COVER_CROP","gaussianBlurSigma":40,"brightnessDeltaPermille":-120},"addedText":"NONE","addedLogo":"NONE"}""";
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public sealed record Authorization(string Schema,Guid AuthorizationId,Guid OfferId,Guid CampaignId,Guid WorkspaceId,
        Guid ReconciliationId,Guid SourceRunId,string SourceArtworkSha256,Guid SourceQaId,Guid BriefId,
        string BriefSha256,string RecipeSha256,string ManifestSha256,string SpecSha256,int RevisionRound,
        string TreatmentSha256,string TreatmentJson,string SourceCustodyReceiptSha256,string PaymentReceiptSha256,
        string CostBasis,decimal MaxIncrementalProviderCostUsd,int RenderLimit,string Status,string Release,string Delivery,
        bool RenderAuthorized,bool DispatchAuthorized,bool PaymentAuthorized,string AuthorizedBy,DateTimeOffset AuthorizedAt);
    private static bool Hash(string? s)=>s is {Length:64}&&s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static Guid Id(string manifestSha256,int revisionRound)=>StarterArtworkDelivery.StableId(Action,manifestSha256+":"+revisionRound.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public static Authorization Build(StarterVideoManifest.Manifest m,string sourceReceiptSha256,string paymentReceiptSha256,string subject,DateTimeOffset now)
        =>new(Schema,Id(ControlledAiService.Hash(StarterVideoManifest.Serialize(m)),m.RevisionRound),m.OfferId,m.CampaignId,
            m.WorkspaceId,m.ReconciliationId,m.SourceRunId,m.SourceArtworkSha256,m.SourceQaId,m.BriefId,m.BriefSha256,
            m.RecipeSha256,ControlledAiService.Hash(StarterVideoManifest.Serialize(m)),m.SpecSha256,m.RevisionRound,
            TreatmentSha256,TreatmentJson,sourceReceiptSha256,paymentReceiptSha256,CostBasis,0m,1,
            "AUTHORIZED_ONE_RENDER","HELD","NOT_SENT",true,false,false,subject,now);
    public static string? Canonical(Authorization? a)
    {
        if(a is null||a.Schema!=Schema||a.AuthorizationId!=Id(a.ManifestSha256,a.RevisionRound)
            ||new[]{a.OfferId,a.CampaignId,a.WorkspaceId,a.ReconciliationId,a.SourceRunId,a.SourceQaId,a.BriefId}.Any(x=>x==Guid.Empty)
            ||!Hash(a.SourceArtworkSha256)||!Hash(a.BriefSha256)||!Hash(a.RecipeSha256)||!Hash(a.ManifestSha256)
            ||a.SpecSha256!=StarterVideoManifest.SpecDigest(new StarterVideoManifest.Spec(1080,1920,10000,"h264"))
            ||a.SourceQaId!=PaidStarterArtworkReview.Id(a.SourceRunId)||a.RevisionRound!=0
            ||a.TreatmentSha256!=TreatmentSha256||a.TreatmentJson!=TreatmentJson
            ||!Hash(a.SourceCustodyReceiptSha256)||!Hash(a.PaymentReceiptSha256)||a.CostBasis!=CostBasis
            ||a.MaxIncrementalProviderCostUsd!=0m||a.RenderLimit!=1||a.Status!="AUTHORIZED_ONE_RENDER"
            ||a.Release!="HELD"||a.Delivery!="NOT_SENT"||!a.RenderAuthorized||a.DispatchAuthorized||a.PaymentAuthorized
            ||string.IsNullOrWhiteSpace(a.AuthorizedBy)||a.AuthorizedBy.Length>128||a.AuthorizedAt==default)return null;
        var detail=JsonSerializer.Serialize(a,Json);return detail.Length<=8192?detail:null;
    }
    public static Authorization? Parse(string? detail)
    {
        if(string.IsNullOrWhiteSpace(detail)||detail.Length>8192)return null;
        try{var a=JsonSerializer.Deserialize<Authorization>(detail,Json);return Canonical(a)==detail?a:null;}
        catch(JsonException){return null;}
    }
    public static string Digest(Authorization a)=>ControlledAiService.Hash(Canonical(a)??throw new ArgumentException("Invalid render authorization."));

    // Storage form for WeddingPlannerAuditEvents.Detail (varchar(2000)). The full
    // canonical authorization (~2.4k chars: the Web encoder escapes the embedded
    // treatment quotes) does not fit, so the stored form replaces only TreatmentJson
    // with a fixed reference bound to TreatmentSha256. Every other field is stored
    // verbatim. Loading rebuilds the exact canonical authorization and re-verifies
    // the treatment checksum; Canonical(), Digest() and RenderBody() are unchanged.
    public const string StoredTreatmentReference="BY_TREATMENT_SHA256";
    public const int MaxStoredDetailLength=2000;
    public static string? StoredDetail(Authorization? a)
    {
        if(Canonical(a) is null)return null;
        var stored=JsonSerializer.Serialize(a! with{TreatmentJson=StoredTreatmentReference},Json);
        return stored.Length<=MaxStoredDetailLength?stored:null;
    }
    public static Authorization? ParseStored(string? detail)
    {
        if(string.IsNullOrWhiteSpace(detail)||detail.Length>MaxStoredDetailLength
            ||ControlledAiService.Hash(TreatmentJson)!=TreatmentSha256)return null;
        try{
            var stored=JsonSerializer.Deserialize<Authorization>(detail,Json);
            if(stored is null||stored.TreatmentJson!=StoredTreatmentReference||stored.TreatmentSha256!=TreatmentSha256)return null;
            var full=stored with{TreatmentJson=TreatmentJson};
            return Canonical(full) is not null&&StoredDetail(full)==detail?full:null;
        }catch(JsonException){return null;}
    }
    public static bool MatchesManifest(StarterVideoManifest.Manifest? m)=>m is not null&&m.RevisionRound==0
        &&m.VideoSpec==new StarterVideoManifest.Spec(1080,1920,10000,"h264")
        &&m.SpecSha256==StarterVideoManifest.SpecDigest(new StarterVideoManifest.Spec(1080,1920,10000,"h264"));
    public static byte[] RenderBody(Authorization a)
    {
        if(Canonical(a) is null)throw new ArgumentException("Invalid render authorization.");
        using var treatment=JsonDocument.Parse(TreatmentJson);
        return JsonSerializer.SerializeToUtf8Bytes(new{schema=Schema,authorizationId=a.AuthorizationId,
            authorizationSha256=Digest(a),manifestSha256=a.ManifestSha256,treatmentSha256=TreatmentSha256,
            treatment=treatment.RootElement},Json);
    }
    public static bool Matches(WeddingPlannerAuditEvent row,Guid advertiserId,Guid workspaceId,Authorization a)
    {
        var detail=StoredDetail(a);
        return detail is not null&&row.Id==a.AuthorizationId&&row.AdvertiserId==advertiserId&&row.WorkspaceId==workspaceId
            &&row.Action==Action&&row.ActorType=="OWNER_ADMIN"&&row.Outcome=="AUTHORIZED_ONE_RENDER"
            &&row.ActorLabel==a.AuthorizedBy&&row.Detail==detail;
    }
}
