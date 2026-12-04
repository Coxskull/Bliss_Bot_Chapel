using System.Text.Json;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

public sealed class GeminiInfrastructureDeploymentReadsTests
{
    [Fact]
    public void Railway_projects_only_bounded_deployment_metadata()
    {
        using var json = JsonDocument.Parse("""
          {"data":{"deployments":{"edges":[{"node":{"id":"ac3b6141-bed6-4e4f-b9e4-a1706a13dcac","status":"BUILDING","createdAt":"2026-12-04T14:45:37Z","secret":"must not be returned"}}]}}}
          """);
        var result = GeminiInfrastructureDeploymentReads.ParseRailway(json.RootElement);
        Assert.NotNull(result);
        Assert.Equal("BUILDING",result.State);
        Assert.DoesNotContain("secret",JsonSerializer.Serialize(result));
        using var partial = JsonDocument.Parse("""
          {"errors":[{"message":"hidden"}],"data":{"deployments":{"edges":[]}}}
          """);
        Assert.Null(GeminiInfrastructureDeploymentReads.ParseRailway(partial.RootElement));
    }

    [Fact]
    public void Vercel_production_only_and_no_raw_metadata()
    {
        using var json = JsonDocument.Parse("""
          {"deployments":[{"uid":"dpl_Abc123","state":"READY","target":"production","created":1796395000000,"meta":{"authorEmail":"hidden"}}]}
          """);
        var result = GeminiInfrastructureDeploymentReads.ParseVercel(json.RootElement);
        Assert.NotNull(result);
        Assert.Equal("READY",result.State);
        Assert.DoesNotContain("authorEmail",JsonSerializer.Serialize(result));
        using var preview = JsonDocument.Parse("""
          {"deployments":[{"uid":"dpl_Abc123","state":"READY","target":"preview","created":1796395000000}]}
          """);
        Assert.Null(GeminiInfrastructureDeploymentReads.ParseVercel(preview.RootElement));
    }

    [Fact]
    public async Task Unknown_alias_and_missing_configuration_never_call_provider()
    {
        var reader = new GeminiInfrastructureDeploymentReads(new ConfigurationBuilder().Build());
        var denied = await reader.RailwayAsync("https://example.invalid","production",CancellationToken.None);
        Assert.Equal("FORBIDDEN",denied.Status);
        Assert.Equal("unrecognized",denied.Resource);
        var missing = await reader.RailwayAsync("factory","staging",CancellationToken.None);
        Assert.Equal("UNAVAILABLE",missing.Status);
        Assert.Null(missing.Data);
        Assert.Equal(64,missing.EvidenceSha256.Length);
        var vercel = await reader.VercelAsync("bliss-bot",CancellationToken.None);
        Assert.Equal("RUNTIME_CREDENTIAL_NOT_CONFIGURED",vercel.Reason);
        Assert.Null(vercel.Data);
    }
}
