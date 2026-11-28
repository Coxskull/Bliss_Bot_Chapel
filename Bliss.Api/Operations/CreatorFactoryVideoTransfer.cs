using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
namespace Bliss.Api.Operations;
public static class CreatorFactoryVideoTransfer
{
    public static bool Enabled => Environment.GetEnvironmentVariable("BLISS_FACTORY_PRIVATE_VIDEO_READ")=="YES";
    private const int MaxBytes=16*1024*1024;
    private static readonly Uri Endpoint=new("https://alpha-hf-factory-engine-staging.up.railway.app/internal/bliss/held-creative-jobs/private-video");
    private static readonly HttpClient Client=new(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}){Timeout=TimeSpan.FromSeconds(45)};
    public static bool FictionalPlaybackEnabled => Environment.GetEnvironmentVariable("BLISS_FICTIONAL_PREVIEW_PLAYBACK")=="YES";
    public const string FictionalPreviewSha256="cac4bba8da33e7dba83538de5334fadecea568e46adb7562483d0a2ff832997a";
    private const string FictionalSpecSha256="40862f4c2afabeb0c00218e479fe21982fdffe8572e241f3d7dd933aa4754238";
    private const string FictionalManifestSha256="a00be413c73167b98a801922b2020350a0cc885fdb74e362a202ab048df3b4f5";
    private const string FictionalManifest="""{"handoffId":"cafe3000-0000-4000-8000-000000000001","placementId":"cafe3000-0000-4000-8000-000000000002","campaignId":"cafe3000-0000-4000-8000-000000000003","creatorId":"cafe3000-0000-4000-8000-000000000004","slotId":"cafe3000-0000-4000-8000-000000000005","candidateId":"cafe3000-0000-4000-8000-000000000006","reviewId":"cafe3000-0000-4000-8000-000000000007","advertiserApprovalId":"cafe3000-0000-4000-8000-000000000008","alphaQaApprovalId":"cafe3000-0000-4000-8000-000000000009","inventoryFitId":"cafe3000-0000-4000-8000-000000000010","quoteVersionId":"cafe3000-0000-4000-8000-000000000011","quoteLineId":"cafe3000-0000-4000-8000-000000000012","agreementEvidenceId":"cafe3000-0000-4000-8000-000000000013","imageSha256":"e69276ac3d961f7c662ca5d52a855606c022fb1a1f672e311cd8b3c48bd82658","handoffSha256":"23a4897e94954539db9c59fe5ac6dcf2a57f30a7302da01194422f8fd7588e41","agreementEvidenceSha256":"1a94041c7f5758d08b6c56f9c15c13f365ae4af224f79fb511723a104ae9b8bc","schema":"alpha-creator-fulfillment-preparation/v1","status":"PREPARATION_ONLY","delivery":"NOT_SENT","fundingVerified":false,"bookingAuthorized":false,"paymentAuthorized":false,"deliveryAuthorized":false,"factoryDispatchAuthorized":false,"slotType":"PERIMETER_OVERLAY","startSecond":0,"durationSeconds":2,"imageWidth":960,"imageHeight":270}""";
    public static Task<byte[]?> ReadFictional(CancellationToken ct)
    {
        if(!FictionalPlaybackEnabled || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FictionalManifest))).ToLowerInvariant()!=FictionalManifestSha256)
            return Task.FromResult<byte[]?>(null);
        return ReadVerified(FictionalManifest,FictionalSpecSha256,FictionalPreviewSha256,ct);
    }
    public static Task<byte[]?> Read(string body,string specSha256,string previewSha256,CancellationToken ct) =>
        Enabled ? ReadVerified(body,specSha256,previewSha256,ct) : Task.FromResult<byte[]?>(null);
    private static async Task<byte[]?> ReadVerified(string body,string specSha256,string previewSha256,CancellationToken ct)
    {
        var secret=Environment.GetEnvironmentVariable("BLISS_FACTORY_CREATIVE_INTAKE_HMAC_KEY");
        if(!CreatorCompensationProposal.ValidDocumentHash(secret)||!CreatorCompensationProposal.ValidDocumentHash(specSha256)
            ||!CreatorCompensationProposal.ValidDocumentHash(previewSha256)||Encoding.UTF8.GetByteCount(body)>16384)return null;
        var timestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var signed=Encoding.UTF8.GetBytes("alpha-bliss-private-video-read-v1\n"+timestamp+"\n"+specSha256+"\n"+previewSha256+"\n"+body);
        using var req=new HttpRequestMessage(HttpMethod.Post,Endpoint);
        req.Content=new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        req.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
        req.Headers.Add("X-Alpha-Timestamp",timestamp);
        req.Headers.Add("X-Alpha-Signature",Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(secret!),signed)).ToLowerInvariant());
        req.Headers.Add("X-Alpha-Spec-Sha256",specSha256);
        req.Headers.Add("X-Alpha-Preview-Sha256",previewSha256);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try{
            using var response=await Client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if(!response.IsSuccessStatusCode||response.Content.Headers.ContentType?.MediaType!="video/mp4"
                ||response.Content.Headers.ContentLength is not long len||len<12||len>MaxBytes
                ||!response.Headers.TryGetValues("X-Alpha-Preview-Sha256",out var values)||!values.SequenceEqual(new[]{previewSha256}))return null;
            await using var stream=await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes=new byte[(int)len];
            await stream.ReadExactlyAsync(bytes,deadline.Token);
            if(!bytes.AsSpan(4,4).SequenceEqual("ftyp"u8)||await stream.ReadAsync(new byte[1],deadline.Token)!=0
                ||Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=previewSha256)return null;
            return bytes;
        }catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException){return null;}
    }
}
