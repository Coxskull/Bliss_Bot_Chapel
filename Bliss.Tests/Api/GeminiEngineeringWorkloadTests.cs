using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Bliss.Api.Controllers;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Bliss.Tests.Api;

public sealed class GeminiEngineeringWorkloadTests
{
    private const string Workflow = GeminiEngineeringWorkload.Repository + "/.github/workflows/agm-engineering.yml@" + GeminiEngineeringWorkload.Ref;

    private static string Token(RsaSecurityKey key, string? change = null, string? replacement = null,
        string issuer = GeminiEngineeringWorkload.Issuer, string audience = GeminiEngineeringWorkload.Audience,
        IReadOnlyDictionary<string, string>? overrides = null)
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
        if (overrides is not null) foreach (var pair in overrides) claims[pair.Key] = pair.Value;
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

    [Theory]
    [InlineData(GeminiEngineeringWorkload.OperationsInspectionAudience, "factory-inspection.yml")]
    [InlineData(GeminiEngineeringWorkload.CommercialOrdersAudience, "commercial-orders-readback.yml")]
    public void Scheduled_readonly_feeds_require_exact_identity_and_private_first_attempt(string audience, string file)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        var workflow = GeminiEngineeringWorkload.Repository + "/.github/workflows/" + file + "@" + GeminiEngineeringWorkload.Ref;
        var claims = new Dictionary<string, string>
        {
            ["workflow_ref"] = workflow, ["event_name"] = "schedule",
            ["repository_visibility"] = "private"
        };
        string Make(string aud, string? change = null, string? replacement = null)
        {
            var copy = new Dictionary<string, string>(claims);
            if (change is not null) copy[change] = replacement!;
            return Token(key, audience: aud, overrides: copy);
        }
        Assert.NotNull(GeminiEngineeringWorkload.Validate(Make(audience), [key], workflow, audience));
        foreach (var (claim, value) in new[]
        {
            ("repository_visibility", "public"), ("run_attempt", "2"), ("actor_id", "999"),
            ("event_name", "pull_request"), ("ref", "refs/heads/feature"),
            ("repository_id", "999"), ("repository_owner_id", "999"), ("workflow_ref", Workflow)
        })
            Assert.Null(GeminiEngineeringWorkload.Validate(Make(audience, claim, value), [key], workflow, audience));
        Assert.Null(GeminiEngineeringWorkload.Validate(Make(GeminiEngineeringWorkload.Audience), [key], workflow));
        var otherAudience = audience == GeminiEngineeringWorkload.OperationsInspectionAudience
            ? GeminiEngineeringWorkload.CommercialOrdersAudience : GeminiEngineeringWorkload.OperationsInspectionAudience;
        Assert.Null(GeminiEngineeringWorkload.Validate(Make(otherAudience), [key], workflow, otherAudience));
        Assert.Null(GeminiEngineeringWorkload.Validate(Make(audience, "workflow_ref", Workflow), [key], Workflow, audience));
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

    [Fact]
    public void Commercial_order_feed_audience_is_separate_from_engineering()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        var feed = Token(key, audience: GeminiEngineeringWorkload.CommercialOrdersAudience);
        Assert.NotNull(GeminiEngineeringWorkload.Validate(feed, [key], Workflow, GeminiEngineeringWorkload.CommercialOrdersAudience));
        Assert.Null(GeminiEngineeringWorkload.Validate(feed, [key], Workflow));
        Assert.Null(GeminiEngineeringWorkload.Validate(Token(key), [key], Workflow, GeminiEngineeringWorkload.CommercialOrdersAudience));
    }

    [Fact]
    public async Task Commercial_order_feed_switch_off_or_cookie_is_refused_without_marking_either_route()
    {
        foreach (var (enabled, cookie) in new[] { ("NO", false), ("YES", true) })
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = GeminiEngineeringWorkload.CommercialOrdersRoute;
            context.Request.Headers.Authorization = "Bearer x";
            if (cookie) context.Request.Headers.Cookie = "a=b";
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BLISS_COMMERCIAL_ORDERS_FEED_ENABLED"] = enabled,
                ["BLISS_COMMERCIAL_ORDERS_WORKFLOW_REF"] = Workflow,
                ["BLISS_GITHUB_ENGINEERING_AUTH_ENABLED"] = "YES",
                ["BLISS_GITHUB_ENGINEERING_WORKFLOW_REF"] = Workflow
            }).Build();
            var reached = false;
            await GeminiEngineeringWorkload.AuthenticateAsync(context, () => { reached = true; return Task.CompletedTask; }, config);
            Assert.False(reached);
            Assert.Equal(401, context.Response.StatusCode);
            Assert.False(GeminiEngineeringWorkload.IsCommercialOrdersVerified(context));
            Assert.False(GeminiEngineeringWorkload.IsVerified(context));
        }
    }

    [Fact]
    public void Commercial_order_feed_is_aggregate_only_and_unknown_stays_null()
    {
        var at = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        var json = System.Text.Json.JsonSerializer.Serialize(
            Bliss.Api.Controllers.CommercialOrdersReadbackController.Project(new(3, 2, 1, 0), at));
        Assert.Equal("""{"schema":"alpha.bliss-commercial-orders-readback/v1","generated_utc":"2026-12-05T00:00:00Z","environment":"live","ledger_status":"CONNECTED","orders":{"created":3,"accepted":2,"paid":1,"fulfilled":0,"refunded":null},"amounts_usd_cents":{"contracted":29800,"paid":14900,"refunded":null},"excluded_test_or_fixture_orders":null,"authority":{"payment":false,"outreach":false,"fulfillment":false}}""", json);
        var unknown = System.Text.Json.JsonSerializer.Serialize(
            Bliss.Api.Controllers.CommercialOrdersReadbackController.Project(null, at));
        Assert.Contains("\"ledger_status\":\"UNAVAILABLE\"", unknown);
        Assert.Contains("\"created\":null", unknown);
        Assert.Contains("\"contracted\":null", unknown);
    }

    [Fact]
    public void Commercial_order_feed_counts_only_provable_orders()
    {
        var C = (IReadOnlyCollection<CommercialOrdersReadbackController.OfferState> x) => CommercialOrdersReadbackController.Aggregate(x);
        // Empty authoritative ledger proves zero.
        Assert.Equal(new CommercialOrdersReadbackController.Counts(0, 0, 0, 0, 0), C([]));
        // Unaccepted or accepted-unpaid offers have no provenance: created/accepted unknown, paid/fulfilled exact.
        Assert.Equal(new CommercialOrdersReadbackController.Counts(null, null, 0, 0), C([new(false, false, false)]));
        Assert.Equal(new CommercialOrdersReadbackController.Counts(null, null, 1, 1), C([new(true, false, false), new(true, true, true)]));
        // Every offer proven by a signed live receipt: exact counts; fulfilled only for paid accepted orders.
        Assert.Equal(new CommercialOrdersReadbackController.Counts(2, 2, 2, 1, 0), C([new(true, true, true), new(true, true, false)]));
        // Operator provenance attestation: attested tests are excluded (auditable), attested live offers count.
        const string L = Bliss.Api.Operations.StarterOfferProvenance.Live, T = Bliss.Api.Operations.StarterOfferProvenance.Test;
        Assert.Equal(new CommercialOrdersReadbackController.Counts(2, 1, 1, 0, 2),
            C([new(true, true, false), new(false, false, false, L), new(true, false, false, T), new(false, false, false, T)]));
        // One unattested unpaid offer keeps created/accepted/exclusions unknown.
        Assert.Equal(new CommercialOrdersReadbackController.Counts(null, null, 1, 0, null),
            C([new(true, true, false), new(false, false, false, T), new(true, false, false)]));
        // A paid order is real money even if attested as a test.
        Assert.Equal(new CommercialOrdersReadbackController.Counts(1, 1, 1, 1, 0), C([new(true, true, true, T)]));
        // Inconsistent states (paid/fulfilled without acceptance) are never counted.
        Assert.Equal(new CommercialOrdersReadbackController.Counts(null, null, 0, 0), C([new(false, true, true)]));
        var test = System.Text.Json.JsonSerializer.Serialize(CommercialOrdersReadbackController.Project(
            new(null, null, 1, 0), DateTimeOffset.UnixEpoch, live: false));
        Assert.Contains("\"environment\":\"test\"", test);
        Assert.Contains("\"accepted\":null", test);
        Assert.Contains("\"contracted\":null", test);
        Assert.Contains("\"paid\":14900", test);
    }
}
