using System.Text.Json.Nodes;
using Bliss.Api.Operations;
namespace Bliss.Tests.Api;

public sealed class GeminiRelayPreflightTests
{
    private static JsonObject Receipt() => JsonNode.Parse("""
      {"schema":"alpha.engineering-execution-readiness/v1","configured":true,"ready":true,"writesPerformed":0,
      "forcedRefs":false,"merge":false,"repositories":[
        {"repo":"Coxskull/Bliss_Bot_Chapel","status":"READY","permissions":{"metadata":"read","contents":"write","pull_requests":"write"}},
        {"repo":"Alpha-Galaxy/alpha-shipping-yard-test","status":"READY","permissions":{"metadata":"read","contents":"write","pull_requests":"write"}}
      ]}
      """)!.AsObject();

    [Fact]
    public void Requires_two_exact_authorized_ready_repositories_and_zero_writes()
    {
        Assert.True(GeminiRelayPreflight.ValidReadiness(Receipt()));
        var r = Receipt(); r["writesPerformed"] = 1;
        Assert.False(GeminiRelayPreflight.ValidReadiness(r));
        r = Receipt(); r["ready"] = false;
        Assert.False(GeminiRelayPreflight.ValidReadiness(r));
        r = Receipt(); r["repositories"]![1]!["repo"] = "other/repo";
        Assert.False(GeminiRelayPreflight.ValidReadiness(r));
        r = Receipt(); r["repositories"]![1]!["repo"] = "Coxskull/Bliss_Bot_Chapel";
        Assert.False(GeminiRelayPreflight.ValidReadiness(r));
        r = Receipt(); r["repositories"]![1]!["permissions"]!["contents"] = "read";
        Assert.False(GeminiRelayPreflight.ValidReadiness(r));
    }
}
