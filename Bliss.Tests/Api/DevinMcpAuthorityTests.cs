using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.DataProtection;

namespace Bliss.Tests.Api;

public sealed class DevinMcpAuthorityTests
{
    private const string Origin = "https://bliss.example";
    private const string Client = "https://api.devin.ai/mcp/oauth/client-metadata.json";
    private const string Callback = "https://api.devin.ai/mcp/oauth/document-callback";
    private const string Google = "https://oauth-redirect.googleusercontent.com/r/fixture";
    private const string Verifier = "fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";
    private readonly IDataProtectionProvider keys = new EphemeralDataProtectionProvider();

    private GeminiMcpAuthority Authority(string? callback = null) =>
        new(keys, Origin, "1", "owner", executionEnabled: true, devinRedirectUri: callback);

    [Theory]
    [InlineData("https://bliss-bot-production-5eb8.up.railway.app", "https://app.alphacreativecontent.com")]
    [InlineData(Origin, "")]
    public void Validated_Devin_login_binds_the_callback_to_the_consent_origin(string issuer, string expectedOrigin)
    {
        const string owner = "11111111-1111-4111-8111-111111111111";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [GeminiMcpController.EnabledKey] = "true",
            ["Runtime:GeminiMcp:PublicOrigin"] = issuer,
            ["Runtime:GeminiMcp:OwnerSubject"] = owner,
            ["Runtime:GeminiMcp:DevinRedirectUri"] = Callback
        }).Build();
        var auth = new BlissAuthenticationOptions
        {
            Enabled = true, SupabaseEnabled = true, StaffCreativeReadinessRequested = true,
            Authority = "https://issuer.example", ApprovedTestSubjects = [owner]
        };
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Host = new Microsoft.AspNetCore.Http.HostString("wrong.example");
        http.Request.Path = "/oauth/authorize";
        var challenge = GeminiMcpAuthority.ChallengeOf(Verifier);
        var resource = issuer + "/mcp";
        var query = "?response_type=code&client_id=" + Uri.EscapeDataString(Client) +
            "&redirect_uri=" + Uri.EscapeDataString(Callback) +
            "&code_challenge=" + challenge + "&code_challenge_method=S256" +
            "&resource=" + Uri.EscapeDataString(resource) + "&state=a%2Bb%26c";
        http.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(query);
        var controller = new GeminiMcpController(config, keys, auth, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        IActionResult Start(string callback) =>
            controller.Authorize("code", Client, callback, challenge, "S256", "a+b&c", null, resource);
        var result = Assert.IsType<RedirectResult>(Start(Callback));
        Assert.Equal(expectedOrigin + "/api/auth/login?returnUrl=" +
            Uri.EscapeDataString("/oauth/authorize" + query), result.Url);
        Assert.IsType<BadRequestObjectResult>(Start(Callback + "/"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(Callback + "/", false)]
    [InlineData(Callback, true)]
    public void Discovery_offers_both_required_Devin_flags_only_for_the_pinned_callback(string? callback, bool enabled)
    {
        const string owner = "11111111-1111-4111-8111-111111111111";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [GeminiMcpController.EnabledKey] = "true",
            ["Runtime:GeminiMcp:PublicOrigin"] = Origin,
            ["Runtime:GeminiMcp:OwnerSubject"] = owner,
            ["Runtime:GeminiMcp:DevinRedirectUri"] = callback
        }).Build();
        var auth = new BlissAuthenticationOptions
        {
            Enabled = true, SupabaseEnabled = true, StaffCreativeReadinessRequested = true,
            Authority = "https://issuer.example", ApprovedTestSubjects = [owner]
        };
        var controller = new GeminiMcpController(config, keys, auth, null!);
        var response = Assert.IsType<OkObjectResult>(controller.AuthorizationServer());
        var metadata = Assert.IsType<Dictionary<string, object>>(response.Value);
        Assert.Equal(Origin, metadata["issuer"]);
        foreach (var flag in new[] { "client_id_metadata_document_supported", "authorization_response_iss_parameter_supported" })
        {
            if (enabled) Assert.True(Assert.IsType<bool>(metadata[flag]));
            else Assert.DoesNotContain(flag, metadata.Keys);
        }
    }

    [Fact]
    public void Only_the_pinned_public_client_can_use_the_exact_opt_in_redirect()
    {
        var enabled = Authority(Callback);
        Assert.Null(Authority().RedirectsOf(Client));
        Assert.Equal(Callback, Assert.Single(enabled.RedirectsOf(Client)!));
        Assert.Null(enabled.RedirectsOf(Client + "?other"));
        Assert.Null(enabled.Register([Callback]));
        Assert.Null(enabled.Register([Google, Callback]));
        var google = enabled.Register([Google]);
        Assert.Equal(Google, Assert.Single(Authority().RedirectsOf(google)!));
        foreach (var invalid in new[] { Callback + "/", Callback + "?extra", Callback + "#part",
                     Callback.Replace("https:", "http:"), Callback.Replace(".ai/", ".ai.example/"),
                     Callback.Replace("document-callback", "callback") })
        {
            Assert.Null(Authority(invalid).RedirectsOf(Client));
            Assert.Null(enabled.Validate("code", Client, invalid, GeminiMcpAuthority.ChallengeOf(Verifier),
                "S256", null, null, enabled.Resource));
        }
    }

    [Fact]
    public async Task Inspection_only_consent_pkce_replay_and_disable_are_enforced()
    {
        var on = Authority(Callback);
        var off = Authority();
        var challenge = GeminiMcpAuthority.ChallengeOf(Verifier);
        GeminiMcpAuthority.AuthorizationRequest? Request(string? scope, string method = "S256") =>
            on.Validate("code", Client, Callback, challenge, method, "state", scope, on.Resource);
        Assert.Null(Request(null, "plain"));
        Assert.Null(Request(GeminiMcpAuthority.ExecutionScope));
        Assert.Null(Request(GeminiMcpAuthority.Scope + " other"));
        Assert.Null(Request(GeminiMcpAuthority.CombinedScope + " " + GeminiMcpAuthority.Scope));
        Assert.Equal(GeminiMcpAuthority.Scope, Request(null)!.GrantedScope);
        Assert.Equal(GeminiMcpAuthority.Scope,
            Request(GeminiMcpAuthority.ExecutionScope + " " + GeminiMcpAuthority.Scope)!.GrantedScope);
        var request = Request(GeminiMcpAuthority.CombinedScope)!;
        Assert.Equal(GeminiMcpAuthority.Scope, request.GrantedScope);
        var ticket = on.Ticket(request, "owner");
        Assert.Null(on.ReadTicket(ticket, "other"));
        Assert.Null(off.ReadTicket(ticket, "owner"));
        var approved = on.ReadTicket(ticket, "owner")!.Value.Request;
        var code = on.IssueCode(approved, "owner");
        var consumed = new HashSet<string>();
        Task<bool> Consume(string digest, CancellationToken _) => Task.FromResult(consumed.Add(digest));
        Assert.Null(await on.RedeemAsync(code, Client, Callback, Verifier + "x", Consume, default));
        Assert.Null(await on.RedeemAsync(code, Client, Google, Verifier, Consume, default));
        Assert.Null(await off.RedeemAsync(code, Client, Callback, Verifier, Consume, default));
        var tokens = (await on.RedeemAsync(code, Client, Callback, Verifier, Consume, default))!;
        Assert.Null(await on.RedeemAsync(code, Client, Callback, Verifier, Consume, default));
        var header = "Bearer " + tokens.AccessToken;
        Assert.Equal("owner", on.Authenticate(header));
        Assert.Equal(GeminiMcpAuthority.Scope, tokens.GrantedScope);
        Assert.True(on.AuthenticateGrant(header)!.CanInspect);
        Assert.False(on.AuthenticateGrant(header)!.CanExecute);
        Assert.Null(off.AuthenticateGrant(header));
        Assert.NotNull(on.Refresh(tokens.RefreshToken, Client, null));
        Assert.Null(on.Refresh(tokens.RefreshToken, Client, GeminiMcpAuthority.ExecutionScope));
        Assert.Null(on.Refresh(tokens.RefreshToken, Client, GeminiMcpAuthority.CombinedScope));
        Assert.Null(off.Refresh(tokens.RefreshToken, Client, null));
    }
}
