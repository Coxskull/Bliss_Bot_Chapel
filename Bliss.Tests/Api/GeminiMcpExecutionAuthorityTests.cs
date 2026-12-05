using Bliss.Api.Operations;
using Microsoft.AspNetCore.DataProtection;

namespace Bliss.Tests.Api;

public sealed class GeminiMcpExecutionAuthorityTests
{
    private const string Origin = "https://bliss.example";
    private const string Relay = "https://oauth-redirect.googleusercontent.com/r/fixture";
    private const string Verifier = "fixture-verifier-0123456789-abcdefghijklmnopqrstuvwxyz";

    [Fact]
    public async Task Execution_scope_requires_explicit_consent_and_never_upgrades_read_tokens()
    {
        var keys = new EphemeralDataProtectionProvider();
        var read = new GeminiMcpAuthority(keys, Origin, "1", "owner");
        var execute = new GeminiMcpAuthority(keys, Origin, "1", "owner", true);
        var cid = read.Register([Relay])!;
        var challenge = GeminiMcpAuthority.ChallengeOf(Verifier);
        GeminiMcpAuthority.AuthorizationRequest? Request(GeminiMcpAuthority a, string? scope) =>
            a.Validate("code", cid, Relay, challenge, "S256", null, scope, Origin + "/mcp");
        var used = new HashSet<string>();
        Task<bool> Consume(string digest, CancellationToken ct) => Task.FromResult(used.Add(digest));
        Assert.Null(Request(read, GeminiMcpAuthority.CombinedScope));
        Assert.Null(Request(execute, "alpha.admin"));
        Assert.Null(Request(execute, GeminiMcpAuthority.ExecutionScope + " " + GeminiMcpAuthority.ExecutionScope));
        Assert.Equal(GeminiMcpAuthority.Scope, Request(execute, null)!.GrantedScope);
        var readRequest = Request(read, GeminiMcpAuthority.Scope)!;
        var readCode = read.IssueCode(read.ReadTicket(read.Ticket(readRequest, "owner"), "owner")!.Value.Request, "owner");
        var readToken = (await execute.RedeemAsync(readCode, cid, Relay, Verifier, Consume, default))!;
        var readGrant = execute.AuthenticateGrant("Bearer " + readToken.AccessToken)!;
        Assert.True(readGrant.CanInspect);
        Assert.False(readGrant.CanExecute);
        Assert.Equal(GeminiMcpAuthority.Scope, readToken.GrantedScope);

        var request = Request(execute, GeminiMcpAuthority.ExecutionScope + " " + GeminiMcpAuthority.Scope)!;
        Assert.Equal(GeminiMcpAuthority.CombinedScope, request.GrantedScope);
        var ticket = execute.Ticket(request, "owner");
        Assert.Null(read.ReadTicket(ticket, "owner"));
        Assert.Null(new GeminiMcpAuthority(keys, Origin, "2", "owner", true).ReadTicket(ticket, "owner"));
        var approved = execute.ReadTicket(ticket, "owner")!.Value;
        var code = execute.IssueCode(approved.Request, approved.Subject);
        Assert.Null(await read.RedeemAsync(code, cid, Relay, Verifier, Consume, default));
        var token = (await execute.RedeemAsync(code, cid, Relay, Verifier, Consume, default))!;
        Assert.Equal(GeminiMcpAuthority.CombinedScope, token.GrantedScope);
        var grant = execute.AuthenticateGrant("Bearer " + token.AccessToken)!;
        Assert.True(grant.CanExecute);
        Assert.True(grant.CanInspect);
        Assert.Null(read.AuthenticateGrant("Bearer " + token.AccessToken));
        Assert.Null(await execute.RedeemAsync(code, cid, Relay, Verifier, Consume, default));
        Assert.Null(new GeminiMcpAuthority(keys, Origin, "2", "owner", true).AuthenticateGrant("Bearer " + token.AccessToken));
    }

    [Fact]
    public async Task Execution_only_grant_cannot_pass_legacy_inspection_check()
    {
        var a = new GeminiMcpAuthority(new EphemeralDataProtectionProvider(), Origin, "1", "owner", true);
        var cid = a.Register([Relay])!;
        var req = a.Validate("code", cid, Relay, GeminiMcpAuthority.ChallengeOf(Verifier),
            "S256", null, GeminiMcpAuthority.ExecutionScope, Origin + "/mcp")!;
        var ticket = a.ReadTicket(a.Ticket(req, "owner"), "owner")!.Value;
        var token = (await a.RedeemAsync(a.IssueCode(ticket.Request, ticket.Subject), cid, Relay, Verifier,
            (_, _) => Task.FromResult(true), default))!;
        var header = "Bearer " + token.AccessToken;
        Assert.True(a.AuthenticateGrant(header)!.CanExecute);
        Assert.False(a.AuthenticateGrant(header)!.CanInspect);
        Assert.Null(a.Authenticate(header));
    }
}
