using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.Tokens;

namespace Bliss.Api.Security;

// Reuse GitHub's existing workload identity provider, but never the offline
// Bridge 251 audience. No human role, session, or other API access is minted.
public static class GeminiEngineeringWorkload
{
    public const string Issuer = "https://token.actions.githubusercontent.com";
    public const string Audience = "alpha-aiag://bliss/gemini-engineering/v1";
    public const string Repository = "Alpha-Galaxy/alpha-shipping-yard-test";
    public const string RepositoryId = "1425746248";
    public const string OwnerId = "331360402";
    public const string Ref = "refs/heads/main";
    public const string Route = "/api/internal/gemini-second-opinion/advise";
    private static readonly object VerifiedMarker = new();
    private static readonly HttpClient KeysClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 65536 };

    public static bool IsVerified(HttpContext context) => context.Items.ContainsKey(VerifiedMarker);
    public const string ReceiptRoute = "/api/internal/gemini-second-opinion/receipt";
    public static bool IsEngineeringRequest(HttpContext context) =>
        (HttpMethods.IsPost(context.Request.Method) && string.Equals(context.Request.Path.Value, Route, StringComparison.Ordinal))
        || (HttpMethods.IsGet(context.Request.Method) && string.Equals(context.Request.Path.Value, ReceiptRoute, StringComparison.Ordinal));
    public static bool IsApprovedWorkflow(string? workflow) =>
        workflow is not null && Regex.IsMatch(workflow,
            @"\AAlpha-Galaxy/alpha-shipping-yard-test/\.github/workflows/[A-Za-z0-9_-]+\.ya?ml@refs/heads/main\z")
        && workflow != Repository + "/.github/workflows/alpha-bridge-251.yml@" + Ref;

    // Only the pinned GitHub issuer's actual public keys are used in production.
    // The key argument permits cryptographic fixture tests, not a request override.
    public static ClaimsPrincipal? Validate(string token, IEnumerable<SecurityKey> keys, string? workflow, string audience = Audience)
    {
        if (!IsApprovedWorkflow(workflow) || string.IsNullOrWhiteSpace(token) || token.Length > 20000)
            return null;
        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false, MaximumTokenSizeInBytes = 20000 };
            var principal = handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidIssuer = Issuer, ValidAudience = audience, ValidateIssuer = true, ValidateAudience = true,
                ValidateIssuerSigningKey = true, IssuerSigningKeys = keys, RequireSignedTokens = true,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ValidateLifetime = true, RequireExpirationTime = true, ClockSkew = TimeSpan.FromSeconds(30)
            }, out var validated);
            if (validated is not JwtSecurityToken jwt || jwt.Header.Alg != SecurityAlgorithms.RsaSha256)
                return null;
            string? Claim(string name)
            {
                var values = principal.FindAll(name).ToArray();
                return values.Length == 1 ? values[0].Value : null;
            }
            bool Numeric(string name, out long value) =>
                long.TryParse(Claim(name), NumberStyles.None, CultureInfo.InvariantCulture, out value);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var sub = Claim("sub");
            var expectedSub = "repo:" + Repository + ":ref:" + Ref;
            var immutableSub = "repo:Alpha-Galaxy@" + OwnerId + "/alpha-shipping-yard-test@" + RepositoryId + ":ref:" + Ref;
            // AGM-015 T10: only the two exact report-only feed identities may use scheduled runs.
            // Engineering and all other audiences retain the original manual-only gate.
            var eventName = Claim("event_name");
            var scheduledFeed = eventName == "schedule"
                && Claim("repository_visibility") == "private"
                && Claim("run_attempt") == "1"
                && ((audience == OperationsInspectionAudience
                        && workflow == Repository + "/.github/workflows/factory-inspection.yml@" + Ref)
                    || (audience == CommercialOrdersAudience
                        && workflow == Repository + "/.github/workflows/commercial-orders-readback.yml@" + Ref));
            if (Claim("aud") != audience || Claim("repository") != Repository
                || Claim("repository_id") != RepositoryId || Claim("repository_owner_id") != OwnerId
                || Claim("ref") != Ref || Claim("ref_type") != "branch"
                || Claim("workflow_ref") != workflow || (eventName != "workflow_dispatch" && !scheduledFeed)
                || (sub != expectedSub && sub != immutableSub)
                || Claim("actor_id") is not ("119336582" or "284761460")
                || !Numeric("iat", out var issued) || !Numeric("nbf", out var notBefore)
                || !Numeric("exp", out var expires) || issued > now + 30 || notBefore > now + 30
                || issued < now - 600 || expires <= now || expires <= issued || expires - issued > 600
                || !Regex.IsMatch(Claim("sha") ?? "", @"\A[0-9a-f]{40}\z")
                || !Regex.IsMatch(Claim("run_id") ?? "", @"\A[1-9][0-9]*\z")
                || !Regex.IsMatch(Claim("run_attempt") ?? "", @"\A[1-9][0-9]*\z")
                || !Regex.IsMatch(Claim("jti") ?? "", @"\A[A-Za-z0-9_-]{8,150}\z"))
                return null;
            // Only a stable scoped actor is passed onward. The signed claims do
            // not become application roles. Exact permit/digest and durable
            // reservation idempotency remain enforced in the advisory controller.
            return new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", "github-engineering:" + RepositoryId)], "GeminiEngineeringWorkload"));
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException or FormatException)
        { return null; }
    }

    // Commercial order feed: same GitHub workload provider and repository pins, its
    // own audience, switch, workflow pin and marker. It cannot reach engineering routes.
    public const string CommercialOrdersAudience = "alpha-aiag://bliss/commercial-orders-readback/v1";
    public const string CommercialOrdersRoute = "/api/internal/commercial-orders/readback";
    private static readonly object CommercialOrdersMarker = new();
    public static bool IsCommercialOrdersVerified(HttpContext context) => context.Items.ContainsKey(CommercialOrdersMarker);
    public static bool IsCommercialOrdersRequest(HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method) && string.Equals(context.Request.Path.Value, CommercialOrdersRoute, StringComparison.Ordinal);

    // AGM-019-T12 operations inspection feed for the Factory Inspection Captain: same provider and
    // repository pins, its own audience, switch, workflow pin and marker; read-only aggregate.
    public const string OperationsInspectionAudience = "alpha-aiag://bliss/operations-inspection/v1";
    public const string OperationsInspectionRoute = "/api/internal/operations/inspection";
    private static readonly object OperationsInspectionMarker = new();
    public static bool IsOperationsInspectionVerified(HttpContext context) => context.Items.ContainsKey(OperationsInspectionMarker);
    public static bool IsOperationsInspectionRequest(HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method) && string.Equals(context.Request.Path.Value, OperationsInspectionRoute, StringComparison.Ordinal);

    public static Task AuthenticateAsync(HttpContext context, Func<Task> next, IConfiguration config) =>
        IsOperationsInspectionRequest(context)
            ? AuthenticateCoreAsync(context, next, config["BLISS_OPERATIONS_INSPECTION_FEED_ENABLED"],
                config["BLISS_OPERATIONS_INSPECTION_WORKFLOW_REF"], OperationsInspectionAudience, OperationsInspectionMarker)
            : IsCommercialOrdersRequest(context)
            ? AuthenticateCoreAsync(context, next, config["BLISS_COMMERCIAL_ORDERS_FEED_ENABLED"],
                config["BLISS_COMMERCIAL_ORDERS_WORKFLOW_REF"], CommercialOrdersAudience, CommercialOrdersMarker)
            : IsEngineeringRequest(context)
                ? AuthenticateCoreAsync(context, next, config["BLISS_GITHUB_ENGINEERING_AUTH_ENABLED"],
                    config["BLISS_GITHUB_ENGINEERING_WORKFLOW_REF"], Audience, VerifiedMarker)
                : next();

    private static async Task AuthenticateCoreAsync(HttpContext context, Func<Task> next, string? enabled, string? workflow,
        string audience, object marker)
    {
        if (!context.Request.Headers.ContainsKey("Authorization"))
        { await next(); return; }
        context.Response.Headers.CacheControl = "private, no-store";
        var header = context.Request.Headers.Authorization;
        if (enabled != "YES"
            || !IsApprovedWorkflow(workflow) || context.Request.Headers.ContainsKey("Cookie")
            || header.Count != 1 || header[0] is not string value
            || !value.StartsWith("Bearer ", StringComparison.Ordinal) || value.Length > 20007)
        { context.Response.StatusCode = 401; return; }
        ClaimsPrincipal? principal = null;
        try
        {
            var json = await KeysClient.GetStringAsync(Issuer + "/.well-known/jwks", context.RequestAborted);
            var keySet = new JsonWebKeySet(json);
            if (keySet.Keys.Count is > 0 and <= 40)
                principal = Validate(value[7..], keySet.GetSigningKeys(), workflow, audience);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or ArgumentException or SecurityTokenException or System.Text.Json.JsonException)
        { /* No token, keys or provider response in logs. */ }
        if (principal is null) { context.Response.StatusCode = 401; return; }
        context.User = principal;
        context.Items[marker] = true;
        await next();
    }
}
