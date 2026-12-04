using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Bliss.Tests.Api;

public sealed class GeminiEngineeringWorkloadTests
{
    private const string Workflow = GeminiEngineeringWorkload.Repository + "/.github/workflows/agm-engineering.yml@" + GeminiEngineeringWorkload.Ref;

    private static string Token(RsaSecurityKey key, string? change = null, string? replacement = null,
        string issuer = GeminiEngineeringWorkload.Issuer, string audience = GeminiEngineeringWorkload.Audience)
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, string>
        {
            ["sub"] = "repo:" + GeminiEngineeringWorkload.Repository + ":ref:" + GeminiEngineeringWorkload.Ref,
            ["repository"] = GeminiEngineeringWorkload.Repository,
            ["repository_id"] = GeminiEngineeringWorkload.RepositoryId,
            ["repository_owner_id"] = GeminiEngineeringWorkload.OwnerId,
            ["ref"] = GeminiEngineeringWorkload.Ref,
            ["ref_type"] = "branch",
            ["workflow_ref"] = Workflow,
            ["event_name"] = "workflow_dispatch",
            ["actor_id"] = "119336582",
            ["sha"] = new string('a', 40),
            ["run_id"] = "123456",
            ["run_attempt"] = "1",
            ["jti"] = "fixture-token-123"
        };
        if (change is not null) claims[change] = replacement!;
        var signed = new JwtSecurityToken(issuer, audience,
            claims.Select(pair => new Claim(pair.Key, pair.Value))
                .Append(new Claim("iat", new DateTimeOffset(now).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)),
            notBefore: now.AddSeconds(-1), expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(signed);
    }

    [Fact]
    public void Signed_workload_is_scoped_and_has_no_human_roles()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        var principal = GeminiEngineeringWorkload.Validate(Token(key), [key], Workflow);
        Assert.NotNull(principal);
        Assert.True(principal.Identity!.IsAuthenticated);
        Assert.Equal("github-engineering:" + GeminiEngineeringWorkload.RepositoryId, principal.FindFirst("sub")!.Value);
        Assert.False(principal.IsInRole("bliss.admin"));
        Assert.Single(principal.Claims);
    }

    [Theory]
    [InlineData("repository_id", "999")]
    [InlineData("repository_owner_id", "999")]
    [InlineData("actor_id", "999")]
    [InlineData("ref", "refs/heads/feature")]
    [InlineData("workflow_ref", "untrusted")]
    [InlineData("event_name", "pull_request")]
    [InlineData("sub", "repo:untrusted/repo:ref:refs/heads/main")]
    [InlineData("sha", "invalid")]
    public void Signed_but_wrong_claims_are_denied(string claim, string value)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        Assert.Null(GeminiEngineeringWorkload.Validate(Token(key, claim, value), [key], Workflow));
    }

    [Fact]
    public void Wrong_signature_audience_or_unapproved_workflow_is_denied()
    {
        using var rsa = RSA.Create(2048);
        using var other = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        var wrong = new RsaSecurityKey(other) { KeyId = "fixture" };
        Assert.Null(GeminiEngineeringWorkload.Validate(Token(key), [wrong], Workflow));
        Assert.Null(GeminiEngineeringWorkload.Validate(Token(key, audience: "alpha-aiag://bridge-251/offline-tests/v1"), [key], Workflow));
        Assert.Null(GeminiEngineeringWorkload.Validate(Token(key, issuer: "https://untrusted.example"), [key], Workflow));
        Assert.Null(GeminiEngineeringWorkload.Validate(Token(key), [key], null));
        Assert.False(GeminiEngineeringWorkload.IsApprovedWorkflow(GeminiEngineeringWorkload.Repository + "/.github/workflows/alpha-bridge-251.yml@" + GeminiEngineeringWorkload.Ref));
    }

    [Fact]
    public async Task Disabled_and_mixed_credentials_are_denied_without_fetching_keys()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var context = new DefaultHttpContext();
        context.Request.Path = GeminiEngineeringWorkload.Route;
        context.Request.Method = "POST";
        context.Request.Headers.Authorization = "Bearer fixture";
        var called = false;
        Task Next() { called = true; return Task.CompletedTask; }
        await GeminiEngineeringWorkload.AuthenticateAsync(context, Next, config);
        Assert.Equal(401, context.Response.StatusCode);
        Assert.False(called);
        Assert.False(GeminiEngineeringWorkload.IsVerified(context));

        config["BLISS_GITHUB_ENGINEERING_AUTH_ENABLED"] = "YES";
        config["BLISS_GITHUB_ENGINEERING_WORKFLOW_REF"] = Workflow;
        context.Request.Headers.Cookie = "fixture=human";
        await GeminiEngineeringWorkload.AuthenticateAsync(context, Next, config);
        Assert.False(called);
        Assert.False(GeminiEngineeringWorkload.IsVerified(context));

        context.Request.Path = GeminiEngineeringWorkload.ReceiptRoute;
        context.Request.Method = "GET";
        Assert.True(GeminiEngineeringWorkload.IsEngineeringRequest(context));
        await GeminiEngineeringWorkload.AuthenticateAsync(context, Next, config);
        Assert.False(called);
        Assert.False(GeminiEngineeringWorkload.IsVerified(context));
        context.Request.Path = "/api/internal/gemini-second-opinion/receipt/unrelated";
        await GeminiEngineeringWorkload.AuthenticateAsync(context, Next, config);
        Assert.True(called);
        Assert.False(GeminiEngineeringWorkload.IsVerified(context));
    }
}
