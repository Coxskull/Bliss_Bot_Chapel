using System.Security.Claims;
using Bliss.Api.Controllers;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

// Production regression (2026-12-11, signed-in acceptance run 48710911901): the Supabase OAuth server
// publishes no OIDC end_session_endpoint, so signing out of the OpenIdConnect scheme threw
// "Cannot redirect to the end session endpoint" and every logout returned HTTP 500 with the session intact.
public sealed class LogoutWithoutEndSessionTests
{
    [Fact]
    public async Task Logout_ends_only_the_local_cookie_session_redirects_home_and_clears_site_data()
    {
        var auth = new RecordingAuthenticationService();
        var services = new ServiceCollection().AddSingleton<IAuthenticationService>(auth).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "test-subject")], "test"));
        var controller = new AuthenticationController(new BlissAuthenticationOptions(), new NoAntiforgery())
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = await controller.Logout();

        var redirect = Assert.IsType<LocalRedirectResult>(result);
        Assert.Equal("/", redirect.Url);
        Assert.Equal([CookieAuthenticationDefaults.AuthenticationScheme], auth.SignedOutSchemes);
        // Origin-scoped storage only: "cookies" would reach the whole registrable domain (apex and www).
        Assert.Equal("\"storage\"", http.Response.Headers["Clear-Site-Data"].ToString());
        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
    }

    private sealed class RecordingAuthenticationService : IAuthenticationService
    {
        public List<string?> SignedOutSchemes { get; } = [];
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) =>
            Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            SignedOutSchemes.Add(scheme);
            return Task.CompletedTask;
        }
    }

    private sealed class NoAntiforgery : IAntiforgery
    {
        public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => throw new NotSupportedException();
        public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => throw new NotSupportedException();
        public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);
        public void SetCookieTokenAndHeader(HttpContext httpContext) { }
        public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;
    }
}
