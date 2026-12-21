using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Antiforgery;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Bliss.Api.Controllers;

// AGM-MCIOI-013-15: native MCP endpoint for the owner's Gemini app.
// Disabled unless Runtime:GeminiMcp:Enabled and a valid https PublicOrigin are
// configured and OIDC authentication is enabled. Outside /api: these routes use
// OAuth bearer tokens and PKCE, not browser cookies, except the owner approval
// page which requires the existing issuer-bound approved staff OIDC session.
[ApiController]
[AllowAnonymous]
public sealed class GeminiMcpController(IConfiguration configuration, IDataProtectionProvider protection,
    BlissAuthenticationOptions authentication, IServiceProvider services) : ControllerBase
{
    public const string EnabledKey = "Runtime:GeminiMcp:Enabled";
    public const string DevinCliEnabledKey = "Runtime:GeminiMcp:DevinCliEnabled";
    private const int MaxBodyBytes = 64 * 1024;

    public static bool IsEnabled(IConfiguration configuration, BlissAuthenticationOptions authentication) =>
        authentication.Enabled && authentication.SupabaseEnabled && authentication.StaffCreativeReadinessRequested &&
        configuration.GetValue<bool>(EnabledKey) &&
        Guid.TryParse(configuration["Runtime:GeminiMcp:OwnerSubject"], out var owner) && owner != Guid.Empty &&
        authentication.ApprovedTestSubjects.Contains(configuration["Runtime:GeminiMcp:OwnerSubject"]!, StringComparer.Ordinal) &&
        !authentication.ApprovedAdvertiserSubjects.Contains(configuration["Runtime:GeminiMcp:OwnerSubject"]!, StringComparer.Ordinal) &&
        !authentication.ApprovedCreatorSubjects.Contains(configuration["Runtime:GeminiMcp:OwnerSubject"]!, StringComparer.Ordinal) &&
        GeminiMcpAuthority.ValidOrigin(configuration["Runtime:GeminiMcp:PublicOrigin"]) is not null;

    private GeminiMcpAuthority? Authority()
    {
        if (!IsEnabled(configuration, authentication)) return null;
        var version = configuration["Runtime:GeminiMcp:TokenVersion"];
        return new GeminiMcpAuthority(protection, GeminiMcpAuthority.ValidOrigin(configuration["Runtime:GeminiMcp:PublicOrigin"])!,
            string.IsNullOrWhiteSpace(version) ? "1" : version, configuration["Runtime:GeminiMcp:OwnerSubject"]!, ExecutionAvailable(configuration),
            configuration["Runtime:GeminiMcp:DevinRedirectUri"], configuration.GetValue<bool>(DevinCliEnabledKey));
    }

    // The execution scope is offered only when explicitly enabled AND the Factory relay transport is configured.
    // Default: read-only, exactly as before; enabling never upgrades an already issued read-only token.
    public const string ExecutionEnabledKey = "Runtime:GeminiMcp:ExecutionEnabled";
    public static bool ExecutionAvailable(IConfiguration configuration) =>
        configuration.GetValue<bool>(ExecutionEnabledKey) && FactoryRepositoryWriter.Configured(configuration);

    // MCP grants inspection only. Registration-review membership is unrelated
    // and must not be granted merely to enable owner inspection.
    public static bool IsApprovedOwner(ClaimsPrincipal user, IConfiguration config, BlissAuthenticationOptions auth) =>
        OwnerAuthorizationOutcome(user, config, auth) == "APPROVED";

    // Bounded diagnostic values only. Never log the owner subject, claims, email, cookie or credential.
    public static string OwnerAuthorizationOutcome(ClaimsPrincipal user, IConfiguration config, BlissAuthenticationOptions auth)
    {
        if (!IsEnabled(config, auth)) return "CONNECTOR_NOT_ENABLED";
        if (user.Identity?.IsAuthenticated != true) return "SESSION_NOT_AUTHENTICATED";
        if (string.IsNullOrWhiteSpace(auth.Authority) || string.IsNullOrWhiteSpace(auth.RoleClaimType))
            return "AUTH_CONFIGURATION_INVALID";
        var subject = user.Claims.Where(c => string.Equals(c.Type, "sub", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (subject.Length != 1 || subject[0].Type != "sub") return "SUBJECT_CLAIM_INVALID";
        if (!string.Equals(subject[0].Value, config["Runtime:GeminiMcp:OwnerSubject"], StringComparison.Ordinal))
            return "OWNER_SUBJECT_MISMATCH";
        var forbidden = new[] { BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType,
            BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType,
            BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType,
            auth.AdvertiserIdClaimType, auth.CreatorIdClaimType, auth.ReviewerWorkspaceClaimType };
        if (user.Claims.Any(c => forbidden.Contains(c.Type, StringComparer.OrdinalIgnoreCase))) return "INCOMPATIBLE_ACCOUNT_CONTEXT";
        var emailVerified = user.FindAll("email_verified").ToArray();
        if (emailVerified.Length != 1 || !string.Equals(emailVerified[0].Value, "true", StringComparison.OrdinalIgnoreCase))
            return "EMAIL_NOT_VERIFIED";
        var roles = user.Claims.Where(c => string.Equals(c.Type, auth.RoleClaimType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "role", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "roles", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (roles.Length != 1 || roles[0].Type != auth.RoleClaimType ||
            roles[0].Issuer != auth.Authority || roles[0].OriginalIssuer != auth.Authority ||
            (roles[0].Value != auth.OperatorRole && roles[0].Value != auth.AdminRole))
            return "OWNER_ROLE_INVALID";
        return "APPROVED";
    }

    private bool IsOwner()
    {
        var outcome = OwnerAuthorizationOutcome(User, configuration, authentication);
        if (outcome == "APPROVED") return true;
        services.GetRequiredService<ILogger<GeminiMcpController>>().LogInformation(
            "Gemini owner authorization refused: {Outcome}", outcome);
        return false;
    }

    public const string FormActionItem = "Bliss.GeminiMcp.FormAction";

    // CSP form-action sources for the current response: 'self', plus the exact validated
    // Gemini OAuth relay origin when the owner consent page set it.
    public static string FormActionSources(HttpContext context) =>
        context.Items.TryGetValue(FormActionItem, out var value) && value is string origin &&
        GeminiMcpAuthority.ValidRedirect(origin + "/") && new Uri(origin).GetLeftPart(UriPartial.Authority) == origin
            ? "'self' " + origin : "'self'";

    private static IActionResult OAuthError(string error, int status = 400) =>
        new ObjectResult(new { error }) { StatusCode = status };

    // One HTTP attribute per action (the API surface test reflects single attributes).
    [HttpGet(".well-known/oauth-protected-resource/mcp")]
    public IActionResult McpProtectedResource() => ProtectedResource();

    [HttpGet(".well-known/oauth-protected-resource")]
    public IActionResult ProtectedResource()
    {
        var a = Authority();
        if (a is null) return NotFound();
        return Ok(new Dictionary<string, object>
        {
            ["resource"] = a.Resource,
            ["authorization_servers"] = new[] { a.Origin },
            ["scopes_supported"] = a.SupportedScopes.ToArray(),
            ["bearer_methods_supported"] = new[] { "header" },
            ["resource_name"] = a.SupportedScopes.Contains(GeminiMcpAuthority.ExecutionScope)
                ? "ALPHA engineering inspection and bounded repository execution" : "ALPHA engineering inspection (read-only)"
        });
    }

    [HttpGet(".well-known/oauth-authorization-server")]
    public IActionResult AuthorizationServer()
    {
        var a = Authority();
        if (a is null) return NotFound();
        var metadata = new Dictionary<string, object>
        {
            ["issuer"] = a.Origin,
            ["authorization_endpoint"] = a.Origin + "/oauth/authorize",
            ["token_endpoint"] = a.Origin + "/oauth/token",
            ["registration_endpoint"] = a.Origin + "/oauth/register",
            ["scopes_supported"] = a.SupportedScopes.ToArray(),
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none" }
        };
        if (a.DevinEnabled)
        {
            // Devin requires both flags for discovery. Approve returns the same issuer as iss.
            metadata["client_id_metadata_document_supported"] = true;
            metadata["authorization_response_iss_parameter_supported"] = true;
        }
        return Ok(metadata);
    }

    [HttpPost("oauth/register")]
    [EnableRateLimiting(BlissRateLimitPolicies.Authentication)]
    [RequestSizeLimit(8 * 1024)]
    public IActionResult Register([FromBody] JsonElement body)
    {
        Response.Headers.CacheControl = "no-store";
        var a = Authority();
        if (a is null) return NotFound();
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("redirect_uris", out var uris) ||
            uris.ValueKind != JsonValueKind.Array || uris.EnumerateArray().Any(u => u.ValueKind != JsonValueKind.String))
            return OAuthError("invalid_redirect_uri");
        if (body.TryGetProperty("token_endpoint_auth_method", out var method) && method.GetString() != "none")
            return OAuthError("invalid_client_metadata");
        var redirects = uris.EnumerateArray().Select(u => u.GetString()!).ToList();
        var clientId = a.Register(redirects);
        if (clientId is null) return OAuthError("invalid_redirect_uri");
        var native = a.IsDevinCliClient(clientId);
        // RFC 7591: requested DCR metadata is advisory and may be replaced.
        // Native CLI registration never grants access. Even when a client sends its
        // own default metadata, register it with exactly the inspection scope.
        // Authorization, consent, token issuance and refresh enforce the grant separately.
        if (native && body.TryGetProperty("scope", out var requestedScope) &&
            requestedScope.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            return OAuthError("invalid_scope");
        return StatusCode(201, new Dictionary<string, object>
        {
            ["client_id"] = clientId,
            ["client_id_issued_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["redirect_uris"] = redirects,
            ["token_endpoint_auth_method"] = "none",
            ["grant_types"] = new[] { "authorization_code", "refresh_token" },
            ["response_types"] = new[] { "code" },
            // Registration advertises available client scopes, not an access grant.
            // Authorize still defaults to inspection and requires explicit owner consent for execution.
            ["scope"] = native ? GeminiMcpAuthority.Scope : string.Join(" ", a.SupportedScopes)
        });
    }

    [HttpGet("oauth/authorize")]
    [EnableRateLimiting(BlissRateLimitPolicies.Authentication)]
    public IActionResult Authorize([FromQuery(Name = "response_type")] string? responseType,
        [FromQuery(Name = "client_id")] string? clientId, [FromQuery(Name = "redirect_uri")] string? redirectUri,
        [FromQuery(Name = "code_challenge")] string? codeChallenge, [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod,
        [FromQuery] string? state, [FromQuery] string? scope, [FromQuery] string? resource)
    {
        Response.Headers.CacheControl = "no-store";
        var a = Authority();
        if (a is null) return NotFound();
        // Never redirect an unvalidated request anywhere: show an error instead.
        var request = a.Validate(responseType, clientId, redirectUri, codeChallenge, codeChallengeMethod, state, scope, resource);
        if (request is null) return BadRequest(new { error = "invalid_request" });
        if (User.Identity?.IsAuthenticated != true)
        {
            // The Supabase consent page requires /signin-oidc on its own origin.
            // Start the challenge there so correlation cookies and the callback
            // agree. Keep the MCP issuer, resource and validated client unchanged.
            // Never use inbound host, forwarded headers or a caller-supplied return URL.
            if ((request.ClientId == GeminiMcpAuthority.DevinClient || a.IsDevinCliClient(request.ClientId)) &&
                a.Origin == "https://bliss-bot-production-5eb8.up.railway.app")
                return Redirect("https://app.alphacreativecontent.com/api/auth/login?returnUrl=" +
                    Uri.EscapeDataString("/oauth/authorize" + Request.QueryString.Value));
            return Redirect("/api/auth/login?returnUrl=" + Uri.EscapeDataString(Request.Path + Request.QueryString));
        }
        var app = ClientDisplayName(a, request.ClientId);
        if (!IsOwner()) return new ContentResult
        {
            StatusCode = StatusCodes.Status403Forbidden,
            ContentType = "text/html; charset=utf-8",
            Content = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>" + app + " access not approved</title></head>"
                + "<body style=\"font-family:system-ui;max-width:32rem;margin:2rem auto;padding:0 1rem\"><h1>This session cannot approve " + app + " access</h1>"
                + "<p>Use the existing approved ALPHA owner account. If you are signed in to a different ALPHA account, sign out of that account first and return to " + app + " to retry. No new account is needed.</p>"
                + "<p>If this is already the approved owner account, report this page to ALPHA engineering. Nothing was shared with " + app + ".</p></body></html>"
        };
        var ticket = a.Ticket(request, User.FindFirstValue("sub")!);
        var host = new Uri(request.RedirectUri).Host;
        // Browsers apply CSP form-action to the redirect that follows the consent POST:
        // allow exactly this validated Gemini relay origin on this page only.
        if (app == "Gemini") HttpContext.Items[FormActionItem] = "https://" + host;
        var csrf = services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(HttpContext);
        // The page states exactly the scope this ticket grants.
        var inspect = request.GrantedScope is GeminiMcpAuthority.Scope or GeminiMcpAuthority.CombinedScope;
        var execute = request.GrantedScope is GeminiMcpAuthority.ExecutionScope or GeminiMcpAuthority.CombinedScope;
        var kind = execute ? "engineering" : "read-only";
        var html = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<title>Approve " + app + " " + kind + " access</title></head><body style=\"font-family:system-ui;max-width:32rem;margin:2rem auto;padding:0 1rem\">"
            + "<h1>Approve " + app + " access</h1><p>" + app + " (via <strong>" + HtmlEncoder.Default.Encode(host) + "</strong>) is requesting:</p><ul>"
            + (inspect ? "<li><strong>Read-only inspection</strong> of ALPHA engineering: GitHub pull requests, Supabase, Railway, Vercel, Stripe merchant connectivity, Factory receipts and Mission Control status.</li>" : "")
            + (execute ? "<li><strong>Bounded repository changes</strong> in the two ALPHA repositories: read files, create gemini/* branches, commit text files with exact version checks, and open pull requests for human review. It cannot merge, push to main or a target branch, change CI workflows or secret files, deploy, run SQL or shell commands.</li>" : "")
            + "</ul><p>It cannot make payments, contact customers or read secrets. Access tokens last one hour. " + app + " can refresh them automatically for up to 30 days without signing in again. Reconnect if the refresh grant expires or access is revoked." + (app == "Gemini" ? " In a new Gemini conversation, select the Alpha Engineering connected app using @ if needed." : "") + " Changing the owner or token version revokes access.</p>"
            + "<p>Only approve if you started this from your own " + app + " app just now.</p>"
            + "<form method=\"post\" action=\"/oauth/authorize/approve\"><input type=\"hidden\" name=\"ticket\" value=\"" + HtmlEncoder.Default.Encode(ticket) + "\">"
            + "<input type=\"hidden\" name=\"" + HtmlEncoder.Default.Encode(csrf.FormFieldName) + "\" value=\"" + HtmlEncoder.Default.Encode(csrf.RequestToken!) + "\">"
            + "<button type=\"submit\">Approve " + kind + " access</button></form>"
            + "</body></html>";
        return Content(html, "text/html; charset=utf-8");
    }

    [HttpPost("oauth/authorize/approve")]
    [Consumes("application/x-www-form-urlencoded")]
    [RequestSizeLimit(16 * 1024)]
    [EnableRateLimiting(BlissRateLimitPolicies.Authentication)]
    public async Task<IActionResult> Approve([FromForm] string? ticket)
    {
        Response.Headers.CacheControl = "no-store";
        var a = Authority();
        if (a is null) return NotFound();
        // Explicit CSRF validation with the configured IAntiforgery (same cookie/field the consent page issued).
        // [ValidateAntiForgeryToken] needs MVC view-feature filters that AddControllers() does not register,
        // which made every consent POST a 500. Fail closed: any missing or invalid token is rejected before
        // the owner check, ticket read or code issuance.
        if (!await services.GetRequiredService<IAntiforgery>().IsRequestValidAsync(HttpContext))
            return BadRequest(new { error = "invalid_request" });
        if (!IsOwner()) return StatusCode(403, new { error = "access_denied" });
        var read = a.ReadTicket(ticket, User.FindFirstValue("sub")!);
        if (read is null) return BadRequest(new { error = "invalid_request" });
        var (request, subject) = read.Value;
        var code = a.IssueCode(request, subject);
        var target = request.RedirectUri + (request.RedirectUri.Contains('?') ? "&" : "?") + "code=" + Uri.EscapeDataString(code)
            + (request.State is null ? "" : "&state=" + Uri.EscapeDataString(request.State)) + "&iss=" + Uri.EscapeDataString(a.Origin);
        return Continue(target, ClientDisplayName(a, request.ClientId));
    }

    // Dynamic registration is a public client, not cryptographic proof of the
    // executable's identity. Label it as CLI-compatible, not a verified Devin app.
    private static string ClientDisplayName(GeminiMcpAuthority authority, string clientId) =>
        clientId == GeminiMcpAuthority.DevinClient ? "Devin"
        : authority.IsDevinCliClient(clientId) ? "Devin CLI-compatible local client" : "Gemini";

    // Hand the code back to Gemini with a fresh top-level navigation (meta refresh plus a visible link)
    // rather than an HTTP redirect from the consent POST. Browsers enforce the consent page's CSP form-action
    // on every redirect hop that follows a form submission; the Google relay then redirects on to other Google
    // origins, which form-action ('self' + relay) blocks, stranding the owner on the consent page (hosted
    // 15:05-15:06Z: repeated approve 302s, no token exchange). A meta refresh is not a form submission.
    // The page is no-store and no-referrer; the code is single-use, PKCE-bound and short-lived.
    private ContentResult Continue(string target, string app)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var href = HtmlEncoder.Default.Encode(target);
        var html = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"referrer\" content=\"no-referrer\">"
            + "<meta http-equiv=\"refresh\" content=\"0;url=" + href + "\">"
            + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Returning to " + app + "</title></head>"
            + "<body style=\"font-family:system-ui;max-width:32rem;margin:2rem auto;padding:0 1rem\">"
            + "<h1>Access approved</h1><p>Returning to " + app + "&hellip;</p>"
            + "<p><a href=\"" + href + "\" rel=\"noreferrer\">Continue to " + app + "</a> if nothing happens.</p></body></html>";
        return new ContentResult { StatusCode = StatusCodes.Status200OK, ContentType = "text/html; charset=utf-8", Content = html };
    }

    [HttpPost("oauth/token")]
    [EnableRateLimiting(BlissRateLimitPolicies.Authentication)]
    [RequestSizeLimit(16 * 1024)]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> Token([FromForm(Name = "grant_type")] string? grantType, [FromForm] string? code,
        [FromForm(Name = "redirect_uri")] string? redirectUri, [FromForm(Name = "client_id")] string? clientId,
        [FromForm(Name = "code_verifier")] string? codeVerifier,
        [FromForm] string? resource, [FromForm(Name = "refresh_token")] string? refreshToken, [FromForm] string? scope, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        var a = Authority();
        if (a is null) return NotFound();
        if (resource is not null && resource != a.Resource) return OAuthError("invalid_target");
        if (a.IsDevinCliClient(clientId) && scope is not null && scope != GeminiMcpAuthority.Scope)
            return OAuthError("invalid_scope");
        GeminiMcpAuthority.Tokens? tokens;
        if (grantType == "refresh_token") tokens = a.Refresh(refreshToken, clientId, scope);
        else if (grantType == "authorization_code")
        {
            var db = services.GetRequiredService<BlissDbContext>();
            tokens = await a.RedeemAsync(code, clientId, redirectUri, codeVerifier,
                async (digest, token) => await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""INSERT INTO "GeminiMcpConsumedCodes" ("Digest", "ConsumedAt") VALUES ({digest}, now()) ON CONFLICT ("Digest") DO NOTHING""",
                    token) == 1, ct);
        }
        else return OAuthError("unsupported_grant_type");
        if (tokens is null) return OAuthError("invalid_grant");
        var response = new Dictionary<string, object>
        {
            ["access_token"] = tokens.AccessToken,
            ["token_type"] = "Bearer",
            ["expires_in"] = tokens.ExpiresIn,
            ["scope"] = tokens.GrantedScope
        };
        if (tokens.RefreshToken is not null) response["refresh_token"] = tokens.RefreshToken;
        services.GetRequiredService<ILogger<GeminiMcpController>>().LogInformation(
            "Gemini OAuth grant succeeded: {GrantType}, refresh issued={RefreshIssued}",
            grantType == "refresh_token" ? "refresh_token" : "authorization_code", tokens.RefreshToken is not null);
        return Ok(response);
    }

    [HttpPost("mcp")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Mcp(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var a = Authority();
        if (a is null) return NotFound();
        // DNS-rebinding defence: a browser Origin, when present, must be our own.
        if (Request.Headers.Origin.Count > 0 && Request.Headers.Origin.ToString() != a.Origin) return StatusCode(403);
        var grant = a.AuthenticateGrant(Request.Headers.Authorization.ToString());
        if (grant is null)
        {
            Response.Headers.WWWAuthenticate = "Bearer resource_metadata=\"" + a.ResourceMetadataUrl + "\", scope=\"" + string.Join(' ', a.SupportedScopes) + "\"";
            return Unauthorized();
        }
        JsonNode? message;
        try { message = await JsonNode.ParseAsync(Request.Body, cancellationToken: ct); }
        catch (JsonException) { return BadRequest(new { jsonrpc = "2.0", id = (object?)null, error = new { code = -32700, message = "Parse error" } }); }
        var config = services.GetRequiredService<IConfiguration>();
        var tools = GeminiInspectionTools.WithExistingReaders(config, services.GetRequiredService<StarterLivePaymentReadback>(),
            token => CommercialOrdersReadbackController.ReadAsync(services.GetRequiredService<Bliss.Infrastructure.Persistence.BlissDbContext>(),
                services.GetRequiredService<IHostEnvironment>(), token));
        // Each operation is enforced by the token's own grant: inspection needs CanInspect, execution needs
        // CanExecute plus the configured relay transport (execution-only grants never reach inspection tools).
        var execution = grant.CanExecute && ExecutionAvailable(config)
            ? new GeminiExecutionTools(new FactoryRepositoryWriter(config, grant.Subject), grant.Subject) : null;
        var response = await GeminiMcpServer.HandleAsync(message, tools, ct, execution, grant.CanInspect);
        var audit = ExecutionEvidence(message, response);
        services.GetRequiredService<ILogger<GeminiMcpController>>().LogInformation(
            "Gemini authenticated MCP: method={Method} tool={Tool} outcome={Outcome} evidence_sha256={EvidenceSha256}",
            audit.Method, audit.Tool, audit.Outcome, audit.EvidenceSha256);
        if (response is null) return StatusCode(202);
        return Content(response.ToJsonString(), "application/json");
    }

    // Only fixed protocol names, registry-allowlisted tool names, bounded outcomes and validated digests.
    // Never log arguments, response data, OAuth artifacts, owner identity or client-provided request IDs.
    public static (string Method, string Tool, string Outcome, string EvidenceSha256) ExecutionEvidence(JsonNode? message, JsonObject? response)
    {
        static string? ReadString(JsonNode? node, string key) => node is JsonObject obj &&
            obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var method = ReadString(message, "method") switch
        {
            "initialize" => "initialize", "ping" => "ping", "tools/list" => "tools/list",
            "tools/call" => "tools/call", "notifications/initialized" => "notifications/initialized", _ => "OTHER"
        };
        var request = message as JsonObject;
        var name = ReadString(request?["params"], "name");
        var tool = method == "tools/call" && name is not null &&
            (GeminiInspectionTools.Names.Contains(name) || GeminiExecutionTools.Names.Contains(name)) ? name : "NONE";
        var result = response?["result"] as JsonObject;
        var structured = result?["structuredContent"] as JsonObject;
        var observation = structured?["untrusted_observation"] as JsonObject;
        var status = ReadString(observation ?? structured, "status");
        var digest = ReadString(observation, "evidence_sha256") ?? ReadString(structured, "receipt_sha256");
        var outcome = response is null ? "NOTIFICATION" : response.ContainsKey("error") ? "RPC_ERROR" : method != "tools/call" ? "RESULT" : status switch
        {
            "OK" => "OK", "UNAVAILABLE" => "UNAVAILABLE", "FORBIDDEN" => "FORBIDDEN", "ERROR" => "ERROR", _ => "OTHER"
        };
        return (method, tool, outcome, digest is { Length: 64 } && digest.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f') ? digest : "NONE");
    }

    [HttpGet("mcp")]
    public IActionResult McpStreamNotOffered() => Authority() is null ? NotFound() : StatusCode(405);

    [HttpDelete("mcp")]
    public IActionResult McpSessionNotOffered() => McpStreamNotOffered();
}
