using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Bliss.Api.Operations;

// Assignment #15: reuse the existing organizational Bliss -> Factory channel.
// No new credential, public route, model request, or write operation.
public sealed class GeminiFactoryInspectionReads(IConfiguration config)
{
    private static readonly HttpClient Client = new(new HttpClientHandler
        { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(25) };
    private const string Origin = "https://alpha-hf-factory-engine-staging.up.railway.app/owner/engineering-inspection/";
    private const int MaxBytes = 12 * 1024;
    public sealed record Observation(string Source, string Resource, DateTimeOffset ObservedAtUtc,
        string Status, string? Reason, JsonElement? Data, string? EvidenceReference, string? EvidenceSha256);
    public Task<Observation> MissionControlAsync(CancellationToken ct) =>
        ReadAsync("mission_control_status","factory",new Dictionary<string,string>(),ct);
    public Task<Observation> SupabaseAsync(string alias,CancellationToken ct) =>
        alias=="factory-staging"
            ? ReadAsync("supabase_engineering_status","supabase",new Dictionary<string,string>{{"project_alias",alias}},ct)
            : Task.FromResult(Gap("supabase","unrecognized","FORBIDDEN","RESOURCE_NOT_ALLOWED"));
    public Task<Observation> ReceiptAsync(string id,CancellationToken ct) =>
        Guid.TryParseExact(id,"D",out var value) && value!=Guid.Empty
            ? ReadAsync("factory_mission_receipt","factory",new Dictionary<string,string>{{"receipt_id",value.ToString("D")}},ct)
            : Task.FromResult(Gap("factory","unrecognized","FORBIDDEN","ARGUMENT_INVALID"));
    public Task<Observation> GitHubAsync(string repo,int pull,CancellationToken ct) =>
        (repo is "Alpha-Galaxy/alpha-shipping-yard-test" or "Coxskull/Bliss_Bot_Chapel") && pull is >=1 and <=1000000
            ? ReadAsync("github_pull_request_status","github",new Dictionary<string,string>{{"repo",repo},{"pull_number",pull.ToString(System.Globalization.CultureInfo.InvariantCulture)}},ct)
            : Task.FromResult(Gap("github","unrecognized","FORBIDDEN","RESOURCE_NOT_ALLOWED"));
    // #832 CI result retrieval: check runs for the PR's current head, served by the Factory channel with its
    // repository-scoped GitHub App read authorization (checks:read). Bliss verifies the payload contract.
    public Task<Observation> GitHubChecksAsync(string repo,int pull,CancellationToken ct) =>
        (repo is "Alpha-Galaxy/alpha-shipping-yard-test" or "Coxskull/Bliss_Bot_Chapel") && pull is >=1 and <=1000000
            ? ReadAsync("github_pull_request_checks","github",new Dictionary<string,string>{{"repo",repo},{"pull_number",pull.ToString(System.Globalization.CultureInfo.InvariantCulture)}},ct)
            : Task.FromResult(Gap("github","unrecognized","FORBIDDEN","RESOURCE_NOT_ALLOWED"));
    // #481: research-only verified advertiser leads (no names/contacts), one ISO market per read.
    public Task<Observation> ResearchLeadsAsync(string market,CancellationToken ct) =>
        ResearchLeadMatching.Markets.Contains(market)
            ? ReadAsync("research_leads","factory",new Dictionary<string,string>{{"market",market}},ct)
            : Task.FromResult(Gap("factory","unrecognized","FORBIDDEN","ARGUMENT_INVALID"));
    // AGM-019 Task 7 (Factory #509): change token over the full verified research-lead set of one market. Research signal
    // only; parsed and judged by ResearchLeadsRevision (unknown is never "unchanged").
    public Task<Observation> ResearchLeadsRevisionAsync(string market,CancellationToken ct) =>
        ResearchLeadMatching.Markets.Contains(market)
            ? ReadAsync("research_leads_revision","factory",new Dictionary<string,string>{{"market",market}},ct)
            : Task.FromResult(Gap("factory","unrecognized","FORBIDDEN","ARGUMENT_INVALID"));
    // AGM-019 Task 3: the existing 059 market intelligence (aggregate, heuristic), one ISO market per read.
    public Task<Observation> MarketIntelligenceAsync(string market,CancellationToken ct) =>
        CreatorMarketMap.MarketLanguages.ContainsKey(market)
            ? ReadAsync("market_intelligence","factory",new Dictionary<string,string>{{"market",market}},ct)
            : Task.FromResult(Gap("factory","unrecognized","FORBIDDEN","ARGUMENT_INVALID"));
    private static Observation Gap(string source,string resource,string status,string reason) =>
        new(source,resource,DateTimeOffset.UtcNow,status,reason,null,null,null);
    private static string Resource(string tool,IReadOnlyDictionary<string,string> args) =>
        tool + (args.Count==0?"":"/"+string.Join("/",args.Values));
    private async Task<Observation> ReadAsync(string tool,string source,Dictionary<string,string> args,CancellationToken ct)
    {
        var resource=Resource(tool,args);
        var token=config["FACTORY_CHANNEL_TOKEN_BLISS"];
        if(token is null||!Regex.IsMatch(token,@"\A[a-f0-9]{64}\z",RegexOptions.CultureInvariant))
            return Gap(source,resource,"UNAVAILABLE","EXISTING_CHANNEL_NOT_CONFIGURED");
        try
        {
            var query=string.Join("&",args.Select(p=>Uri.EscapeDataString(p.Key)+"="+Uri.EscapeDataString(p.Value)));
            using var req=new HttpRequestMessage(HttpMethod.Get,Origin+tool+(query.Length==0?"":"?"+query));
            req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(22));
            using var res=await Client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if(res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Gap(source,resource,"FORBIDDEN","FACTORY_CHANNEL_ACCESS_DENIED");
            if(!res.IsSuccessStatusCode)return Gap(source,resource,"ERROR","FACTORY_HTTP_"+(int)res.StatusCode);
            if(res.Content.Headers.ContentLength>MaxBytes)return Gap(source,resource,"ERROR","RESULT_TOO_LARGE");
            await using var stream=await res.Content.ReadAsStreamAsync(deadline.Token);
            using var bytes=new MemoryStream();
            var buffer=new byte[4096];
            int n;
            while((n=await stream.ReadAsync(buffer.AsMemory(),deadline.Token))!=0)
            {
                if(bytes.Length+n>MaxBytes)return Gap(source,resource,"ERROR","RESULT_TOO_LARGE");
                bytes.Write(buffer,0,n);
            }
            return Parse(bytes.ToArray(),tool,source,args);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested)
        {return Gap(source,resource,"ERROR","FACTORY_TIMEOUT");}
        catch(Exception ex) when(ex is HttpRequestException or IOException or JsonException or InvalidOperationException or ArgumentException)
        {return Gap(source,resource,"ERROR","FACTORY_READ_FAILED");}
    }
    private static string? Text(JsonElement e,string key) =>
        e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    // Factory writes JSON.stringify(body) followed by the final evidence_sha256 member.
    // Verify the exact UTF-8 bytes, not a .NET reserialization with different escaping.
    public static Observation Parse(byte[] bytes,string tool,string source,IReadOnlyDictionary<string,string> args)
    {
        var resource=Resource(tool,args);
        Observation Invalid()=>Gap(source,resource,"ERROR","FACTORY_EVIDENCE_INVALID");
        if(bytes.Length>MaxBytes)return Invalid();
        try
        {
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=32});
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return Invalid();
            string[] names=["schema","tool","source","resource","observed_at_utc","status","reason","data","evidence_reference","evidence_sha256"];
            if(!root.EnumerateObject().Select(p=>p.Name).SequenceEqual(names)||
                Text(root,"schema")!="alpha.engineering-inspection/v1"||Text(root,"tool")!=tool||Text(root,"source")!=source)return Invalid();
            var hash=Text(root,"evidence_sha256");
            if(hash is null||!Regex.IsMatch(hash,@"\A[a-f0-9]{64}\z"))return Invalid();
            var suffix=Encoding.ASCII.GetBytes(",\"evidence_sha256\":\""+hash+"\"}");
            if(!bytes.AsSpan().EndsWith(suffix))return Invalid();
            var original=bytes.AsSpan(0,bytes.Length-suffix.Length).ToArray().Concat(new byte[]{(byte)'}'}).ToArray();
            if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(original),Convert.FromHexString(hash)))return Invalid();
            var actual=root.GetProperty("resource");
            if(actual.ValueKind!=JsonValueKind.Object||actual.EnumerateObject().Count()!=args.Count||
                args.Any(p=>Text(actual,p.Key)!=p.Value))return Invalid();
            if(!DateTimeOffset.TryParse(Text(root,"observed_at_utc"),System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,out var observed))return Invalid();
            var status=Text(root,"status");
            if(status is not ("OK" or "UNAVAILABLE" or "FORBIDDEN" or "ERROR"))return Invalid();
            var reason=Text(root,"reason");
            if(reason is not null&&!Regex.IsMatch(reason,@"\A[A-Z0-9_]{1,100}\z"))return Invalid();
            var data=root.GetProperty("data");
            if(status=="OK" ? data.ValueKind!=JsonValueKind.Object : data.ValueKind!=JsonValueKind.Null)return Invalid();
            var reference=Text(root,"evidence_reference");
            if(reference is not null&&(reference.Length>300||!(reference.StartsWith("factory://",StringComparison.Ordinal)||
                reference.StartsWith("https://github.com/",StringComparison.Ordinal))))return Invalid();
            return new(source,resource,observed.ToUniversalTime(),status,reason,
                data.ValueKind==JsonValueKind.Null?null:data.Clone(),reference,hash);
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {return Invalid();}
    }
}
