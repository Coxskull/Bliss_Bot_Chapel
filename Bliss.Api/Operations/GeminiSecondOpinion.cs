using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bliss.Api.Operations;

// Bounded, internal-only advisory adapter. No customer payload, tool, retry or automatic fallback.
public static class GeminiSecondOpinion
{
    public const string Model = "gemini-3.5-flash-lite";
    public const string Provider = "Gemini";
    public const string Prefix = "gemini-advice:";
    public const string PromptVersion = "internal-commercial-advice-v1";
    public const int MaxOutputTokens = 256;
    public const decimal MaxReservationUsd = 0.01m;
    public const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/models/" + Model + ":generateContent";
    public static string? Prompt(string topic) => topic switch
    {
        "STARTER_FULFILLMENT" => "Give three concise practical recommendations for a small advertising agency to fulfill an already accepted and paid $149 digital creative package: two static images, a short vertical video and three copy sets. Distinguish advice from verified execution. Do not invent customer facts or claim authorization.",
        "MERCHANT_QUALIFICATION" => "Give three concise recommendations for qualifying retained public business discovery records into legitimate advertising opportunities. Distinguish business identity, buyer interest and permission to contact. Do not invent prospect facts or claim authorization.",
        "CREATIVE_REVIEW" => "Give three concise quality review recommendations for a professional ten-second vertical advertising video made from approved square artwork with a blurred backdrop. Do not invent facts about an artifact or claim approval.",
        _ => null
    };
    public sealed record Reply(string Text,string ResponseId,int InputTokens,int OutputTokens,decimal MeteredEstimateUsd);
    private static int Token(JsonElement usage,string name,bool optional=false)
    {
        if(!usage.TryGetProperty(name,out var value)&&optional)return 0;
        if(value.ValueKind!=JsonValueKind.Number||!value.TryGetInt32(out var n)||n<0||n>1000000)
            throw new AiProviderException("GEMINI_USAGE_INVALID");
        return n;
    }
    public static Reply Parse(JsonElement root)
    {
        if(root.GetProperty("modelVersion").GetString()!=Model)
            throw new AiProviderException("GEMINI_MODEL_MISMATCH");
        var candidates=root.GetProperty("candidates");
        if(candidates.GetArrayLength()!=1)throw new AiProviderException("GEMINI_CANDIDATE_INVALID");
        var candidate=candidates[0];
        if(candidate.GetProperty("finishReason").GetString()!="STOP")throw new AiProviderException("GEMINI_RESPONSE_INCOMPLETE");
        var parts=candidate.GetProperty("content").GetProperty("parts");
        var lines=new List<string>();
        foreach(var part in parts.EnumerateArray())
        {
            if(part.TryGetProperty("thought",out var thought)&&thought.ValueKind==JsonValueKind.True)continue;
            if(part.TryGetProperty("functionCall",out _)||!part.TryGetProperty("text",out var text)||text.ValueKind!=JsonValueKind.String)
                throw new AiProviderException("GEMINI_NON_TEXT_RESPONSE");
            lines.Add(text.GetString()??"");
        }
        var answer=string.Join("\n",lines).Trim();
        if(answer.Length is <1 or >4000)throw new AiProviderException("GEMINI_TEXT_INVALID");
        var usage=root.GetProperty("usageMetadata");
        var input=Token(usage,"promptTokenCount");
        var output=Token(usage,"candidatesTokenCount")+Token(usage,"thoughtsTokenCount",true);
        if(input>8192||output>MaxOutputTokens)throw new AiProviderException("GEMINI_USAGE_INVALID");
        // Published standard list-rate estimate, NOT an invoice or provider-reported actual USD.
        // No caching, grounding or tool use is requested.
        var estimate=Math.Ceiling((input*0.30m+output*2.50m))/1000000m;
        var id=root.TryGetProperty("responseId",out var idNode)&&idNode.ValueKind==JsonValueKind.String?idNode.GetString()??"":"";
        if(!Regex.IsMatch(id,@"\A[A-Za-z0-9_-]{1,128}\z"))throw new AiProviderException("GEMINI_RESPONSE_ID_INVALID");
        return new(answer,id,input,output,estimate);
    }
    public static async Task<Reply> Execute(string prompt,string key,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(key)||prompt.Length>1000)throw new AiProviderException("GEMINI_NOT_CONFIGURED");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false});
        using var request=new HttpRequestMessage(HttpMethod.Post,Endpoint);
        request.Headers.Add("x-goog-api-key",key);
        request.Content=JsonContent.Create(new { contents=new[]{new{role="user",parts=new[]{new{text=prompt}}}},
            generationConfig=new{candidateCount=1,maxOutputTokens=MaxOutputTokens,thinkingConfig=new{thinkingLevel="MINIMAL"}} });
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
        if(!response.IsSuccessStatusCode)throw new AiProviderException("GEMINI_HTTP_"+(int)response.StatusCode);
        await using var stream=await response.Content.ReadAsStreamAsync(timeout.Token);
        using var bounded=new MemoryStream();
        var buffer=new byte[4096];int count;
        while((count=await stream.ReadAsync(buffer,timeout.Token))>0)
        {
            if(bounded.Length+count>65536)throw new AiProviderException("GEMINI_RESPONSE_TOO_LARGE");
            bounded.Write(buffer,0,count);
        }
        using var doc=JsonDocument.Parse(bounded.ToArray());
        var reply=Parse(doc.RootElement);
        if(reply.Text.Contains(key,StringComparison.Ordinal)||reply.ResponseId.Contains(key,StringComparison.Ordinal))throw new AiProviderException("GEMINI_OUTPUT_INVALID");
        return reply;
    }
}
