using System.Security.Claims;

namespace Bliss.Api.Security;

// AGM-015 T02 (owner 7510096755): the owner-designated independent reviewer may be an existing operator whose account must keep
// its sole operator role and carry no review-workspace claim (e.g. the Gemini MCP owner, whose consent requires exactly that).
// Instead of converting roles or adding app_metadata claims, the owner lists that subject in
// ACADEMY_INTERNAL_ASSESSMENT_REVIEWER_SUBJECTS. A listed, verified subject may use ONLY the internal assessment workspace's
// review routes (review-policy history and image, and recording an assessment). Nothing else is granted: no other workspace,
// no write, import, Brand DNA or commercial route, and no change to the account's roles or claims. Unset = nobody.
public static class InternalAssessmentReviewers
{
    public const string Setting = "ACADEMY_INTERNAL_ASSESSMENT_REVIEWER_SUBJECTS";

    public static IReadOnlySet<Guid> Subjects(IConfiguration configuration) =>
        (configuration[Setting] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => Guid.TryParseExact(x, "D", out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();

    public static bool IsDesignated(ClaimsPrincipal user, BlissAuthenticationOptions auth, IConfiguration configuration, Guid workspaceId)
    {
        if (workspaceId == Guid.Empty || Bliss.Api.Operations.FactoryArtworkCustody.InternalWorkspace(configuration) != workspaceId) return false;
        if (VerifiedPrincipal.From(auth, user) is not { } principal || !Subjects(configuration).Contains(Guid.Parse(principal.Subject))) return false;
        // Never a tenant identity: advertiser, creator or pending-registration context disqualifies.
        var tenant = new[] { BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType, BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType,
            BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType, auth.AdvertiserIdClaimType, auth.CreatorIdClaimType };
        return !user.Claims.Any(c => tenant.Contains(c.Type, StringComparer.OrdinalIgnoreCase));
    }
}
