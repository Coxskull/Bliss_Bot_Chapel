using System.Security.Claims;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Bliss.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthenticationController(
    BlissAuthenticationOptions options,
    IAntiforgery antiforgery) : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("session")]
    public ActionResult<SessionDto> GetSession()
    {
        var authenticated = options.Enabled && User.Identity?.IsAuthenticated == true;
        var csrfToken = authenticated
            ? antiforgery.GetAndStoreTokens(HttpContext).RequestToken
            : null;

        var roles = authenticated
            ? User.Claims
                .Where(claim => claim.Type == options.RoleClaimType || claim.Type == ClaimTypes.Role)
                .Select(claim => claim.Value)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(role => role)
                .ToArray()
            : [];

        return Ok(new SessionDto(
            options.Enabled,
            !options.Enabled || authenticated,
            authenticated,
            authenticated ? ResolveDisplayName(User) : null,
            authenticated ? ResolveEmail(User) : null,
            ResolveAdvertiserId(User),
            roles,
            BlissAuthorization.CanWrite(User, options),
            BlissAuthorization.CanReview(User, options),
            csrfToken));
    }

    [AllowAnonymous]
    [EnableRateLimiting(BlissRateLimitPolicies.Authentication)]
    [HttpGet("login")]
    public IActionResult Login([FromQuery] string? returnUrl = null)
    {
        if (!options.Enabled)
        {
            return BadRequest(new { error = "OIDC authentication is not enabled." });
        }

        var safeReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl! : "/";
        // Selected only by the server and signed inside the OIDC correlation
        // state. A user can request an application, never a role or tenant.
        var properties = new AuthenticationProperties { RedirectUri = safeReturnUrl };
        properties.Items[SupabaseOidc.RegistrationLaneProperty] =
            SupabaseOidc.ResolvePublicRegistrationLane(safeReturnUrl);
        return Challenge(properties, OpenIdConnectDefaults.AuthenticationScheme);
    }

    [Authorize]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        // The Supabase OAuth server publishes no OIDC end_session_endpoint, so an OIDC sign-out throws
        // ("Cannot redirect to the end session endpoint") and returned HTTP 500 with the session cookie
        // still set: users could not sign out. End the local session (deletes the host-only session cookie),
        // then clear this ORIGIN's storage so the sign-in page's browser-held IdP session cannot silently
        // resume for the next person on a shared device. "cookies" is deliberately not used: it applies to the
        // whole registrable domain and would also clear the apex/www sites' cookies.
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Clear-Site-Data"] = "\"storage\"";
        return LocalRedirect("/");
    }

    private string? ResolveDisplayName(ClaimsPrincipal user) =>
        user.FindFirst(options.NameClaimType)?.Value
        ?? user.FindFirst("preferred_username")?.Value
        ?? ResolveEmail(user)
        ?? user.FindFirst("sub")?.Value;

    private Guid? ResolveAdvertiserId(ClaimsPrincipal user)
    {
        if (!options.Enabled)
        {
            return null;
        }

        var value = user.FindFirst(options.AdvertiserIdClaimType)?.Value;
        return Guid.TryParse(value, out var parsed) && parsed != Guid.Empty ? parsed : null;
    }

    private static string? ResolveEmail(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Email)?.Value
        ?? user.FindFirst("email")?.Value;
}

public sealed record SessionDto(
    bool AuthenticationEnabled,
    bool AccessAllowed,
    bool IsAuthenticated,
    string? DisplayName,
    string? Email,
    Guid? AdvertiserId,
    IReadOnlyList<string> Roles,
    bool CanWrite,
    bool CanReview,
    string? CsrfToken);
