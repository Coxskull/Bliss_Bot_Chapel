using System.Security.Claims;

namespace Bliss.Api.Security;

// An advertiser login must never inherit the legacy catch-all authenticated
// marketplace APIs. Applies to issued cookies even when enrollment is OFF.
public static class AdvertiserApiBoundary
{
    public static bool ShouldDeny(HttpContext context, BlissAuthenticationOptions auth)
    {
        if (!auth.Enabled || context.User.Identity?.IsAuthenticated != true
            || !context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(auth.AdvertiserRole))
            return false;

        var labeled = context.User.Claims.Any(claim =>
            (string.Equals(claim.Type, auth.RoleClaimType, StringComparison.OrdinalIgnoreCase)
             || string.Equals(claim.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
             || string.Equals(claim.Type, "role", StringComparison.OrdinalIgnoreCase)
             || string.Equals(claim.Type, "roles", StringComparison.OrdinalIgnoreCase))
            && string.Equals(claim.Value, auth.AdvertiserRole, StringComparison.Ordinal));
        if (!labeled) return false;
        // Legacy operator/test identities can also have bliss.advertiser.
        // Only an issuer-stamped self-service identity is denied the
        // broad legacy API surface. This claim survives a feature shutdown
        // in the protected cookie and keeps stale sessions restricted.
        var markers = context.User.Claims.Where(c =>
            string.Equals(c.Type, BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType,
                StringComparison.OrdinalIgnoreCase)).ToArray();
        if (markers.Length != 1
            || markers[0].Type != BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType
            || markers[0].Value != "true"
            || markers[0].Issuer != auth.Authority
            || markers[0].OriginalIssuer != auth.Authority)
            return false;

        var path = context.Request.Path.Value ?? "";
        if (HttpMethods.IsGet(context.Request.Method)
            && (path.Equals("/api/auth/session", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/auth/supabase-config", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/advertisers/me", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (auth.AdvertiserCampaignDraftsRequested
            && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsPost(context.Request.Method))
            && path.Equals("/api/advertisers/my-campaign-drafts", StringComparison.OrdinalIgnoreCase))
            return false;
        // AGM-015 T02: the advertiser's own stated budget (fails closed with 503 until its table is installed).
        if (auth.AdvertiserCampaignDraftsRequested
            && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsPost(context.Request.Method))
            && path.Equals("/api/advertisers/my-campaign-drafts/budget", StringComparison.OrdinalIgnoreCase))
            return false;
        if (auth.AdvertiserCampaignDraftsRequested && auth.AdvertiserCreativeHandoffPreviewRequested
            && HttpMethods.IsPost(context.Request.Method)
            && path.Equals("/api/advertisers/my-campaign-drafts/creative-handoff-preview", StringComparison.OrdinalIgnoreCase))
            return false;
        if (auth.AdvertiserCampaignDraftsRequested && auth.AdvertiserCreativeProviderConsentRequested
            && HttpMethods.IsPost(context.Request.Method)
            && path.Equals("/api/advertisers/my-campaign-drafts/creative-provider-consent", StringComparison.OrdinalIgnoreCase))
            return false;
        if (auth.AdvertiserCampaignDraftsRequested && auth.AdvertiserCreativeProviderConsentRequested
            && auth.AdvertiserCreativeArtworkRequested && HttpMethods.IsPost(context.Request.Method)
            && path.Equals("/api/advertisers/my-campaign-drafts/creative-artwork", StringComparison.OrdinalIgnoreCase))
            return false;
        if(auth.AdvertiserCampaignDraftsRequested && auth.StarterServiceOfferRequested && HttpMethods.IsPost(context.Request.Method)
            && path.Equals("/api/advertisers/my-campaign-drafts/starter-offer",StringComparison.OrdinalIgnoreCase))return false;
        // Issue #891 stages 4-5: the advertiser's own custom-quote offers, acceptance and checkout (exact paths; the
        // controller enforces the default-off switches, binding key, live membership and ownership).
        if (auth.AdvertiserCampaignDraftsRequested
            && AdvertiserRegistrationBoundary.CustomQuoteCustomerPath(context.Request.Method, path))
            return false;
        // One verified advertiser may access only its own privacy-case receipts
        // when the separately approved privacy feature is on. The controller
        // additionally enforces the issuer/subject/active membership binding.
        if (auth.AdvertiserPrivacyRequestsRequested
            && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsPost(context.Request.Method))
            && path.Equals("/api/advertisers/privacy-requests", StringComparison.OrdinalIgnoreCase))
            return false;
        if (HttpMethods.IsPost(context.Request.Method)
            && path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }
}
