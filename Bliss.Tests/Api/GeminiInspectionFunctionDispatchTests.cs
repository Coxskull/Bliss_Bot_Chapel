using System.Text.Json;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

public sealed class GeminiInspectionFunctionDispatchTests
{
    private static GeminiInspectionFunctionDispatch Create() =>
        new(new GeminiInfrastructureDeploymentReads(new ConfigurationBuilder().Build()));

    [Fact]
    public async Task Preserves_model_content_and_returns_bound_function_responses()
    {
        using var model=JsonDocument.Parse("""
          {"role":"model","parts":[
            {"functionCall":{"name":"railway_deployment_status","id":"call_1","args":{"service_alias":"factory","environment":"staging"}},"thoughtSignature":"opaque-signature"},
            {"functionCall":{"name":"vercel_deployment_status","args":{"project_alias":"bliss-bot"}}}
          ]}
          """);
        var result=await Create().ExecuteAsync(model.RootElement,2,CancellationToken.None);
        Assert.Equal(model.RootElement.GetRawText(),result.ModelContent.GetRawText());
        Assert.Equal(2,result.CallsExecuted);
        var parts=result.FunctionResponseContent.GetProperty("parts");
        Assert.Equal("user",result.FunctionResponseContent.GetProperty("role").GetString());
        var first=parts[0].GetProperty("functionResponse");
        Assert.Equal("call_1",first.GetProperty("id").GetString());
        Assert.Equal("railway_deployment_status",first.GetProperty("name").GetString());
        Assert.Equal("UNAVAILABLE",first.GetProperty("response").GetProperty("status").GetString());
        var second=parts[1].GetProperty("functionResponse");
        Assert.False(second.TryGetProperty("id",out _));
        Assert.Equal("vercel_deployment_status",second.GetProperty("name").GetString());
        Assert.Equal("UNAVAILABLE",second.GetProperty("response").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("""{"name":"run_shell","args":{}}""")]
    [InlineData("""{"name":"vercel_deployment_status","args":{"project_alias":"other"}}""")]
    [InlineData("""{"name":"vercel_deployment_status","args":{"project_alias":"bliss-bot","url":"https://example.invalid"}}""")]
    [InlineData("""{"name":"railway_deployment_status","args":{"service_alias":"factory","environment":"production"}}""")]
    [InlineData("""{"name":"vercel_deployment_status","args":{"project_alias":"bliss-bot","project_alias":"other"}}""")]
    public async Task Refuses_unapproved_calls(string call)
    {
        using var model=JsonDocument.Parse("{\"role\":\"model\",\"parts\":[{\"functionCall\":"+call+"}]}");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Create().ExecuteAsync(model.RootElement,1,CancellationToken.None));
    }

    [Fact]
    public async Task Refuses_over_budget_and_duplicate_calls()
    {
        using var model=JsonDocument.Parse("""
          {"role":"model","parts":[
            {"functionCall":{"name":"vercel_deployment_status","args":{"project_alias":"bliss-bot"}}},
            {"functionCall":{"name":"railway_deployment_status","args":{"service_alias":"factory","environment":"staging"}}}
          ]}
          """);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Create().ExecuteAsync(model.RootElement,1,CancellationToken.None));
        using var dup=JsonDocument.Parse("""
          {"role":"model","parts":[
            {"functionCall":{"name":"vercel_deployment_status","args":{"project_alias":"bliss-bot"}}},
            {"functionCall":{"name":"vercel_deployment_status","args":{"project_alias":"bliss-bot"}}}
          ]}
          """);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Create().ExecuteAsync(dup.RootElement,2,CancellationToken.None));
    }

    [Fact]
    public void Declares_only_implemented_read_functions()
    {
        var names=GeminiInspectionFunctionDispatch.ToolDeclaration().GetProperty("functionDeclarations")
            .EnumerateArray().Select(x=>x.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[]{"railway_deployment_status","vercel_deployment_status"},names);
    }
}
