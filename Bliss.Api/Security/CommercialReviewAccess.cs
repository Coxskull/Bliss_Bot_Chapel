using System.Security.Claims;

namespace Bliss.Api.Security;

/// <summary>
/// AGM-015 T02: least-privilege staff access to commercial REVIEW and PREVIEW only, on the existing authenticated staff
/// identity (issuer-assigned bliss.operator / bliss.reviewer / bliss.admin roles, as the economics research routes use),
/// behind its own switch <see cref="FlagKey"/> (default off).
///
/// It opens exactly: the customer budget link review (read: operator, reviewer or admin), the budget link and unlink
/// decisions (write: operator or admin), and the Commercial Desk preview (read). It never opens quote issuance, offers,
/// payments, creative preparation or any other staff function, and it does not change the approved-subject lists those
/// functions keep using. Any customer or creator identity (advertiser/creator tenant claims or self-service markers) is
/// refused even if it also carries a staff role.
///
/// Bounded release: the lane also requires the signed-in subject to be listed in <see cref="SubjectsKey"/>, its own
/// allowlist (fail closed: with the switch on but no listed subject, nothing opens). It never reads or extends any
/// other approved-subject list.
/// </summary>
public static class CommercialReviewAccess
{
    public const string FlagKey = "Runtime:CommercialReview:StaffAccessEnabled";
    public const string SubjectsKey = "Runtime:CommercialReview:ApprovedSubjects";

    public static IReadOnlyList<string> Subjects(IConfiguration config) =>
        (config.GetSection(SubjectsKey).Get<string[]>() ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s) && s == s.Trim() && s.Length <= 255).Distinct(StringComparer.Ordinal).ToArray();

    public static bool Enabled(IConfiguration config, BlissAuthenticationOptions auth) =>
        auth.Enabled && auth.SupabaseEnabled && config.GetValue<bool>(FlagKey) && Subjects(config).Count > 0;

    public static bool CanRead(ClaimsPrincipal user, BlissAuthenticationOptions auth, IReadOnlyCollection<string> subjects) =>
        StaffIdentity(user, auth, subjects) && (user.IsInRole(auth.OperatorRole) || user.IsInRole(auth.ReviewerRole) || user.IsInRole(auth.AdminRole));

    public static bool CanDecide(ClaimsPrincipal user, BlissAuthenticationOptions auth, IReadOnlyCollection<string> subjects) =>
        StaffIdentity(user, auth, subjects) && (user.IsInRole(auth.OperatorRole) || user.IsInRole(auth.AdminRole));

    public static bool CanRead(ClaimsPrincipal user, BlissAuthenticationOptions auth, IConfiguration config) =>
        Enabled(config, auth) && CanRead(user, auth, Subjects(config));

    public static bool CanDecide(ClaimsPrincipal user, BlissAuthenticationOptions auth, IConfiguration config) =>
        Enabled(config, auth) && CanDecide(user, auth, Subjects(config));

    // One signed-in, explicitly listed subject with no customer or creator scope of any kind.
    private static bool StaffIdentity(ClaimsPrincipal user, BlissAuthenticationOptions auth, IReadOnlyCollection<string> subjects)
    {
        if (!auth.Enabled || user.Identity?.IsAuthenticated != true) return false;
        var tenantOrMarker = new[]
        {
            BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType,
            BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType,
            BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType,
            auth.AdvertiserIdClaimType, auth.CreatorIdClaimType, auth.ReviewerWorkspaceClaimType
        }.Where(t => !string.IsNullOrWhiteSpace(t)).ToArray();
        if (user.Claims.Any(c => tenantOrMarker.Contains(c.Type, StringComparer.OrdinalIgnoreCase))) return false;
        if (!string.IsNullOrWhiteSpace(auth.AdvertiserRole) && user.IsInRole(auth.AdvertiserRole)) return false;
        if (!string.IsNullOrWhiteSpace(auth.CreatorRole) && user.IsInRole(auth.CreatorRole)) return false;
        var sub = user.Claims.Where(c => string.Equals(c.Type, "sub", StringComparison.OrdinalIgnoreCase)).ToArray();
        return sub.Length == 1 && !string.IsNullOrWhiteSpace(sub[0].Value) && subjects.Contains(sub[0].Value, StringComparer.Ordinal);
    }
}
