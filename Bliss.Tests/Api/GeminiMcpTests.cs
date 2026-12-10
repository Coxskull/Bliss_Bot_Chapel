using System.Security.Claims;
using Bliss.Api.Controllers;
using Bliss.Api.Security;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// No network: Railway/Vercel/Stripe readers report missing credentials locally.
public sealed class GeminiMcpTests
{
    private const string Origin = "https://bliss.example";
    private const string Relay = "https://oauth-redirect.googleusercontent.com/r/user_bound_custom-mcp-fixture";
    private static readonly IDataProtectionProvider Keys = new EphemeralDataProtectionProvider();
    private static GeminiMcpAuthority Authority(string version = "1") => new(Keys, Origin, version, "owner-sub");

    [Fact]
    public void Authenticated_execution_evidence_distinguishes_actual_observation_from_protocol_success()
    {
        var request = JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"mission_control_status","arguments":{"private":"do not log"}}}""");
        var digest = new string('a', 64);
        var response = new JsonObject
        {
            ["result"] = new JsonObject
            {
                ["structuredContent"] = new JsonObject
                {
                    ["untrusted_observation"] = new JsonObject
                    {
                        ["status"] = "OK", ["evidence_sha256"] = digest,
                        ["data"] = new JsonObject { ["private"] = "do not log" }
                    }
                }
            }
        };
        Assert.Equal(("tools/call", "mission_control_status", "OK", digest),
            GeminiMcpController.ExecutionEvidence(request, response));
        response["result"]!["structuredContent"]!["untrusted_observation"]!["status"] = "UNAVAILABLE";
        Assert.Equal(("tools/call", "mission_control_status", "UNAVAILABLE", digest),
            GeminiMcpController.ExecutionEvidence(request, response));
        Assert.Equal(("tools/call", "mission_control_status", "RPC_ERROR", "NONE"),
            GeminiMcpController.ExecutionEvidence(request, new JsonObject { ["error"] = new JsonObject() }));
        Assert.Equal(("tools/list", "NONE", "RESULT", "NONE"), GeminiMcpController.ExecutionEvidence(
            JsonNode.Parse("""{"method":"tools/list"}"""), new JsonObject { ["result"] = new JsonObject() }));
        Assert.Equal(("OTHER", "NONE", "NOTIFICATION", "NONE"),
            GeminiMcpController.ExecutionEvidence(JsonNode.Parse("""{"method":"private input"}"""), null));
        request!["params"]!["name"] = "secret-not-an-allowed-tool";
        response["result"]!["structuredContent"]!["untrusted_observation"]!["status"] = "secret-not-a-status";
        response["result"]!["structuredContent"]!["untrusted_observation"]!["evidence_sha256"] = new string('z', 64);
        Assert.Equal(("tools/call", "NONE", "OTHER", "NONE"), GeminiMcpController.ExecutionEvidence(request, response));
    }

    [Fact]
    public async Task Refresh_and_access_survive_independent_providers_using_existing_key_directory()
    {
        var directory = Directory.CreateTempSubdirectory("bliss-mcp-persistence-");
        try
        {
            IDataProtectionProvider Provider() => DataProtectionProvider.Create(directory, options => options.SetApplicationName("BlissBotChapel"));
            var initial = new GeminiMcpAuthority(Provider(), Origin, "1", "owner-sub");
            var clientId = initial.Register(new[] { Relay })!;
            const string verifier = "fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";
            var request = initial.Validate("code", clientId, Relay, GeminiMcpAuthority.ChallengeOf(verifier),
                "S256", "s", null, Origin + "/mcp")!;
            var grant = (await initial.RedeemAsync(initial.IssueCode(request, "owner-sub"), clientId, Relay, verifier,
                (_, _) => Task.FromResult(true), default))!;
            var reopened = new GeminiMcpAuthority(Provider(), Origin, "1", "owner-sub");
            Assert.Equal("owner-sub", reopened.Authenticate("Bearer " + grant.AccessToken));
            var refreshed = reopened.Refresh(grant.RefreshToken, clientId, null)!;
            Assert.Equal(grant.RefreshToken, refreshed.RefreshToken);
            Assert.Equal("owner-sub", reopened.Authenticate("Bearer " + refreshed.AccessToken));
            Assert.Equal(GeminiMcpAuthority.Scope, refreshed.GrantedScope);
            Assert.Null(new GeminiMcpAuthority(Provider(), Origin, "2", "owner-sub").Refresh(grant.RefreshToken, clientId, null));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Configured_verified_owner_can_inspect_without_registration_review_membership()
    {
        const string owner = "11111111-1111-4111-8111-111111111111";
        const string other = "22222222-2222-4222-8222-222222222222";
        const string issuer = "https://issuer.example";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:GeminiMcp:Enabled"] = "true",
            ["Runtime:GeminiMcp:PublicOrigin"] = Origin,
            ["Runtime:GeminiMcp:OwnerSubject"] = owner
        }).Build();
        var auth = new BlissAuthenticationOptions
        {
            Enabled = true, SupabaseEnabled = true, StaffCreativeReadinessRequested = true,
            Authority = issuer, ApprovedTestSubjects = [owner, other],
            ApprovedRegistrationOperatorSubjects = [other]
        };
        ClaimsPrincipal Principal(string subject = owner, string verified = "true",
            string role = "bliss.operator", string roleIssuer = issuer, bool tenantClaim = false)
        {
            var claims = new List<Claim>
            {
                new("sub", subject),
                new("email_verified", verified),
                new(auth.RoleClaimType, role, ClaimValueTypes.String, roleIssuer, roleIssuer)
            };
            if (tenantClaim) claims.Add(new(auth.AdvertiserIdClaimType, other));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        }
        Assert.True(GeminiMcpController.IsEnabled(config, auth));
        Assert.True(GeminiMcpController.IsApprovedOwner(Principal(), config, auth));
        Assert.Equal("APPROVED", GeminiMcpController.OwnerAuthorizationOutcome(Principal(), config, auth));
        Assert.Equal("OWNER_SUBJECT_MISMATCH", GeminiMcpController.OwnerAuthorizationOutcome(Principal(other), config, auth));
        Assert.Equal("EMAIL_NOT_VERIFIED", GeminiMcpController.OwnerAuthorizationOutcome(Principal(verified: "false"), config, auth));
        Assert.Equal("OWNER_ROLE_INVALID", GeminiMcpController.OwnerAuthorizationOutcome(Principal(role: "bliss.viewer"), config, auth));
        Assert.Equal("INCOMPATIBLE_ACCOUNT_CONTEXT", GeminiMcpController.OwnerAuthorizationOutcome(Principal(tenantClaim: true), config, auth));
        Assert.False(GeminiMcpController.IsApprovedOwner(Principal(other), config, auth));
        Assert.False(GeminiMcpController.IsApprovedOwner(Principal(verified: "false"), config, auth));
        Assert.False(GeminiMcpController.IsApprovedOwner(Principal(role: "bliss.viewer"), config, auth));
        Assert.False(GeminiMcpController.IsApprovedOwner(Principal(roleIssuer: "https://untrusted.example"), config, auth));
        Assert.False(GeminiMcpController.IsApprovedOwner(Principal(tenantClaim: true), config, auth));
        Assert.False(StaffCreativeReadinessController.IsStaff(Principal(), auth));
        auth.ApprovedAdvertiserSubjects = [owner];
        Assert.False(GeminiMcpController.IsEnabled(config, auth));
    }

    [Theory]
    [InlineData(false, false, GeminiMcpAuthority.Scope)]
    [InlineData(true, false, GeminiMcpAuthority.Scope)]
    [InlineData(true, true, GeminiMcpAuthority.CombinedScope)]
    public void Dynamic_registration_advertises_only_configured_scopes_without_granting_execution(
        bool execution, bool relay, string expected)
    {
        const string owner = "11111111-1111-4111-8111-111111111111";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:GeminiMcp:Enabled"] = "true",
            ["Runtime:GeminiMcp:PublicOrigin"] = Origin,
            ["Runtime:GeminiMcp:OwnerSubject"] = owner,
            [GeminiMcpController.ExecutionEnabledKey] = execution.ToString(),
            [FactoryRepositoryWriter.EnabledKey] = relay.ToString(),
            [FactoryRepositoryWriter.TokenKey] = new string('a', 64)
        }).Build();
        var auth = new BlissAuthenticationOptions
        {
            Enabled = true, SupabaseEnabled = true, StaffCreativeReadinessRequested = true,
            Authority = "https://issuer.example", ApprovedTestSubjects = [owner]
        };
        var controller = new GeminiMcpController(config, Keys, auth, null!)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        using var body = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(new { redirect_uris = new[] { Relay } }));
        var registration = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(controller.Register(body.RootElement));
        Assert.Equal(201, registration.StatusCode);
        var metadata = Assert.IsType<Dictionary<string, object>>(registration.Value);
        Assert.Equal(expected, metadata["scope"]);
        Assert.False(metadata.ContainsKey("access_token"));
        var clientId = Assert.IsType<string>(metadata["client_id"]);
        var authority = new GeminiMcpAuthority(Keys, Origin, "1", owner, execution && relay);
        var request = authority.Validate("code", clientId, Relay,
            GeminiMcpAuthority.ChallengeOf("fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz"),
            "S256", null, null, Origin + "/mcp");
        Assert.NotNull(request);
        Assert.Equal(GeminiMcpAuthority.Scope, request!.GrantedScope);
    }

    [Theory]
    [InlineData(Relay, true)]
    [InlineData("https://oauth-redirect-2.googleusercontent.com/r/x", true)]
    [InlineData("https://evil.example/r/x", false)]
    [InlineData("http://oauth-redirect.googleusercontent.com/r/x", false)]
    [InlineData("https://oauth-redirect.googleusercontent.com.evil.example/r", false)]
    [InlineData("https://user@oauth-redirect.googleusercontent.com/r", false)]
    [InlineData("https://sites.googleusercontent.com/r", false)]
    public void Only_the_Gemini_oauth_relay_may_receive_codes(string uri, bool allowed) =>
        Assert.Equal(allowed, GeminiMcpAuthority.ValidRedirect(uri));

    [Fact]
    public void Origin_must_be_bare_https()
    {
        Assert.Equal(Origin, GeminiMcpAuthority.ValidOrigin(Origin + "/"));
        Assert.Null(GeminiMcpAuthority.ValidOrigin("http://bliss.example"));
        Assert.Null(GeminiMcpAuthority.ValidOrigin(Origin + "/path"));
        Assert.Null(GeminiMcpAuthority.ValidOrigin(null));
    }

    [Fact]
    public async Task Pkce_code_flow_issues_owner_bound_tokens_and_version_rotation_revokes_them()
    {
        var a = Authority();
        var consumed = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        Task<bool> Consume(string digest, CancellationToken ct) => Task.FromResult(consumed.TryAdd(digest, 0));
        Assert.Null(a.Register(new[] { "https://evil.example/cb" }));
        var clientId = a.Register(new[] { Relay })!;
        Assert.Equal(new[] { Relay }, a.RedirectsOf(clientId));

        const string verifier = "fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";
        var challenge = GeminiMcpAuthority.ChallengeOf(verifier);
        Assert.Null(a.Validate("code", clientId, "https://evil.example/cb", challenge, "S256", "s", null, null));
        Assert.Null(a.Validate("code", clientId, Relay, challenge, "plain", "s", null, null));
        Assert.Null(a.Validate("code", clientId, Relay, challenge, "S256", "s", null, "https://other.example/mcp"));
        Assert.Null(a.Validate("code", clientId, Relay, challenge, "S256", "s", "admin", null));
        var request = a.Validate("code", clientId, Relay, challenge, "S256", "state-1", GeminiMcpAuthority.Scope, Origin + "/mcp")!;

        var ticket = a.Ticket(request, "owner-sub");
        Assert.Null(a.ReadTicket(ticket, "someone-else"));
        var (approved, subject) = a.ReadTicket(ticket, "owner-sub")!.Value;
        var code = a.IssueCode(approved, subject);

        Assert.Null(await a.RedeemAsync(code, clientId, Relay, verifier.Replace('f', 'g'), Consume, default));
        Assert.Null(await a.RedeemAsync(code, a.Register(new[] { Relay })! + "x", Relay, verifier, Consume, default));
        Assert.Null(await a.RedeemAsync(code, clientId, Relay + "/other", verifier, Consume, default));
        var wrongOwner = new GeminiMcpAuthority(Keys, Origin, "1", "different-owner");
        Assert.Null(await wrongOwner.RedeemAsync(code, clientId, Relay, verifier, Consume, default));
        var tokens = (await a.RedeemAsync(code, clientId, Relay, verifier, Consume, default))!;
        Assert.Null(await a.RedeemAsync(code, clientId, Relay, verifier, Consume, default));
        Assert.Equal(3600, tokens.ExpiresIn);
        Assert.Equal("owner-sub", a.Authenticate("Bearer " + tokens.AccessToken));
        Assert.Null(a.Authenticate(tokens.AccessToken));
        Assert.Null(new GeminiMcpAuthority(Keys, "https://other.example", "1", "owner-sub").Authenticate("Bearer " + tokens.AccessToken));
        Assert.Null(wrongOwner.Authenticate("Bearer " + tokens.AccessToken));

        var rotated = Authority("2");
        Assert.Null(rotated.Authenticate("Bearer " + tokens.AccessToken));
        Assert.Null(await rotated.RedeemAsync(code, clientId, Relay, verifier, Consume, default));
    }

    [Fact]
    public async Task Refresh_grant_returns_the_same_refresh_token_and_stays_owner_client_resource_and_scope_bound()
    {
        var a = Authority();
        var consumed = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        Task<bool> Consume(string digest, CancellationToken ct) => Task.FromResult(consumed.TryAdd(digest, 0));
        var clientId = a.Register(new[] { Relay })!;
        const string verifier = "fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";
        var request = a.Validate("code", clientId, Relay, GeminiMcpAuthority.ChallengeOf(verifier), "S256", "s", null, Origin + "/mcp")!;
        var tokens = (await a.RedeemAsync(a.IssueCode(request, "owner-sub"), clientId, Relay, verifier, Consume, default))!;
        Assert.NotNull(tokens.RefreshToken);
        Assert.Null(a.Authenticate("Bearer " + tokens.RefreshToken)); // a refresh token is never an access token

        var refreshed = a.Refresh(tokens.RefreshToken, clientId, null)!;
        Assert.Equal(tokens.RefreshToken, refreshed.RefreshToken);       // no rotation (Gemini persistent linking)
        Assert.NotEqual(tokens.AccessToken, refreshed.AccessToken);
        Assert.Equal("owner-sub", a.Authenticate("Bearer " + refreshed.AccessToken));
        Assert.Equal(GeminiMcpAuthority.Scope, refreshed.GrantedScope);
        Assert.NotNull(a.Refresh(tokens.RefreshToken, clientId, GeminiMcpAuthority.Scope));

        Assert.Null(a.Refresh(tokens.AccessToken, clientId, null));                         // access token is not a refresh token
        Assert.Null(a.Refresh(tokens.RefreshToken, a.Register(new[] { Relay })!, null));   // other client
        Assert.Null(a.Refresh(tokens.RefreshToken, null, null));
        Assert.Null(a.Refresh(tokens.RefreshToken, clientId, GeminiMcpAuthority.CombinedScope)); // no escalation
        Assert.Null(a.Refresh(tokens.RefreshToken, clientId, "admin"));
        Assert.Null(a.Refresh(tokens.RefreshToken + "x", clientId, null));
        Assert.Null(Authority("2").Refresh(tokens.RefreshToken, clientId, null));           // version rotation revokes
        Assert.Null(new GeminiMcpAuthority(Keys, Origin, "1", "different-owner").Refresh(tokens.RefreshToken, clientId, null));
        Assert.Null(new GeminiMcpAuthority(Keys, "https://other.example", "1", "owner-sub").Refresh(tokens.RefreshToken, clientId, null));
        Assert.Equal(TimeSpan.FromDays(30), GeminiMcpAuthority.RefreshLifetime);
    }

    [Fact]
    public async Task An_execution_grant_cannot_be_refreshed_once_execution_is_switched_off()
    {
        var on = new GeminiMcpAuthority(Keys, Origin, "1", "owner-sub", executionEnabled: true);
        var consumed = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        Task<bool> Consume(string digest, CancellationToken ct) => Task.FromResult(consumed.TryAdd(digest, 0));
        var clientId = on.Register(new[] { Relay })!;
        const string verifier = "fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";
        var request = on.Validate("code", clientId, Relay, GeminiMcpAuthority.ChallengeOf(verifier), "S256", "s",
            GeminiMcpAuthority.CombinedScope, Origin + "/mcp")!;
        var tokens = (await on.RedeemAsync(on.IssueCode(request, "owner-sub"), clientId, Relay, verifier, Consume, default))!;
        Assert.Equal(GeminiMcpAuthority.CombinedScope, on.Refresh(tokens.RefreshToken, clientId, null)!.GrantedScope);
        Assert.Null(on.Refresh(tokens.RefreshToken, clientId, GeminiMcpAuthority.Scope)); // no silent scope change either way
        var off = new GeminiMcpAuthority(Keys, Origin, "1", "owner-sub", executionEnabled: false);
        Assert.Null(off.Refresh(tokens.RefreshToken, clientId, null));
    }

    [Fact]
    public async Task Durable_refresh_returns_the_same_token_only_while_the_store_extends_the_exact_grant()
    {
        var a = Authority();
        var consumed = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        Task<bool> Consume(string digest, CancellationToken ct) => Task.FromResult(consumed.TryAdd(digest, 0));
        var clientId = a.Register(new[] { Relay })!;
        const string verifier = "fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";
        var request = a.Validate("code", clientId, Relay, GeminiMcpAuthority.ChallengeOf(verifier), "S256", "s", null, Origin + "/mcp")!;
        var tokens = (await a.RedeemAsync(a.IssueCode(request, "owner-sub"), clientId, Relay, verifier, Consume, default, durable: true))!;
        var grant = Assert.IsType<GeminiMcpAuthority.RefreshGrant>(tokens.Durable);
        Assert.Equal(GeminiMcpAuthority.Hash(tokens.RefreshToken!), grant.Digest);
        Assert.Equal(("owner-sub", GeminiMcpAuthority.Hash(clientId), Origin + "/mcp", GeminiMcpAuthority.Scope, "1"),
            (grant.Subject, grant.ClientDigest, grant.Resource, grant.Scope, grant.Version));
        Assert.DoesNotContain(tokens.RefreshToken!, grant.ToString(), StringComparison.Ordinal);

        // Fails closed without the store or when the store finds no matching active row.
        Assert.Null(a.Refresh(tokens.RefreshToken, clientId, null));
        Assert.Null(await a.RefreshAsync(tokens.RefreshToken, clientId, null, (_, _) => Task.FromResult(false), default));

        GeminiMcpAuthority.RefreshGrant? seen = null;
        var refreshed = (await a.RefreshAsync(tokens.RefreshToken, clientId, null, (g, _) => { seen = g; return Task.FromResult(true); }, default))!;
        Assert.Equal(grant, seen);
        Assert.Equal(tokens.RefreshToken, refreshed.RefreshToken); // never rotated
        Assert.Equal("owner-sub", a.Authenticate("Bearer " + refreshed.AccessToken));

        // Binding checks still run before the store is consulted.
        var calls = 0;
        Task<bool> Count(GeminiMcpAuthority.RefreshGrant g, CancellationToken ct) { calls++; return Task.FromResult(true); }
        Assert.Null(await a.RefreshAsync(tokens.RefreshToken, a.Register(new[] { Relay })!, null, Count, default));
        Assert.Null(await a.RefreshAsync(tokens.RefreshToken, clientId, GeminiMcpAuthority.CombinedScope, Count, default));
        Assert.Null(await Authority("2").RefreshAsync(tokens.RefreshToken, clientId, null, Count, default));
        Assert.Null(await new GeminiMcpAuthority(Keys, Origin, "1", "different-owner").RefreshAsync(tokens.RefreshToken, clientId, null, Count, default));
        Assert.Equal(0, calls);

        // Legacy stateless grants keep working without the store and are never sent to it.
        var legacy = (await a.RedeemAsync(a.IssueCode(request, "owner-sub"), clientId, Relay, verifier, Consume, default))!;
        Assert.Null(legacy.Durable);
        Assert.NotNull(await a.RefreshAsync(legacy.RefreshToken, clientId, null, Count, default));
        Assert.Equal(0, calls);
        Assert.Equal(TimeSpan.FromDays(30), GeminiMcpAuthority.DurableRefreshInactivity);
        Assert.Equal(TimeSpan.FromDays(365), GeminiMcpAuthority.DurableRefreshAbsoluteLifetime);
    }

    [Fact]
    public void Refresh_migration_has_its_own_exact_guarded_command_and_history()
    {
        var flag = MigrationCommand.McpRefreshIncrementalArgument;
        Assert.True(MigrationCommand.McpRefreshIncrementalRequested(["--migrate", flag]));
        Assert.False(MigrationCommand.McpRefreshIncrementalRequested([flag]));
        Assert.False(MigrationCommand.McpRefreshIncrementalRequested(["--migrate", flag, "--extra"]));
        Assert.False(MigrationCommand.McpRefreshIncrementalRequested(["--migrate", MigrationCommand.CreatorIndustryIncrementalArgument]));
        var id = MigrationCommand.McpRefreshMigrationId;
        string[] known = ["prior1", "prior2", id];
        Assert.True(GeminiMcpRefreshIncrementalMigration.IsExactHistory(known, ["prior1", "prior2"], false));
        Assert.True(GeminiMcpRefreshIncrementalMigration.IsExactHistory(known, known, true));
        Assert.False(GeminiMcpRefreshIncrementalMigration.IsExactHistory(known, ["prior1"], false));
        Assert.False(GeminiMcpRefreshIncrementalMigration.IsExactHistory([..known, "future"], known, false));
        Assert.DoesNotContain("refresh_token\"", Bliss.Infrastructure.Migrations.GeminiMcpRefreshGrants.UpSql, StringComparison.Ordinal);
    }

    private static GeminiInspectionTools Tools() => GeminiInspectionTools.WithExistingReaders(new ConfigurationBuilder().Build());

    private static Task<JsonObject?> Rpc(string json) => GeminiMcpServer.HandleAsync(JsonNode.Parse(json), Tools(), CancellationToken.None);

    [Fact]
    public async Task Initialize_list_and_notifications_follow_mcp()
    {
        var init = await Rpc("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"gemini","version":"1"}}}""");
        Assert.Equal("2025-06-18", init!["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.False(init["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
        Assert.Null(await Rpc("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

        var list = (await Rpc("""{"jsonrpc":"2.0","id":"l","method":"tools/list"}"""))!["result"]!["tools"]!.AsArray();
        Assert.Equal(GeminiInspectionTools.Names, list.Select(t => t!["name"]!.GetValue<string>()));
        foreach (var tool in list)
        {
            Assert.True(tool!["annotations"]!["readOnlyHint"]!.GetValue<bool>());
            Assert.Equal("object", tool["inputSchema"]!["type"]!.GetValue<string>());
            Assert.False(tool["inputSchema"]!["additionalProperties"]!.GetValue<bool>());
        }
        var railway = list.Single(t => t!["name"]!.GetValue<string>() == "railway_deployment_status")!;
        Assert.Equal("string", railway["inputSchema"]!["properties"]!["service_alias"]!["type"]!.GetValue<string>());
        Assert.DoesNotContain("://", list.ToJsonString());

        Assert.Equal(-32601, (await Rpc("""{"jsonrpc":"2.0","id":2,"method":"resources/list"}"""))!["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32600, (await Rpc("""[{"jsonrpc":"2.0","id":3,"method":"ping"}]"""))!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Tool_calls_return_untrusted_observations_and_reject_disallowed_arguments()
    {
        var ok = (await Rpc("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"vercel_deployment_status","arguments":{"project_alias":"bliss-bot"}}}"""))!["result"]!;
        Assert.False(ok["isError"]!.GetValue<bool>());
        var observation = ok["structuredContent"]!["untrusted_observation"]!;
        Assert.Equal(("UNAVAILABLE", "RUNTIME_CREDENTIAL_NOT_CONFIGURED"),
            (observation["status"]!.GetValue<string>(), observation["reason"]!.GetValue<string>()));
        Assert.Equal(ok["structuredContent"]!.ToJsonString(), ok["content"]![0]!["text"]!.GetValue<string>());

        var rejected = (await Rpc("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"vercel_deployment_status","arguments":{"project_alias":"https://evil.example"}}}"""))!["result"]!;
        Assert.True(rejected["isError"]!.GetValue<bool>());
        Assert.Equal("ARGUMENTS_NOT_ALLOWED", rejected["structuredContent"]!["untrusted_observation"]!["reason"]!.GetValue<string>());

        // #768 Factory channel bound: without FACTORY_CHANNEL_TOKEN_BLISS it is a local, unknown gap.
        var factory = (await Rpc("""{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"mission_control_status"}}"""))!["result"]!;
        var gap = factory["structuredContent"]!["untrusted_observation"]!;
        Assert.Equal(("UNAVAILABLE", "EXISTING_CHANNEL_NOT_CONFIGURED"), (gap["status"]!.GetValue<string>(), gap["reason"]!.GetValue<string>()));
        Assert.StartsWith("alpha-evidence://", gap["evidence_ref"]!.GetValue<string>());

        Assert.Equal(-32602, (await Rpc("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"run_shell","arguments":{}}}"""))!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Inspection_error_status_sets_isError_true_while_unavailable_stays_false()
    {
        var unavailable = (await Rpc("""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"vercel_deployment_status","arguments":{"project_alias":"bliss-bot"}}}"""))!["result"]!;
        Assert.Equal("UNAVAILABLE", unavailable["structuredContent"]!["untrusted_observation"]!["status"]!.GetValue<string>());
        Assert.False(unavailable["isError"]!.GetValue<bool>());

        var failingTools = new GeminiInspectionTools
        {
            MissionControlStatus = _ => Task.FromResult(
                GeminiInspectionTools.Observation(
                    "mission-control", "status", "ERROR", "READ_FAILED"))
        };
        var errorReply = await GeminiMcpServer.HandleAsync(
            JsonNode.Parse("""{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"mission_control_status"}}"""),
            failingTools,
            CancellationToken.None);
        var errorResult = errorReply!["result"]!;
        Assert.True(errorResult["isError"]!.GetValue<bool>());
        Assert.Equal(("ERROR", "READ_FAILED"), (
            errorResult["structuredContent"]!["untrusted_observation"]!["status"]!.GetValue<string>(),
            errorResult["structuredContent"]!["untrusted_observation"]!["reason"]!.GetValue<string>()));
    }

    [Fact]
    public void Production_gate_opens_mcp_routes_only_when_enabled()
    {
        foreach (var (method, path) in new[] { ("GET", "/.well-known/oauth-authorization-server"), ("GET", "/oauth/authorize"),
                     ("POST", "/oauth/token"), ("POST", "/oauth/register"), ("POST", "/oauth/authorize/approve"), ("POST", "/mcp") })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path)));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), geminiMcpEnabled: true));
        }
        // GET/DELETE /mcp reach the controller (405 not offered / 404 off) instead of a gate 503 outage page.
        foreach (var method in new[] { "GET", "DELETE" })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString("/mcp")));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString("/mcp"), geminiMcpEnabled: true));
        }
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("PUT", new PathString("/mcp"), geminiMcpEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/mcp/other"), geminiMcpEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/oauth/other"), geminiMcpEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/oauth/authorize/approve"), geminiMcpEnabled: true));
    }

    [Fact]
    public void Consent_page_csp_allows_only_the_validated_relay_as_form_action()
    {
        var plain = new DefaultHttpContext();
        Assert.Equal("'self'", Bliss.Api.Controllers.GeminiMcpController.FormActionSources(plain));
        var consent = new DefaultHttpContext();
        consent.Items[Bliss.Api.Controllers.GeminiMcpController.FormActionItem] = "https://oauth-redirect.googleusercontent.com";
        Assert.Equal("'self' https://oauth-redirect.googleusercontent.com", Bliss.Api.Controllers.GeminiMcpController.FormActionSources(consent));
        foreach (var bad in new[] { "https://evil.example", "https://oauth-redirect.googleusercontent.com/r", "https://oauth-redirect.googleusercontent.com 'unsafe-inline'" })
        {
            var tampered = new DefaultHttpContext();
            tampered.Items[Bliss.Api.Controllers.GeminiMcpController.FormActionItem] = bad;
            Assert.Equal("'self'", Bliss.Api.Controllers.GeminiMcpController.FormActionSources(tampered));
        }
    }

    [Fact]
    public void Mission_control_composes_factory_desk_with_bliss_orders_without_altering_upstream_evidence()
    {
        var desk = GeminiInspectionTools.Observation("mission-control", "status", "OK", "",
            new JsonObject { ["orderLedgerStatus"] = "NOT_CONNECTED", ["orderLedgerSource"] = "BLISS" });
        var orders = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(
            Bliss.Api.Controllers.CommercialOrdersReadbackController.Project(new(0, 0, 0, 0), DateTimeOffset.UnixEpoch)))!;
        var composed = GeminiInspectionTools.ComposeMissionControl(desk, orders);
        Assert.Equal(("OK", "mission-control"), (composed.Status, composed.Source));
        Assert.Equal(desk.EvidenceSha256, composed.Data!["factory_evidence_sha256"]!.GetValue<string>());
        Assert.Equal(desk.EvidenceRef, composed.Data!["factory_evidence_ref"]!.GetValue<string>());
        Assert.Equal("NOT_CONNECTED", composed.Data!["factory_desk"]!["orderLedgerStatus"]!.GetValue<string>());
        Assert.Equal("CONNECTED", composed.Data!["bliss_commercial_orders"]!["ledger_status"]!.GetValue<string>());
        Assert.NotEqual(desk.EvidenceSha256, composed.EvidenceSha256);
        // Unavailable Factory desk stays unavailable; Bliss orders still travel with it.
        var gap = GeminiInspectionTools.ComposeMissionControl(
            GeminiInspectionTools.Observation("mission-control", "status", "UNAVAILABLE", "EXISTING_CHANNEL_NOT_CONFIGURED"), orders);
        Assert.Equal(("UNAVAILABLE", "EXISTING_CHANNEL_NOT_CONFIGURED"), (gap.Status, gap.Reason));
        Assert.Null(gap.Data!["factory_desk"]);
    }
}
