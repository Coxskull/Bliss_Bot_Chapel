using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bliss.Api.Operations;

// Agreed standalone Starter v1 interface. Never calls the renderer.
// Same existing staging destination and distinct private custody/intake keys.
public sealed class StarterFactoryVideoTransfer(HttpClient client)
{
    private const string Root="https://alpha-hf-factory-engine-staging.up.railway.app/internal/bliss/starter-video/";
    private static readonly HttpClient Shared=new(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}){Timeout=TimeSpan.FromSeconds(45)};
    public static StarterFactoryVideoTransfer Default {get;}=new(Shared);
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public sealed record Qa(int Width,int Height,string Codec,int DurationMilliseconds,int FrameCount,int Bytes,string VideoSha256);
    public sealed record Status(string Schema,string ManifestSha256,string SpecSha256,string State,string? VideoSha256,
        int? VideoBytes,string? QaReceiptSha256,Qa? QaReceipt,string Release,string Delivery,string? TreatmentSha256=null);
    public static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public static byte[]? SourceBody(StarterVideoManifest.Manifest manifest,byte[] png)
    {
        if(png.Length is <33 or >16777216||!png.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})
            ||!png.AsSpan(12,4).SequenceEqual("IHDR"u8)||Hash(png)!=manifest.SourceArtworkSha256)return null;
        var m=Encoding.UTF8.GetBytes(StarterVideoManifest.Serialize(manifest));
        if(m.Length is <2 or >16384)return null;
        var body=new byte[4+m.Length+png.Length];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(0,4),(uint)m.Length);
        m.CopyTo(body,4);png.CopyTo(body,4+m.Length);return body;
    }
    public static string Sign(string key,string domain,string timestamp,byte[] body)
    {
        using var h=IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256,Convert.FromHexString(key));
        h.AppendData(Encoding.UTF8.GetBytes(domain+"\n"+timestamp+"\n"));h.AppendData(body);
        return Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant();
    }
    private static string? Key(bool source)
    {
        var artwork=Environment.GetEnvironmentVariable("BLISS_FACTORY_PRIVATE_ARTWORK_HMAC_KEY");
        var intake=Environment.GetEnvironmentVariable("BLISS_FACTORY_CREATIVE_INTAKE_HMAC_KEY");
        return CreatorCompensationProposal.ValidDocumentHash(artwork)&&CreatorCompensationProposal.ValidDocumentHash(intake)&&artwork!=intake
            ?source?artwork:intake:null;
    }
    private static HttpRequestMessage Request(string path,string domain,byte[] body,string key,string media)
    {
        var timestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var r=new HttpRequestMessage(HttpMethod.Post,Root+path){Content=new ByteArrayContent(body)};
        r.Content.Headers.ContentType=new MediaTypeHeaderValue(media);
        r.Headers.Add("X-Alpha-Timestamp",timestamp);r.Headers.Add("X-Alpha-Signature",Sign(key,domain,timestamp,body));return r;
    }
    private static byte[] Lookup(string schema,string hash)=>JsonSerializer.SerializeToUtf8Bytes(new{schema,manifestSha256=hash},Json);
    private static async Task<byte[]?> Bounded(HttpContent content,int max,CancellationToken ct)
    {
        if(content.Headers.ContentLength>max)return null;
        await using var stream=await content.ReadAsStreamAsync(ct);
        var bytes=new byte[max+1];var count=0;
        while(count<bytes.Length){var n=await stream.ReadAsync(bytes.AsMemory(count),ct);if(n==0)break;count+=n;}
        return count is >0&&count<=max?bytes[..count]:null;
    }
    public static bool ValidStatus(StarterVideoManifest.Manifest m,Status? s)
    {
        if(s is null||s.Schema!="alpha.henry-ford.starter-video-status/v1"||s.ManifestSha256!=ControlledAiService.Hash(StarterVideoManifest.Serialize(m))
            ||s.SpecSha256!=m.SpecSha256||s.Release!="HELD"||s.Delivery!="NOT_SENT")return false;
        if(s.State=="SOURCE_HELD")return s.TreatmentSha256 is null&&s.VideoSha256 is null&&s.VideoBytes is null&&s.QaReceiptSha256 is null&&s.QaReceipt is null;
        if(s.State is "RENDER_QUEUED" or "RENDER_FAILED")return s.TreatmentSha256==StarterVideoRenderAuthorization.TreatmentSha256
            &&s.VideoSha256 is null&&s.VideoBytes is null&&s.QaReceiptSha256 is null&&s.QaReceipt is null;
        var qa=s.QaReceipt;
        return s.State=="RENDERED"&&s.TreatmentSha256==StarterVideoRenderAuthorization.TreatmentSha256
            &&qa is not null&&CreatorCompensationProposal.ValidDocumentHash(s.VideoSha256)
            &&s.VideoBytes is >=12 and <=StarterVideoManifest.MaxVideoBytes&&qa.Bytes==s.VideoBytes
            &&qa.VideoSha256==s.VideoSha256&&qa.FrameCount==240&&qa.Width==m.VideoSpec.Width&&qa.Height==m.VideoSpec.Height
            &&qa.Codec==m.VideoSpec.Codec&&qa.DurationMilliseconds==m.VideoSpec.DurationMilliseconds
            &&s.QaReceiptSha256==ControlledAiService.Hash(JsonSerializer.Serialize(qa,Json));
    }
    public async Task<JsonElement?> Admit(StarterVideoManifest.Manifest m,byte[] png,CancellationToken ct)
    {
        var key=Key(true);var body=SourceBody(m,png);if(key is null||body is null)return null;
        using var req=Request("source","alpha-bliss-starter-video-source-v1",body,key,"application/octet-stream");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try{
            using var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if(res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created)||res.Content.Headers.ContentType?.MediaType!="application/json")return null;
            var bytes=await Bounded(res.Content,4096,deadline.Token);if(bytes is null)return null;
            using var doc=JsonDocument.Parse(bytes);var r=doc.RootElement;
            if(r.GetProperty("schema").GetString()!="alpha.henry-ford.starter-video-source-custody/v1"
                ||r.GetProperty("manifestSha256").GetString()!=ControlledAiService.Hash(StarterVideoManifest.Serialize(m))
                ||r.GetProperty("sourceArtworkSha256").GetString()!=m.SourceArtworkSha256||r.GetProperty("sourceBytes").GetInt32()!=png.Length
                ||r.GetProperty("status").GetString()!="HELD_SOURCE_STORED"||r.GetProperty("release").GetString()!="HELD"
                ||r.GetProperty("delivery").GetString()!="NOT_SENT"||r.GetProperty("renderAuthorized").GetBoolean()
                ||r.GetProperty("dispatchAuthorized").GetBoolean()||r.GetProperty("paymentAuthorized").GetBoolean()
                ||!r.GetProperty("receivedAt").TryGetDateTimeOffset(out _))return null;
            return r.Clone();
        }catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException){return null;}
    }
    public async Task<Status?> ReadStatus(StarterVideoManifest.Manifest m,CancellationToken ct)
    {
        var key=Key(false);if(key is null)return null;
        using var req=Request("status","alpha-bliss-starter-video-status-v1",Lookup("alpha-starter-video-status/v1",ControlledAiService.Hash(StarterVideoManifest.Serialize(m))),key,"application/json");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try{
            using var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if(res.StatusCode!=HttpStatusCode.OK||res.Content.Headers.ContentType?.MediaType!="application/json")return null;
            var bytes=await Bounded(res.Content,8192,deadline.Token);if(bytes is null)return null;
            var s=JsonSerializer.Deserialize<Status>(bytes,Json);
            return ValidStatus(m,s)?s:null;
        }catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException or FormatException){return null;}
    }

    // AGM-019-T09 read-only production cost receipt (Factory contract #510). Observation
    // only: same intake key and transport as status; any failure is cost UNKNOWN.
    public async Task<StarterProfitability.FactoryCost> ReadCost(StarterVideoRenderAuthorization.Authorization a,CancellationToken ct)
    {
        var key=Key(false);if(key is null||StarterVideoRenderAuthorization.Canonical(a) is null)return StarterProfitability.Unknown;
        using var req=Request("cost","alpha-bliss-starter-video-cost-v1",Lookup("alpha-starter-video-cost/v1",a.ManifestSha256),key,"application/json");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try{
            using var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if(res.StatusCode!=HttpStatusCode.OK||res.Content.Headers.ContentType?.MediaType!="application/json")return StarterProfitability.Unknown;
            var bytes=await Bounded(res.Content,8192,deadline.Token);if(bytes is null)return StarterProfitability.Unknown;
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
            return StarterProfitability.ValidateCost(a,doc.RootElement);
        }catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
        {return StarterProfitability.Unknown;}
    }

    // AGM-019-T10 read-only failure lookup (contract on bridge #383). FAILED only with a
    // receipt bound to Bliss's own authorization; NOT_FAILED only on the exact 409 body.
    public const string FailureFound="FAILED",FailureNotFailed="NOT_FAILED",FailureUnavailable="UNAVAILABLE";
    public async Task<(string Status,StarterRenderException.Failure? Failure)> ReadFailure(StarterVideoRenderAuthorization.Authorization a,CancellationToken ct)
    {
        var key=Key(false);if(key is null||StarterVideoRenderAuthorization.Canonical(a) is null)return (FailureUnavailable,null);
        using var req=Request("failure","alpha-bliss-starter-video-failure-v1",Lookup("alpha-starter-video-failure/v1",a.ManifestSha256),key,"application/json");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try{
            using var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if(res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Conflict)||res.Content.Headers.ContentType?.MediaType!="application/json")
                return (FailureUnavailable,null);
            var bytes=await Bounded(res.Content,4096,deadline.Token);if(bytes is null)return (FailureUnavailable,null);
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
            if(res.StatusCode==HttpStatusCode.Conflict)
                return doc.RootElement.ValueKind==JsonValueKind.Object&&doc.RootElement.EnumerateObject().Count()==1
                    &&doc.RootElement.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.String&&error.GetString()=="NOT_FAILED"
                    ?(FailureNotFailed,null):(FailureUnavailable,null);
            var failure=StarterRenderException.ValidateFailure(a,doc.RootElement);
            return failure is null?(FailureUnavailable,null):(FailureFound,failure);
        }catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
        {return (FailureUnavailable,null);}
    }

    public sealed record RenderReceipt(string Schema,Guid AuthorizationId,string AuthorizationSha256,string ManifestSha256,
        string SpecSha256,string TreatmentSha256,Guid RenderId,string State,int RenderAttempt,string Release,
        string Delivery,bool RenderAuthorized,bool DispatchAuthorized,bool PaymentAuthorized,DateTimeOffset CreatedAt);
    public async Task<RenderReceipt?> Render(StarterVideoRenderAuthorization.Authorization authorization,CancellationToken ct)
    {
        var key=Key(false);if(key is null||StarterVideoRenderAuthorization.Canonical(authorization) is null)return null;
        var body=StarterVideoRenderAuthorization.RenderBody(authorization);
        using var req=Request("render","alpha-bliss-starter-video-render-v1",body,key,"application/json");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try{
            using var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if(res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Accepted)
                ||res.Content.Headers.ContentType?.MediaType!="application/json")return null;
            var bytes=await Bounded(res.Content,4096,deadline.Token);if(bytes is null)return null;
            var receipt=JsonSerializer.Deserialize<RenderReceipt>(bytes,Json);
            if(receipt is null||receipt.Schema!="alpha.henry-ford.starter-video-render-authorization/v1"
                ||receipt.AuthorizationId!=authorization.AuthorizationId||receipt.AuthorizationSha256!=StarterVideoRenderAuthorization.Digest(authorization)
                ||receipt.ManifestSha256!=authorization.ManifestSha256||receipt.SpecSha256!=authorization.SpecSha256
                ||receipt.TreatmentSha256!=authorization.TreatmentSha256||receipt.RenderId==Guid.Empty
                ||receipt.State is not ("RENDER_QUEUED" or "RENDERED" or "RENDER_FAILED")||receipt.RenderAttempt!=1
                ||receipt.Release!="HELD"||receipt.Delivery!="NOT_SENT"||!receipt.RenderAuthorized
                ||receipt.DispatchAuthorized||receipt.PaymentAuthorized||receipt.CreatedAt==default)return null;
            return receipt;
        }catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException or FormatException){return null;}
    }

    public async Task<byte[]?> ReadVideo(StarterVideoManifest.Manifest m,Status status,CancellationToken ct)
    {
        var key=Key(false);if(key is null||!ValidStatus(m,status)||status.State!="RENDERED")return null;
        using var req=Request("video","alpha-bliss-starter-video-read-v1",Lookup("alpha-starter-video-readback/v1",status.ManifestSha256),key,"application/json");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try{
            using var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            bool Header(string name,string expected)=>res.Headers.TryGetValues(name,out var v)&&v.SequenceEqual(new[]{expected});
            if(res.StatusCode!=HttpStatusCode.OK||res.Content.Headers.ContentType?.MediaType!="video/mp4"
                ||res.Content.Headers.ContentLength!=status.VideoBytes||res.Headers.CacheControl?.Private!=true||res.Headers.CacheControl?.NoStore!=true
                ||!Header("X-Content-Type-Options","nosniff")||!Header("X-Alpha-Manifest-Sha256",status.ManifestSha256)
                ||!Header("X-Alpha-Spec-Sha256",m.SpecSha256)||!Header("X-Alpha-Treatment-Sha256",StarterVideoRenderAuthorization.TreatmentSha256)
                ||!Header("X-Alpha-Video-Sha256",status.VideoSha256!)
                ||!Header("X-Alpha-QA-Receipt-Sha256",status.QaReceiptSha256!)||!Header("X-Alpha-Revision-Round",m.RevisionRound.ToString(CultureInfo.InvariantCulture)))return null;
            var bytes=await Bounded(res.Content,StarterVideoManifest.MaxVideoBytes,deadline.Token);
            return bytes is {Length:>=12}&&bytes.Length==status.VideoBytes&&bytes.AsSpan(4,4).SequenceEqual("ftyp"u8)&&Hash(bytes)==status.VideoSha256?bytes:null;
        }catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException){return null;}
    }
}
