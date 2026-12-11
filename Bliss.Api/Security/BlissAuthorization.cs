using System.Security.Claims;

namespace Bliss.Api.Security;

public static class BlissAuthorization
{
    public const string WritePolicy = "BlissWrite";
    public const string ReviewPolicy = "BlissReview";
    // Mission Control read feeds: any staff role (operator, reviewer or admin); never customers or visitors.
    public const string StaffReadPolicy = "BlissStaffRead";

    // An issuer-stamped pending-applicant cookie may outlive the enrollment
    // feature flag. Recognize it independently of that flag so closing signup
    // never restores access to legacy generic authenticated marketplace APIs.
    public static bool IsPendingAdvertiserIdentity(ClaimsPrincipal user, BlissAuthenticationOptions options)
    {
        if (user.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(options.Authority))
            return false;
        var markers = user.Claims.Where(c => string.Equals(c.Type,
            BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        var subjects = user.Claims.Where(c => string.Equals(c.Type, "sub", StringComparison.OrdinalIgnoreCase)).ToArray();
        var verified = user.Claims.Where(c => string.Equals(c.Type, "email_verified", StringComparison.OrdinalIgnoreCase)).ToArray();
        var roles = user.Claims.Where(c => string.Equals(c.Type, options.RoleClaimType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "role", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "roles", StringComparison.OrdinalIgnoreCase)).ToArray();
        return markers.Length == 1
            && markers[0].Type == BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType
            && markers[0].Value == "true"
            && markers[0].Issuer == options.Authority
            && markers[0].OriginalIssuer == options.Authority
            && subjects.Length == 1 && subjects[0].Type == "sub"
            && !string.IsNullOrWhiteSpace(subjects[0].Value)
            && verified.Length == 1 && verified[0].Type == "email_verified"
            && string.Equals(verified[0].Value, "true", StringComparison.OrdinalIgnoreCase)
            && roles.Length == 0
            && !user.Claims.Any(c => string.Equals(c.Type, options.AdvertiserIdClaimType, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Type, options.CreatorIdClaimType, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Type, options.ReviewerWorkspaceClaimType, StringComparison.OrdinalIgnoreCase));
    }

    // Authorization to create a NEW registration remains separately fail-closed.
    public static bool IsPendingAdvertiserRegistration(ClaimsPrincipal user, BlissAuthenticationOptions options) =>
        options.Enabled && options.SupabaseEnabled && options.AdvertiserRegistrationRequested
        && IsPendingAdvertiserIdentity(user, options);

    public static bool IsPendingCreatorIdentity(ClaimsPrincipal user, BlissAuthenticationOptions options)
    {
        if (user.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(options.Authority))
            return false;
        var markers = user.Claims.Where(c => string.Equals(c.Type,
            BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        var subjects = user.Claims.Where(c => string.Equals(c.Type, "sub", StringComparison.OrdinalIgnoreCase)).ToArray();
        var verified = user.Claims.Where(c => string.Equals(c.Type, "email_verified", StringComparison.OrdinalIgnoreCase)).ToArray();
        var roles = user.Claims.Where(c => string.Equals(c.Type, options.RoleClaimType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "role", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "roles", StringComparison.OrdinalIgnoreCase)).ToArray();
        return markers.Length == 1
            && markers[0].Type == BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType
            && markers[0].Value == "true"
            && markers[0].Issuer == options.Authority
            && markers[0].OriginalIssuer == options.Authority
            && subjects.Length == 1 && subjects[0].Type == "sub"
            && !string.IsNullOrWhiteSpace(subjects[0].Value)
            && verified.Length == 1 && verified[0].Type == "email_verified"
            && string.Equals(verified[0].Value, "true", StringComparison.OrdinalIgnoreCase)
            && roles.Length == 0
            && !user.Claims.Any(c => string.Equals(c.Type, options.AdvertiserIdClaimType, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Type, options.CreatorIdClaimType, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Type, options.ReviewerWorkspaceClaimType, StringComparison.OrdinalIgnoreCase));
    }


    // Closing creator signup does not de-scope an existing signed pending cookie.
    public static bool IsPendingCreatorRegistration(ClaimsPrincipal user, BlissAuthenticationOptions options) =>
        options.Enabled && options.SupabaseEnabled && options.CreatorRegistrationRequested
        && IsPendingCreatorIdentity(user, options);

    public static bool CanWrite(ClaimsPrincipal user, BlissAuthenticationOptions options) =>
        !options.Enabled
        || user.IsInRole(options.OperatorRole)
        || user.IsInRole(options.AdminRole);

    public static bool CanReadOperations(ClaimsPrincipal user, BlissAuthenticationOptions options) =>
        !options.Enabled
        || user.IsInRole(options.OperatorRole)
        || user.IsInRole(options.ReviewerRole)
        || user.IsInRole(options.AdminRole);

    public static bool CanReview(ClaimsPrincipal user, BlissAuthenticationOptions options) =>
        !options.Enabled
        || user.IsInRole(options.ReviewerRole)
        || user.IsInRole(options.AdminRole);

    // Task #4 creator self-service is entirely disabled by default and
    // requires one issuer-bound, owner-approved, verified creator identity.
    // Never use an intake email, CRM contact ID, URL parameter or user_metadata
    // as the creator's tenant scope.
    public static bool TryResolveVerifiedCreatorId(
        ClaimsPrincipal user, BlissAuthenticationOptions options, out Guid creatorId)
    {
        creatorId = Guid.Empty;
        if (!options.Enabled || !options.SupabaseEnabled || !options.CreatorSelfServiceRequested
            || user.Identity?.IsAuthenticated != true
            || string.IsNullOrWhiteSpace(options.Authority)
            || string.IsNullOrWhiteSpace(options.CreatorRole)
            || string.IsNullOrWhiteSpace(options.CreatorIdClaimType)
            || string.IsNullOrWhiteSpace(options.RoleClaimType)
            || options.CreatorIdClaimType == options.RoleClaimType)
            return false;

        // The cookie must have exactly one approved subject and exactly one
        // issuer-bound creator role. Mixed/duplicate aliases are not harmless:
        // rejecting them avoids a second authority source being ignored by
        // case-sensitive claim resolution after cookie normalization.
        var subjectClaims = user.Claims.Where(claim =>
            string.Equals(claim.Type, "sub", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (subjectClaims.Length != 1 || subjectClaims[0].Type != "sub"
            || !options.ApprovedCreatorSubjects.Contains(subjectClaims[0].Value, StringComparer.Ordinal)
            || options.ApprovedTestSubjects.Contains(subjectClaims[0].Value, StringComparer.Ordinal))
            return false;

        var roles = user.Claims.Where(claim =>
            string.Equals(claim.Type, options.RoleClaimType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(claim.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
            || string.Equals(claim.Type, "roles", StringComparison.OrdinalIgnoreCase)
            || string.Equals(claim.Type, "role", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (roles.Length != 1
            || roles[0].Type != options.RoleClaimType
            || roles[0].Value != options.CreatorRole
            || roles[0].Issuer != options.Authority
            || roles[0].OriginalIssuer != options.Authority)
            return false;

        var creatorClaims = user.Claims.Where(claim =>
            string.Equals(claim.Type, options.CreatorIdClaimType, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (creatorClaims.Length != 1
            || creatorClaims[0].Type != options.CreatorIdClaimType
            || creatorClaims[0].Issuer != options.Authority
            || creatorClaims[0].OriginalIssuer != options.Authority
            || !Guid.TryParse(creatorClaims[0].Value, out creatorId)
            || creatorId == Guid.Empty
            || user.HasClaim(claim => claim.Type == options.AdvertiserIdClaimType
                || claim.Type == options.ReviewerWorkspaceClaimType))
        {
            creatorId = Guid.Empty;
            return false;
        }
        return true;
    }

    // Membership-backed applicants remain in the restricted registration cookie
    // lane. Privileged/legacy allowlisted subjects cannot use this alternative.
    public static bool CanResolveAdvertiserMembershipProfile(ClaimsPrincipal user, BlissAuthenticationOptions options)
    {
        if (!options.Enabled || !options.SupabaseEnabled || !options.AdvertiserSelfServiceRequested
            || !options.AdvertiserMembershipSelfServiceRequested || !IsPendingAdvertiserIdentity(user, options))
            return false;
        var subject = user.FindFirst("sub")!.Value;
        return !options.ApprovedTestSubjects.Contains(subject, StringComparer.Ordinal)
            && !options.ApprovedCreatorSubjects.Contains(subject, StringComparer.Ordinal)
            && !options.ApprovedAdvertiserSubjects.Contains(subject, StringComparer.Ordinal)
            && !options.ApprovedRegistrationOperatorSubjects.Contains(subject, StringComparer.Ordinal)
            && !options.ApprovedPrivacyOperatorSubjects.Contains(subject, StringComparer.Ordinal)
            && !user.Claims.Any(c => string.Equals(c.Type, BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType,
                StringComparison.OrdinalIgnoreCase));
    }

    // Read-only advertiser self-profile authorization. An email match,
    // public interest form, or generic authenticated role never grants it.
    public static bool TryResolveVerifiedAdvertiserId(
        ClaimsPrincipal user, BlissAuthenticationOptions options, out Guid advertiserId)
    {
        advertiserId = Guid.Empty;
        if (!options.Enabled || !options.SupabaseEnabled || !options.AdvertiserSelfServiceRequested
            || user.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(options.Authority)
            || string.IsNullOrWhiteSpace(options.RoleClaimType)
            || string.IsNullOrWhiteSpace(options.AdvertiserIdClaimType))
            return false;
        var markers = user.Claims.Where(c => string.Equals(c.Type,
            BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (markers.Length != 1
            || markers[0].Type != BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType
            || markers[0].Value != "true"
            || markers[0].Issuer != options.Authority
            || markers[0].OriginalIssuer != options.Authority)
            return false;
        var subjects = user.Claims.Where(c => string.Equals(c.Type, "sub", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (subjects.Length != 1 || subjects[0].Type != "sub"
            || !options.ApprovedAdvertiserSubjects.Contains(subjects[0].Value, StringComparer.Ordinal)
            || options.ApprovedTestSubjects.Contains(subjects[0].Value, StringComparer.Ordinal)
            || options.ApprovedCreatorSubjects.Contains(subjects[0].Value, StringComparer.Ordinal))
            return false;
        var roles = user.Claims.Where(c =>
            string.Equals(c.Type, options.RoleClaimType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "role", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "roles", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (roles.Length != 1 || roles[0].Type != options.RoleClaimType
            || roles[0].Value != options.AdvertiserRole
            || roles[0].Issuer != options.Authority || roles[0].OriginalIssuer != options.Authority)
            return false;
        var ids = user.Claims.Where(c => string.Equals(c.Type, options.AdvertiserIdClaimType, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (ids.Length != 1 || ids[0].Type != options.AdvertiserIdClaimType
            || ids[0].Issuer != options.Authority || ids[0].OriginalIssuer != options.Authority
            || !Guid.TryParse(ids[0].Value, out advertiserId) || advertiserId == Guid.Empty
            || user.HasClaim(c => c.Type == options.CreatorIdClaimType || c.Type == options.ReviewerWorkspaceClaimType))
        {
            advertiserId = Guid.Empty;
            return false;
        }
        return true;
    }

    // An authenticated reviewer is never implicitly assigned to all tenants.
    // The workspace claim must originate in a verified OIDC principal; the
    // request path, advertiser_id claim, or any HTTP header is not an assignment.
    // Administrators retain their pre-existing explicitly privileged scope.
    public static bool CanReviewWorkspace(ClaimsPrincipal user, BlissAuthenticationOptions options, Guid workspaceId)
    {
        if (!options.Enabled) return true; // local Development fixture only
        if (workspaceId == Guid.Empty || user.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(options.AdminRole)) return true;
        return user.IsInRole(options.ReviewerRole)
            && !string.IsNullOrWhiteSpace(options.ReviewerWorkspaceClaimType)
            && user.FindAll(options.ReviewerWorkspaceClaimType)
                .Any(claim => Guid.TryParse(claim.Value, out var parsed)
                    && parsed != Guid.Empty && parsed == workspaceId);
    }
}

public sealed class OperatorIdentity(BlissAuthenticationOptions options)
{
    public string ResolveLabel(ClaimsPrincipal user, string submittedLabel)
    {
        if (!options.Enabled)
        {
            return submittedLabel;
        }

        var label = user.FindFirst(options.NameClaimType)?.Value
            ?? user.FindFirst("preferred_username")?.Value
            ?? user.FindFirst(ClaimTypes.Email)?.Value
            ?? user.FindFirst("email")?.Value
            ?? user.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(label))
        {
            throw new InvalidOperationException("The authenticated identity has no usable operator label.");
        }

        return label.Trim().Length <= 128
            ? label.Trim()
            : label.Trim()[..128];
    }
}
