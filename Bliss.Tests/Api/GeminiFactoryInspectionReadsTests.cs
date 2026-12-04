using System.Security.Cryptography;
using System.Text;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

public sealed class GeminiFactoryInspectionReadsTests
{
    private static byte[] Envelope(string body)
    {
        var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        return Encoding.UTF8.GetBytes(body[..^1]+",\"evidence_sha256\":\""+hash+"\"}");
    }

    [Fact]
    public void Verifies_exact_factory_evidence_and_refuses_changed_bytes_or_resource()
    {
        const string body="""
          {"schema":"alpha.engineering-inspection/v1","tool":"supabase_engineering_status","source":"supabase","resource":{"project_alias":"factory-staging"},"observed_at_utc":"2026-12-04T15:23:19.000Z","status":"OK","reason":null,"data":{"database":"POSTGRES_PRIVATE_MONITOR_CONNECTED_STOPPED","stop":"STOP"},"evidence_reference":"factory://supabase/factory-staging"}
          """;
        var args=new Dictionary<string,string>{{"project_alias","factory-staging"}};
        var bytes=Envelope(body);
        var observation=GeminiFactoryInspectionReads.Parse(bytes,"supabase_engineering_status","supabase",args);
        Assert.Equal("OK",observation.Status);
        Assert.Equal("STOP",observation.Data!.Value.GetProperty("stop").GetString());
        Assert.Equal(64,observation.EvidenceSha256!.Length);
        var altered=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("STOP\"","CLEAR\""));
        Assert.Equal("FACTORY_EVIDENCE_INVALID",GeminiFactoryInspectionReads.Parse(altered,"supabase_engineering_status","supabase",args).Reason);
        Assert.Equal("FACTORY_EVIDENCE_INVALID",GeminiFactoryInspectionReads.Parse(bytes,"supabase_engineering_status","supabase",new Dictionary<string,string>{{"project_alias","bliss"}}).Reason);
    }

    [Fact]
    public void Preserves_unknown_without_inventing_data()
    {
        const string body="""
          {"schema":"alpha.engineering-inspection/v1","tool":"github_pull_request_status","source":"github","resource":{"repo":"Coxskull/Bliss_Bot_Chapel","pull_number":"764"},"observed_at_utc":"2026-12-04T15:23:19.000Z","status":"FORBIDDEN","reason":"GITHUB_HTTP_404_NO_TOKEN","data":null,"evidence_reference":null}
          """;
        var obs=GeminiFactoryInspectionReads.Parse(Envelope(body),"github_pull_request_status","github",new Dictionary<string,string>{{"repo","Coxskull/Bliss_Bot_Chapel"},{"pull_number","764"}});
        Assert.Equal("FORBIDDEN",obs.Status);
        Assert.Equal("GITHUB_HTTP_404_NO_TOKEN",obs.Reason);
        Assert.Null(obs.Data);
        Assert.NotNull(obs.EvidenceSha256);
    }

    [Fact]
    public async Task Missing_existing_channel_or_invalid_target_never_calls_network()
    {
        var reader=new GeminiFactoryInspectionReads(new ConfigurationBuilder().Build());
        Assert.Equal("EXISTING_CHANNEL_NOT_CONFIGURED",(await reader.MissionControlAsync(CancellationToken.None)).Reason);
        Assert.Equal("EXISTING_CHANNEL_NOT_CONFIGURED",(await reader.SupabaseAsync("factory-staging",CancellationToken.None)).Reason);
        Assert.Equal("FORBIDDEN",(await reader.GitHubAsync("outside/repo",1,CancellationToken.None)).Status);
        Assert.Equal("FORBIDDEN",(await reader.ReceiptAsync("not-a-uuid",CancellationToken.None)).Status);
    }
}
