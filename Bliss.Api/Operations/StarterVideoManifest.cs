using System.Text.Json;
using Bliss.Domain.Entities;

namespace Bliss.Api.Operations;

// Shared Starter video preparation contract: no creator-placement identity,
// payment credentials, provider call, render permission or customer release.
public static class StarterVideoManifest
{
    public const string Schema="alpha-starter-video-preparation/v1";
    public const string OutputId="short_vertical_or_social_video";
    public const int MaxVideoBytes=8*1024*1024;
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public sealed record Spec(int Width,int Height,int DurationMilliseconds,string Codec);
    public sealed record Request(Spec Spec,bool ReviewedAgainstApprovedBrief);
    public sealed record Manifest(string Schema,Guid OfferId,Guid CampaignId,Guid WorkspaceId,Guid ReconciliationId,
        Guid SourceRunId,string SourceArtworkSha256,Guid SourceQaId,Guid BriefId,string BriefSha256,string RecipeSha256,
        string OutputId,int RevisionRound,Spec VideoSpec,string SpecSha256,string Status,string Release,string Delivery,
        bool RenderAuthorized,bool DispatchAuthorized);
    // Technical transport envelope only, not a prescribed commercial duration or layout.
    public static bool ValidSpec(Spec? s)=>s is not null&&s.Width is >=2 and <=3840&&s.Height is >=2 and <=3840
        &&s.Width%2==0&&s.Height%2==0&&s.DurationMilliseconds is >0 and <=120000&&s.Codec=="h264";
    public static string SpecDigest(Spec s)=>ControlledAiService.Hash(JsonSerializer.Serialize(s,Json));
    public static string Serialize(Manifest m)=>JsonSerializer.Serialize(m,Json);
    public static Manifest? Build(StarterServiceOffer.Accepted accepted,ControlledAiRun run,Request? request)
    {
        var b=PaidStarterExecution.Parse(run);
        if(request is null||!request.ReviewedAgainstApprovedBrief||!ValidSpec(request.Spec)
            ||b is null||b.OfferId!=accepted.VersionId||run.WorkspaceId!=accepted.WorkspaceId
            ||!PaidStarterArtworkReview.ValidArtwork(run))return null;
        return new(Schema,accepted.VersionId,b.CampaignId,accepted.WorkspaceId,b.ReconciliationId,run.Id,
            run.OutputSha256,PaidStarterArtworkReview.Id(run.Id),b.BriefId,b.CampaignDigest,b.RecipeDigest,
            OutputId,0,request.Spec,SpecDigest(request.Spec),"PREPARATION_ONLY","HELD","NOT_SENT",false,false);
    }
}
