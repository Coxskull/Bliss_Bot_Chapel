using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bliss.Api.Operations;

// Assignment #15. Protocol and execution component for the existing Gemini host.
// It is not an endpoint and makes no Gemini generation requests or reservations.
// The host owns authorization, cumulative model/reader budgets and durable receipts.
public sealed class GeminiInspectionFunctionDispatch(GeminiInfrastructureDeploymentReads readers)
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    public const int MaxCallsPerMission = 8;
    public sealed record Exchange(JsonElement ModelContent, JsonElement FunctionResponseContent, int CallsExecuted);
    private sealed record Call(string Name, string? Id, string Alias, string? Environment);

    public static JsonElement ToolDeclaration()
    {
        using var doc = JsonDocument.Parse("""
          {"functionDeclarations":[
            {"name":"railway_deployment_status","description":"Inspect the latest deployment attempt of one approved ALPHA Railway service. Not proof of the active deployment.",
             "parameters":{"type":"OBJECT","properties":{"service_alias":{"type":"STRING","enum":["bliss-bot","factory"]},"environment":{"type":"STRING","enum":["production","staging"]}},"required":["service_alias","environment"]}},
            {"name":"vercel_deployment_status","description":"Inspect the latest ALPHA Bliss production deployment attempt. Not proof of active traffic.",
             "parameters":{"type":"OBJECT","properties":{"project_alias":{"type":"STRING","enum":["bliss-bot"]}},"required":["project_alias"]}}
          ]}
          """);
        return doc.RootElement.Clone();
    }

    // All calls must be parsed and validated before any tool executes.
    // Preserve the original model content, including opaque thoughtSignature fields,
    // when the host appends it to the generateContent conversation.
    public async Task<Exchange> ExecuteAsync(JsonElement modelContent,int remainingCalls,CancellationToken ct)
    {
        if (remainingCalls is <1 or >MaxCallsPerMission) throw Invalid();
        if (modelContent.ValueKind!=JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(modelContent.GetRawText())>64000 ||
            Text(modelContent,"role")!="model" ||
            !modelContent.TryGetProperty("parts",out var parts) || parts.ValueKind!=JsonValueKind.Array)
            throw Invalid();

        var calls=new List<Call>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        var targets=new HashSet<(string,string,string?)>();
        foreach(var part in parts.EnumerateArray())
        {
            if(part.ValueKind!=JsonValueKind.Object)throw Invalid();
            if(!part.TryGetProperty("functionCall",out var fc))continue;
            if(fc.ValueKind!=JsonValueKind.Object || !ExactFields(fc,"name","args","id") ||
                !fc.TryGetProperty("args",out var args) || args.ValueKind!=JsonValueKind.Object)
                throw Invalid();
            var name=Text(fc,"name");
            string? id=null;
            if(fc.TryGetProperty("id",out _))
            {
                id=Text(fc,"id");
                if(id is null || !Regex.IsMatch(id,@"\A[A-Za-z0-9_.:-]{1,128}\z") || !ids.Add(id))
                    throw Invalid();
            }
            Call call;
            if(name=="railway_deployment_status" && ExactFields(args,"service_alias","environment"))
            {
                var alias=Text(args,"service_alias"); var env=Text(args,"environment");
                if(!((alias=="bliss-bot" && env=="production") || (alias=="factory" && env=="staging")))
                    throw Invalid();
                call=new(name,id,alias!,env);
            }
            else if(name=="vercel_deployment_status" && ExactFields(args,"project_alias") &&
                Text(args,"project_alias")=="bliss-bot")
                call=new(name,id,"bliss-bot",null);
            else throw Invalid();
            if(!targets.Add((call.Name,call.Alias,call.Environment)) || calls.Count>=remainingCalls)
                throw Invalid();
            calls.Add(call);
        }
        if(calls.Count==0)throw Invalid();
        var replies=new List<object>(calls.Count);
        foreach(var call in calls)
        {
            ct.ThrowIfCancellationRequested();
            var result=call.Name=="railway_deployment_status"
                ? await readers.RailwayAsync(call.Alias,call.Environment!,ct)
                : await readers.VercelAsync(call.Alias,ct);
            var response=new Dictionary<string,object?> {
                ["name"]=call.Name,["response"]=JsonSerializer.SerializeToElement(result,WebJson)
            };
            if(call.Id is not null)response["id"]=call.Id;
            replies.Add(new {functionResponse=response});
        }
        return new(modelContent.Clone(),JsonSerializer.SerializeToElement(new{role="user",parts=replies},WebJson),calls.Count);
    }

    private static string? Text(JsonElement e,string name) =>
        e.ValueKind==JsonValueKind.Object && e.TryGetProperty(name,out var v) && v.ValueKind==JsonValueKind.String
            ? v.GetString():null;
    private static bool ExactFields(JsonElement e,params string[] allowed)
    {
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in e.EnumerateObject())
            if(!allowed.Contains(p.Name,StringComparer.Ordinal)||!seen.Add(p.Name))return false;
        return true;
    }
    private static InvalidOperationException Invalid()=>new("GEMINI_INSPECTION_FUNCTION_CALL_INVALID");
}
