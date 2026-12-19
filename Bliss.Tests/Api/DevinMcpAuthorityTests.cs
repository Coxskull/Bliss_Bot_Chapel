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

    private const string CliCallback = "http://localhost:8765/callback";
    private const string CliEphemeral = "http://localhost:54123/callback";

    private GeminiMcpAuthority CliAuthority(bool enabled = true, string version = "1", string owner = "owner") =>
        new(keys, Origin, version, owner, executionEnabled: true, devinRedirectUri: Callback, devinCliEnabled: enabled);

    [Theory]
    [InlineData(CliCallback, true)]
    [InlineData(CliEphemeral, true)]
    [InlineData("http://localhost:65535/callback", true)]
    [InlineData("http://localhost:65536/callback", false)]
    [InlineData("http://localhost:0/callback", false)]
    [InlineData("http://localhost:80/callback", false)]
    [InlineData("http://localhost/callback", false)]
    [InlineData("http://localhost:08765/callback", false)]
    [InlineData("https://localhost:8765/callback", false)]
    [InlineData("http://localhost:8765/callback?x=1", false)]
    [InlineData("http://localhost:8765/callback#x", false)]
    [InlineData("http://localhost:8765/callback/", false)]
    [InlineData("http://localhost:8765/x/../callback", false)]
    [InlineData("http://localhost:8765/%63allback", false)]
    [InlineData("http://localhost:8765/Callback", false)]
    [InlineData("http://localhost.evil.test:8765/callback", false)]
    [InlineData("http://localhost@evil.test:8765/callback", false)]
    [InlineData("http://evil@localhost:8765/callback", false)]
    [InlineData("http://127.0.0.1:8765/callback", false)]
    [InlineData("http://[::1]:8765/callback", false)]
    [InlineData("http://LOCALHOST:8765/callback", false)]
    public void Local_callback_accepts_only_the_observed_canonical_shape(string callback, bool valid)
    {
        Assert.Equal(valid, GeminiMcpAuthority.ValidDevinCliRedirect(callback));
        Assert.Null(CliAuthority(false).Register([callback]));
        Assert.Equal(valid, CliAuthority().Register([callback]) is not null);
    }

    [Fact]
    public async Task Native_registration_is_distinct_exact_bound_read_only_and_revocable()
    {
        var on = CliAuthority();
        var off = CliAuthority(false);
        var client = on.Register([CliCallback])!;
        var another = on.Register([CliEphemeral])!;
        var google = on.Register([Google])!;
        Assert.True(on.IsDevinCliClient(client));
        Assert.True(on.IsDevinCliClient(another));
        Assert.False(on.IsDevinCliClient(Client));
        Assert.False(on.IsDevinCliClient(google));
        Assert.NotEqual(client, another);
        Assert.Equal(CliCallback, Assert.Single(on.RedirectsOf(client)!));
        Assert.Equal(CliEphemeral, Assert.Single(on.RedirectsOf(another)!));
        Assert.Null(off.RedirectsOf(client));
        Assert.Null(on.Register([CliCallback, CliEphemeral]));
        Assert.Null(on.Register([CliCallback, Google]));
        Assert.Null(on.Register([CliCallback, Callback]));
        Assert.Equal(Google, Assert.Single(off.RedirectsOf(google)!));
        Assert.Equal(Callback, Assert.Single(off.RedirectsOf(Client)!));
        var challenge = GeminiMcpAuthority.ChallengeOf(Verifier);
        GeminiMcpAuthority.AuthorizationRequest? Request(string? scope, string callback = CliCallback, string method = "S256")
            => on.Validate("code", client, callback, challenge, method, "state", scope, on.Resource);
        foreach (var scope in new[] { GeminiMcpAuthority.ExecutionScope,
                     GeminiMcpAuthority.Scope + " " + GeminiMcpAuthority.Scope, "unknown", "" })
            Assert.Null(Request(scope));
        Assert.Equal(GeminiMcpAuthority.Scope, Request(GeminiMcpAuthority.CombinedScope)!.GrantedScope);
        Assert.Equal(GeminiMcpAuthority.Scope,
            Request(GeminiMcpAuthority.ExecutionScope + " " + GeminiMcpAuthority.Scope)!.GrantedScope);
        Assert.Equal(GeminiMcpAuthority.Scope, Request(" " + GeminiMcpAuthority.Scope + " ")!.GrantedScope);
        Assert.Null(Request(null, CliEphemeral));
        Assert.Null(Request(null, method: "plain"));
        Assert.Null(on.Validate("code", Client, CliCallback, challenge, "S256", null, null, on.Resource));
        Assert.Null(on.Validate("code", google, CliCallback, challenge, "S256", null, null, on.Resource));
        Assert.Null(on.Validate("code", client, CliCallback, challenge, "S256", null, null, on.Resource + "/wrong"));
        Assert.Equal(GeminiMcpAuthority.Scope, Request(null)!.GrantedScope);
        var request = Request(GeminiMcpAuthority.CombinedScope)!;
        Assert.Equal(GeminiMcpAuthority.Scope, request.GrantedScope);
        var ticket = on.Ticket(request, "owner");
        Assert.Null(on.ReadTicket(ticket, "other"));
        Assert.Null(off.ReadTicket(ticket, "owner"));
        Assert.Null(CliAuthority(version: "2").ReadTicket(ticket, "owner"));
        var code = on.IssueCode(on.ReadTicket(ticket, "owner")!.Value.Request, "owner");
        var consumed = new HashSet<string>();
        Task<bool> Consume(string digest, CancellationToken _) => Task.FromResult(consumed.Add(digest));
        Assert.Null(await on.RedeemAsync(code, client, CliEphemeral, Verifier, Consume, default));
        Assert.Null(await on.RedeemAsync(code, another, CliCallback, Verifier, Consume, default));
        Assert.Null(await on.RedeemAsync(code, client, CliCallback, Verifier + "x", Consume, default));
        Assert.Null(await off.RedeemAsync(code, client, CliCallback, Verifier, Consume, default));
        Assert.Empty(consumed);
        var tokens = (await on.RedeemAsync(code, client, CliCallback, Verifier, Consume, default))!;
        Assert.Equal(GeminiMcpAuthority.Scope, tokens.GrantedScope);
        Assert.NotNull(tokens.RefreshToken);
        Assert.Null(await on.RedeemAsync(code, client, CliCallback, Verifier, Consume, default));
        var header = "Bearer " + tokens.AccessToken;
        Assert.True(on.AuthenticateGrant(header)!.CanInspect);
        Assert.False(on.AuthenticateGrant(header)!.CanExecute);
        Assert.Null(off.AuthenticateGrant(header));
        Assert.Null(CliAuthority(version: "2").AuthenticateGrant(header));
        Assert.Null(CliAuthority(owner: "other").AuthenticateGrant(header));
        Assert.NotNull(on.Refresh(tokens.RefreshToken, client, null));
        Assert.NotNull(on.Refresh(tokens.RefreshToken, client, GeminiMcpAuthority.Scope));
        Assert.Null(on.Refresh(tokens.RefreshToken, another, null));
        Assert.Null(on.Refresh(tokens.RefreshToken, Client, null));
        Assert.Null(on.Refresh(tokens.RefreshToken, client, GeminiMcpAuthority.ExecutionScope));
        Assert.Null(on.Refresh(tokens.RefreshToken, client, GeminiMcpAuthority.CombinedScope));
        Assert.Null(off.Refresh(tokens.RefreshToken, client, null));
        Assert.Null(CliAuthority(version: "2").Refresh(tokens.RefreshToken, client, null));
    }

    [Fact]
    public void Native_dcr_is_opt_in_and_advertises_inspection_only()
    {
        const string owner = "11111111-1111-4111-8111-111111111111";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [GeminiMcpController.EnabledKey] = "true",
            [GeminiMcpController.DevinCliEnabledKey] = "true",
            ["Runtime:GeminiMcp:PublicOrigin"] = Origin,
            ["Runtime:GeminiMcp:OwnerSubject"] = owner
        }).Build();
        var auth = new BlissAuthenticationOptions
        {
            Enabled = true, SupabaseEnabled = true, StaffCreativeReadinessRequested = true,
            Authority = "https://issuer.example", ApprovedTestSubjects = [owner]
        };
        var controller = new GeminiMcpController(config, keys, auth, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        IActionResult Register(object? scope) => controller.Register(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            redirect_uris = new[] { CliCallback }, token_endpoint_auth_method = "none", scope
        }));
        IActionResult RegisterWithoutScope() => controller.Register(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            redirect_uris = new[] { CliCallback }, token_endpoint_auth_method = "none"
        }));
        var authority = new GeminiMcpAuthority(keys, Origin, "1", owner,
            executionEnabled: true, devinCliEnabled: true);
        var challenge = GeminiMcpAuthority.ChallengeOf(Verifier);
        void AssertInspectionRegistration(IActionResult action)
        {
            var result = Assert.IsType<ObjectResult>(action);
            Assert.Equal(201, result.StatusCode);
            var body = Assert.IsType<Dictionary<string, object>>(result.Value);
            Assert.Equal(GeminiMcpAuthority.Scope, body["scope"]);
            Assert.DoesNotContain(GeminiMcpAuthority.ExecutionScope, Assert.IsType<string>(body["scope"]));
            var clientId = Assert.IsType<string>(body["client_id"]);
            Assert.True(authority.IsDevinCliClient(clientId));
            // Registration metadata can never authorize extra scopes or skip owner consent.
            Assert.Null(authority.Validate("code", clientId, CliCallback, challenge, "S256",
                null, GeminiMcpAuthority.ExecutionScope, authority.Resource));
            Assert.Null(authority.Validate("code", clientId, CliCallback, challenge, "S256",
                null, "unknown", authority.Resource));
            Assert.Equal(GeminiMcpAuthority.Scope, authority.Validate("code", clientId,
                CliCallback, challenge, "S256", null, GeminiMcpAuthority.CombinedScope, authority.Resource)!.GrantedScope);
        }
        AssertInspectionRegistration(RegisterWithoutScope());
        AssertInspectionRegistration(Register(null));
        foreach (var scope in new[] { GeminiMcpAuthority.Scope, GeminiMcpAuthority.CombinedScope,
                     GeminiMcpAuthority.ExecutionScope + " " + GeminiMcpAuthority.Scope,
                     GeminiMcpAuthority.ExecutionScope, "openid profile", "", " " + GeminiMcpAuthority.Scope + " " })
            AssertInspectionRegistration(Register(scope));
        Assert.Equal(400, Assert.IsType<ObjectResult>(Register(new[] { GeminiMcpAuthority.Scope })).StatusCode);
        config[GeminiMcpController.DevinCliEnabledKey] = "false";
        Assert.Equal(400, Assert.IsType<ObjectResult>(Register(GeminiMcpAuthority.Scope)).StatusCode);
    }

    [Theory]
    [InlineData("https://bliss-bot-production-5eb8.up.railway.app", "https://app.alphacreativecontent.com")]
    [InlineData(Origin, "")]
    public void Native_client_uses_existing_validated_owner_consent_origin(string issuer, string expectedOrigin)
    {
        const string owner = "11111111-1111-4111-8111-111111111111";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [GeminiMcpController.EnabledKey] = "true",
            [GeminiMcpController.DevinCliEnabledKey] = "true",
            ["Runtime:GeminiMcp:PublicOrigin"] = issuer,
            ["Runtime:GeminiMcp:OwnerSubject"] = owner
        }).Build();
        var auth = new BlissAuthenticationOptions
        {
            Enabled = true, SupabaseEnabled = true, StaffCreativeReadinessRequested = true,
            Authority = "https://issuer.example", ApprovedTestSubjects = [owner]
        };
        var authority = new GeminiMcpAuthority(keys, issuer, "1", owner, devinCliEnabled: true);
        var client = authority.Register([CliCallback])!;
        var challenge = GeminiMcpAuthority.ChallengeOf(Verifier);
        var resource = issuer + "/mcp";
        var query = "?response_type=code&client_id=" + Uri.EscapeDataString(client) +
            "&redirect_uri=" + Uri.EscapeDataString(CliCallback) +
            "&code_challenge=" + challenge + "&code_challenge_method=S256&resource=" + Uri.EscapeDataString(resource);
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Host = new Microsoft.AspNetCore.Http.HostString("wrong.example");
        http.Request.Path = "/oauth/authorize";
        http.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(query);
        var controller = new GeminiMcpController(config, keys, auth, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        IActionResult Start(string callback) => controller.Authorize("code", client, callback, challenge, "S256", null, null, resource);
        var result = Assert.IsType<RedirectResult>(Start(CliCallback));
        Assert.Equal(expectedOrigin + "/api/auth/login?returnUrl=" + Uri.EscapeDataString("/oauth/authorize" + query), result.Url);
        Assert.IsType<BadRequestObjectResult>(Start(CliEphemeral));
        config[GeminiMcpController.DevinCliEnabledKey] = "false";
        Assert.IsType<BadRequestObjectResult>(Start(CliCallback));
    }
}
