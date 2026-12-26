using Bliss.Api.Security;
using Microsoft.AspNetCore.Http;

namespace Bliss.Api.Runtime;

/// <summary>
/// Narrow public advertiser onboarding surface while all other Bliss business
/// APIs and pages stay in restricted-preview mode. Separate from the Factory STOP.
/// Only activate with ProductionPostureEvaluator PASS and explicit opt-in flags.
/// </summary>
public static class PublicAdvertiserRegistrationGate
{
    private static readonly HashSet<string> PublicGetPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/", "/index.html", "/health/live",
        "/preview-status",
        "/wedding-planner.css", "/wedding-planner.js", "/preview-lock.js",
        "/assets/bliss-chapel-hero.jpg", "/favicon.ico",
        "/bliss-ui.css", "/alpha-brand-system.css", "/assets/alpha-global-media-logo.svg",
        "/launch-navigation.js", "/launch-status.js", "/operator-console.js", "/operator-console.css", "/creator-account.html",
        "/source-media.html", "/acquisition.html", "/workspace-access.html",
        "/advertiser-registration.html", "/advertiser-registration.js",
        "/advertiser-account-privacy.html", "/advertiser-account-terms.html",
        "/advertiser-login.html", "/creator-login.html", "/login.html", "/alpha-intake.css", "/contact.html",
        // AGM-019 Task 8: Ask Alpha's authoritative published service catalog (static) and the read-only
        // Advertising Real Estate catalog projection (no price, availability, identity or asset).
        "/services.html", "/public-catalog.js", "/api/public/advertising-real-estate/catalog",
        // Static dashboard shell; exact read-only endpoints enforce issuer/subject authorization.
        "/advertiser-dashboard.html", "/advertiser-dashboard.js", "/creator-dashboard.css",
        "/api/advertisers/registration-status", "/api/advertisers/me",
        "/api/advertisers/my-campaign-drafts", "/advertiser-campaign-drafts.js", "/advertiser-campaign-budget.js",
        // AGM-015 T02: the customer's own stated budget (same membership/consent rule as drafts).
        "/api/advertisers/my-campaign-drafts/budget",
        // Controller additionally requires Runtime:CommercialPlacementOffers:Enabled, membership and consent.
        "/api/advertisers/my-placement-offers", "/advertiser-placement-offers.js",
        "/advertiser-operator-review.html", "/advertiser-operator-review.js",
        "/api/advertisers/operator-review",
        // Supabase custom OAuth consent screen follows the verified 302 challenge.
        // These are only static sign-in assets, not additional business APIs.
        "/oauth-consent.html", "/oauth-consent.css", "/oauth-consent.bundle.js",
        "/api/auth/supabase-config", "/api/auth/session", "/api/auth/login",
        "/signin-oidc", "/signout-callback-oidc",
        // Supabase invitation and password-recovery emails return to the Site URL root. The root's
        // invitation-entry.js moves the fragment (never sent to the server) to account-setup, which
        // talks only to Supabase Auth and changes nothing in Bliss. Static assets only: no new API,
        // no signup; role and owner checks still happen at OIDC sign-in.
        "/invitation-entry.js", "/account-setup.html", "/account-setup.bundle.js"
    };

    private static readonly HashSet<string> PublicPostPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/advertisers/register", "/api/auth/logout",
        "/api/advertisers/my-campaign-drafts",
        "/api/advertisers/my-campaign-drafts/creative-handoff-preview",
        "/api/advertisers/my-campaign-drafts/creative-provider-consent",
        "/api/advertisers/my-campaign-drafts/creative-artwork",
        "/api/advertisers/my-campaign-drafts/starter-offer",
        "/api/advertisers/my-campaign-drafts/budget",
        "/api/advertisers/my-placement-offers",
        "/api/advertisers/operator-review",
        "/api/advertisers/operator-review/starter-reconcile",
        // OIDC uses the framework-protected code/nonce/state callback. Some
        // providers send the authorization response as a form POST.
        "/signin-oidc", "/signout-callback-oidc"
    };

    // The creator addition never changes the advertiser allowlist; each new
    // route is gated independently and public business APIs stay closed.
    private static readonly HashSet<string> CreatorGetPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/creator-registration.html", "/creator-registration.js",
        "/creator-dashboard.html", "/creator-dashboard.js",
        "/api/creators/registration", "/api/creators/operator-review",
        "/api/creators/operator-review/inventory",
        "/api/creators/operator-review/campaign-invitation", "/api/creators/campaign-invitations",
        "/api/creators/operator-review/compensation-proposal",
        "/api/creators/operator-review/allocation-history", "/api/creators/allocation-history",
        "/api/creators/operator-review/settlement-evidence", "/api/creators/operator-review/settlement-exception",
        "/api/creators/operator-review/fulfillment-manifest", "/api/creators/operator-review/designed-preview-review",
        "/creator-operator-review.html", "/creator-operator-review.js",
        "/alpha-privacy.html", "/alpha-terms.html",
        "/creator-account-privacy.html", "/creator-account-terms.html",
        "/join-creator.html", "/alpha-intake.js"
    };
    private static readonly HashSet<string> CreatorPostPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/creators/register", "/api/creators/operator-review", "/api/creators/operator-review/verify-channel",
        "/api/creators/inventory/pause", "/api/creators/inventory/draft",
        "/api/creators/operator-review/inventory",
        "/api/creators/operator-review/campaign-invitation", "/api/creators/campaign-invitations",
        "/api/creators/operator-review/compensation-proposal", "/api/creators/compensation-response",
        "/api/creators/operator-review/agreement-evidence", "/api/creators/operator-review/allocation-history",
        "/api/creators/operator-review/settlement-evidence", "/api/creators/operator-review/payable-review",
        "/api/creators/operator-review/designed-preview-custody", "/api/creators/operator-review/designed-preview-hosted", "/api/creators/operator-review/factory-submission", "/api/creators/operator-review/factory-artwork", "/api/creators/operator-review/factory-render-status", "/api/creators/operator-review/factory-private-video", "/api/creators/operator-review/fictional-preview", "/api/creators/operator-review/factory-visual-review",
        "/api/creators/operator-review/settlement-exception"
    };

    // Stripe's signed Starter payment notification. The controller authenticates the exact raw body with the
    // endpoint signing secret; there is no browser session or cookie. Without it the operator reconciliation
    // (POST /api/advertisers/operator-review/starter-reconcile) can never find a signed receipt.
    public const string StarterStripeWebhookPath = "/webhooks/stripe/starter";

    // Gemini app MCP connector: OAuth discovery, registration, owner approval, token and JSON-RPC.
    // Controllers independently require the flag, PKCE, the Gemini relay and an approved staff session.
    private static readonly HashSet<string> GeminiMcpGetPaths = new(StringComparer.Ordinal)
    {
        "/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/mcp",
        "/.well-known/oauth-authorization-server", "/oauth/authorize"
    };
    private static readonly HashSet<string> GeminiMcpPostPaths = new(StringComparer.Ordinal)
        { "/oauth/register", "/oauth/token", "/oauth/authorize/approve", "/mcp" };

    // AGM-015 T02: internal Academy assessment in restricted production. Only while staff readiness and preparation are both
    // enabled AND exactly one internal assessment workspace is configured; only that workspace's Academy production and Brand DNA
    // routes, plus the custody-bound Factory import and its custody read. Every controller still enforces issuer-bound staff,
    // review policy, workspace binding and (for imports) live custody. Workspace creation, handoff, AI, measurement and every
    // advertiser or other workspace route stay closed.
    public enum InternalAcademyRoute { None, Staff, Review }
    public static readonly IReadOnlySet<string> InternalAcademyConsolePaths = new HashSet<string>(StringComparer.Ordinal)
        { "/internal-academy-assessment.html", "/internal-academy-assessment.js" };
    public static bool InternalAcademyAssessmentAllowed(string? method, string value, Guid? internalWorkspace) =>
        InternalAcademyRouteKind(method, value, internalWorkspace) != InternalAcademyRoute.None;
    // Staff: issuer-bound staff only. Review: issuer-bound staff, or a verified reviewer assigned to the internal workspace.
    public static InternalAcademyRoute InternalAcademyRouteKind(string? method, string value, Guid? internalWorkspace)
    {
        var path = value;
        var allowed = InternalAcademyPath(method, path, internalWorkspace);
        if (!allowed) return InternalAcademyRoute.None;
        var s = path.Split('/');
        var review = string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && (s.Length == 11 && s[^1] == "reviews" || s.Length == 9 && s[^1] == "geography-evidence")
            || s.Length > 6 && s[5] == "production" && s[6] == "review";
        return review ? InternalAcademyRoute.Review : InternalAcademyRoute.Staff;
    }

    // Authorization for an opened internal route. Never an advertiser, creator or pending applicant; always a verified principal.
    public static bool InternalAcademyPrincipalAllowed(System.Security.Claims.ClaimsPrincipal user, Bliss.Api.Security.BlissAuthenticationOptions auth,
        InternalAcademyRoute route, Guid internalWorkspace)
    {
        if (route == InternalAcademyRoute.None || user.Identity?.IsAuthenticated != true
            || Bliss.Api.Security.VerifiedPrincipal.From(auth, user) is null) return false;
        if (Bliss.Api.Controllers.StaffCreativeReadinessController.IsStaff(user, auth)) return true;
        if (route != InternalAcademyRoute.Review) return false;
        var tenantClaims = new[] { BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType,
            BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType, BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType,
            auth.AdvertiserIdClaimType, auth.CreatorIdClaimType };
        if (user.Claims.Any(c => tenantClaims.Contains(c.Type, StringComparer.OrdinalIgnoreCase))) return false;
        return Bliss.Api.Security.BlissAuthorization.CanReview(user, auth)
            && Bliss.Api.Security.BlissAuthorization.CanReviewWorkspace(user, auth, internalWorkspace);
    }

    private static bool InternalAcademyPath(string? method, string value, Guid? internalWorkspace)
    {
        if (internalWorkspace is not { } internalId || internalId == Guid.Empty) return false;
        var get = string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);
        var post = string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase);
        if (!get && !post) return false;
        var s = value.Split('/');
        static bool Id(string x, out Guid id) => Guid.TryParseExact(x, "D", out id) && id != Guid.Empty;
        // /api/internal/factory-artwork/{asset}/academy-candidate[/{brief}]
        if (s.Length is 6 or 7 && s[0] == "" && s[1] == "api" && s[2] == "internal" && s[3] == "factory-artwork" && Id(s[4], out _)
            && s[5] == "academy-candidate")
            return s.Length == 6 ? post : get && Id(s[6], out _);
        // /api/wedding-planner/workspaces/{internal}/{brand-dna|production}/...
        if (s.Length < 6 || s[0] != "" || s[1] != "api" || s[2] != "wedding-planner" || s[3] != "workspaces"
            || !Id(s[4], out var workspace) || workspace != internalId) return false;
        var rest = s[5..];
        static bool Is(string[] r, params string[] shape) => r.Length == shape.Length
            && r.Zip(shape).All(p => p.Second == "{id}" ? Id(p.First, out _) : p.First == p.Second);
        if (Is(rest, "brand-dna")) return get || post;
        if (Is(rest, "brand-dna", "confirm")) return post;
        if (Is(rest, "production", "references")) return get;
        if (Is(rest, "production", "briefs")) return get || post;
        if (Is(rest, "production", "briefs", "{id}")) return get;
        if (Is(rest, "production", "briefs", "{id}", "candidates")) return post;
        if (Is(rest, "production", "briefs", "{id}", "candidates", "{id}", "image")) return get;
        if (Is(rest, "production", "briefs", "{id}", "candidates", "{id}", "reviews")) return post;
        if (Is(rest, "production", "briefs", "{id}", "geography-evidence")) return post;
        if (Is(rest, "production", "review", "briefs", "{id}")) return get;
        if (Is(rest, "production", "review", "briefs", "{id}", "candidates", "{id}", "image")) return get;
        return false;
    }

    // AGM-015 section 05: the staff-only economics research and benchmark-evidence routes, exact shapes only, opened by their own
    // default-off switch. Every route is still authorized by its controller (staff read, operator write, reviewer review)
    // and unsafe methods by the global CSRF check.
    public static bool EconomicsResearchStaffPath(string? method, string value)
    {
        static bool Id(string x) => Guid.TryParseExact(x, "D", out var id) && id != Guid.Empty;
        var r = value.Split('/');
        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
            // The market list is staff-only (StaffReadPolicy); staff need market ids to queue research runs.
            return value is "/api/economics/benchmark-evidence" or "/api/economics/markets" or "/api/economics/research-runs"
                || (r.Length == 5 && r[1] == "api" && r[2] == "economics" && r[3] == "research-runs" && Id(r[4]) && r[0] == "");
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)) return false;
        return value == "/api/economics/research-runs"
            || (r.Length == 6 && r[0] == "" && r[1] == "api" && r[2] == "economics" && r[3] == "research-runs" && Id(r[4]) && r[5] == "candidates")
            || (r.Length == 6 && r[0] == "" && r[1] == "api" && r[2] == "economics" && r[3] == "research-candidates" && Id(r[4]) && r[5] == "review");
    }

    // AGM-015 T02: commercial review/preview for staff (Runtime:CommercialReview:StaffAccessEnabled). Exact paths only; the
    // controllers additionally require the staff identity and role (CommercialReviewAccess). Issuance is never listed.
    // The custom-quote order readback joined this lane (#575 8088156027): it answered the registration-only 503 on the staff
    // Commercial Desk. It stays closed to the restricted-preview gate and to staff preparation alone; the controller still
    // admits operating staff (desk switch, staff preparation, issuer-bound staff) or, read-only with every action
    // off, listed commercial-review staff (CommercialReviewAccess). Issue, reconcile and production writes stay unlisted.
    public static bool CommercialReviewStaffPath(string? method, string value) =>
        string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            ? string.Equals(value, "/api/internal/customer-budget-links", StringComparison.Ordinal)
                || string.Equals(value, "/api/internal/custom-quote-desk/orders", StringComparison.Ordinal)
            : string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(value, "/api/internal/customer-budget-links", StringComparison.Ordinal)
                    || string.Equals(value, "/api/internal/customer-budget-links/unlink", StringComparison.Ordinal)
                    || string.Equals(value, "/api/internal/custom-quote-desk/preview", StringComparison.Ordinal));

    public static bool IsAllowed(string? method, PathString path, bool creatorRegistrationEnabled = false, bool staffCreativeReadinessEnabled = false, bool staffCreativePreparationEnabled = false, bool starterStripeWebhookEnabled = false, bool geminiMcpEnabled = false, bool economicsResearchStaffEnabled = false, bool commercialReviewStaffEnabled = false)
    {
        var value = path.Value ?? "";
        if (economicsResearchStaffEnabled && EconomicsResearchStaffPath(method, value)) return true;
        if (commercialReviewStaffEnabled && CommercialReviewStaffPath(method, value)) return true;
        if (geminiMcpEnabled && (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) ? GeminiMcpGetPaths.Contains(value)
            : string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && GeminiMcpPostPaths.Contains(value))) return true;
        // Streamable HTTP clients may probe GET (SSE stream) or DELETE (session end) on /mcp. The controller answers
        // these exactly (405, not offered; 404 when MCP is off); a gate 503 looks like an outage to the client.
        if (geminiMcpEnabled && string.Equals(value, "/mcp", StringComparison.Ordinal)
            && (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase))) return true;
        // Exact POST only, and only while the receiver itself is enabled.
        if (starterStripeWebhookEnabled && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
            && string.Equals(value, StarterStripeWebhookPath, StringComparison.Ordinal)) return true;
        // Exact read-only receipt route; controller enforces issuer-bound operator authorization.
        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && string.Equals(value, "/api/advertisers/operator-review/starter-receipts", StringComparison.OrdinalIgnoreCase)) return true;
        if (staffCreativePreparationEnabled && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(value, "/api/internal/creative-preparation", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-image-reservation", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-image-review", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/starter-offer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/starter-offer-provenance", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/creator-industry", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/creator-industry/revoke", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/reconsideration/form", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/match-review", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/starter-package-evidence", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/starter-package-file", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/starter-order-closure", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/starter-checkout", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/affiliate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/fleet", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-fleet-quote", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-fleet-quote/review", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-placement-quote", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-placement-quote/rate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-placement-quote/review", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/customer-budget-links", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/customer-budget-links/unlink", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/lead-generation", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/offer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/offer/hold", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/offer/hold/release", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/starter-video/render-authorization", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/starter-video/render-dispatch", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/starter-video/render-exception", StringComparison.OrdinalIgnoreCase))) return true;
        if (staffCreativePreparationEnabled && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(value, "/api/internal/creative-preparation/queue", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/starter-country-closure-report", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/starter-payment-status", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/creative-preparation/quality-rejections", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/reconsideration", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/reconsideration/auto-status", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/orders", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/research-leads", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/creator-market-map", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-opportunities/creator-industry", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/drafts", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/offers", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-proposal/slot-ledger", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-fleet-quote", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/commercial-fleet-quote/review", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/customer-budget-links", StringComparison.OrdinalIgnoreCase))) return true;
        // Exact read-only staff gallery routes; controller independently checks issuer-bound staff and configured credential.
        if (staffCreativePreparationEnabled && staffCreativeReadinessEnabled && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(value, "/api/internal/factory-artwork", StringComparison.OrdinalIgnoreCase)) return true;
            var segments = value.Split('/');
            if (segments.Length == 6 && segments[0] == "" && segments[1] == "api" && segments[2] == "internal"
                && segments[3] == "factory-artwork" && Guid.TryParseExact(segments[4], "D", out var assetId) && assetId != Guid.Empty
                && segments[5] is "artwork" or "branded" or "quality") return true;
            // Task 6: read-only Factory geometry parity.
            if (string.Equals(value, "/api/internal/factory-artwork/real-estate-geometry", StringComparison.Ordinal)) return true;
            // Task 4: read-only internal Treatment C previews of an existing asset (list, then exact MP4 by source digest).
            if (segments.Length is 6 or 7 && segments[0] == "" && segments[1] == "api" && segments[2] == "internal"
                && segments[3] == "factory-artwork" && Guid.TryParseExact(segments[4], "D", out var previewAsset) && previewAsset != Guid.Empty
                && segments[5] == "previews"
                && (segments.Length == 6 || (segments[6].Length == 68 && segments[6].EndsWith(".mp4", StringComparison.Ordinal)
                    && segments[6][..64].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))) return true;
        }
        if (staffCreativeReadinessEnabled && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && string.Equals(value, "/api/internal/creative-readiness", StringComparison.OrdinalIgnoreCase)) return true;
        if (staffCreativeReadinessEnabled && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(value, "/api/internal/gemini-second-opinion/readiness", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "/api/internal/gemini-second-opinion/model", StringComparison.OrdinalIgnoreCase))) return true;
        if (staffCreativeReadinessEnabled && staffCreativePreparationEnabled
            && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
            && string.Equals(value, "/api/internal/gemini-second-opinion/advise", StringComparison.OrdinalIgnoreCase)) return true;
        if (staffCreativeReadinessEnabled && staffCreativePreparationEnabled
            && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && string.Equals(value, "/api/internal/gemini-second-opinion/receipt", StringComparison.OrdinalIgnoreCase)) return true;
        // Aggregate order feed: the controller independently requires the pinned GitHub workload token
        // (own audience, switch and workflow pin). No cookie session can use it.
        if (staffCreativeReadinessEnabled && staffCreativePreparationEnabled
            && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && string.Equals(value, "/api/internal/commercial-orders/readback", StringComparison.Ordinal)) return true;
        // Operations inspection feed (T12): same workload-token-only pattern, own audience and switch.
        if (staffCreativeReadinessEnabled && staffCreativePreparationEnabled
            && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && string.Equals(value, "/api/internal/operations/inspection", StringComparison.Ordinal)) return true;
        // Static staff console contains no customer data; APIs still enforce issuer-bound staff.
        if (staffCreativePreparationEnabled && (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
            && (string.Equals(value, "/staff-creative-preparation.html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "/staff-creative-preparation.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "/staff-factory-artwork.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "/staff-illustration-economics.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "/alpha-brand-system.css", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "/ad-composer.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "/real-estate-showcase.js", StringComparison.OrdinalIgnoreCase))) return true;
        if (creatorRegistrationEnabled)
        {
            if ((string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
                && CreatorGetPaths.Contains(value)) return true;
            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && CreatorPostPaths.Contains(value)) return true;
        }
        return (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
            ? PublicGetPaths.Contains(value) || PublicArtwork.Paths.Contains(value)
            : string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && PublicPostPaths.Contains(value);
    }

    // UI-first Executive overview (Mission Control, /operations#/executive) in restricted production. Opened only by its own
    // default-off switch (Runtime:ExecutiveOverview:StaffAccessEnabled) AND an authenticated issuer-bound staff principal,
    // decided in this gate (it runs before authentication). Exact GET/HEAD paths only: the console's static files (no data),
    // and the five read-only readings the Executive view uses. Every other console API and
    // every write stay closed; controllers keep their own policies.
    public static readonly IReadOnlySet<string> ExecutiveOverviewStaticPaths = new HashSet<string>(StringComparer.Ordinal)
    {
        "/operations", "/operations/", "/operations/index.html",
        // The console sidebar logo as a plain raster. The shared SVG wraps a nested data: image, which Chrome could leave
        // unpainted on a static view (blank Executive logo at 1312x1176 while Overview's animation repainted it).
        "/operations/alpha-global-media-logo.webp"
    };
    public static readonly IReadOnlySet<string> ExecutiveOverviewReadPaths = new HashSet<string>(StringComparer.Ordinal)
    {
        "/api/runtime/status", "/api/operations/metrics", "/api/match-reviews/queue",
        "/api/operations/routes", "/api/wedding-planner/workspaces"
    };
    public static readonly IReadOnlySet<string> ExecutiveOverviewEntryPages = new HashSet<string>(StringComparer.Ordinal)
        { "/operations", "/operations/", "/operations/index.html" };
    public const string ExecutiveOverviewSignIn = "/api/auth/login?returnUrl=%2Foperations";
    private static readonly System.Text.RegularExpressions.Regex ExecutiveOverviewAsset =
        new(@"\A/operations/[a-z0-9-]+\.(js|css)\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    public static bool ExecutiveOverviewPath(string? method, string value) =>
        (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
        && (ExecutiveOverviewStaticPaths.Contains(value) || ExecutiveOverviewReadPaths.Contains(value) || ExecutiveOverviewAsset.IsMatch(value));

    // Mirrors StaffCreativeReadinessController.IsStaff step by step and names the first failed requirement.
    // "staff" only when IsStaff is true. Codes are fixed strings; they never contain configuration values.
    public static string StaffDenialReason(System.Security.Claims.ClaimsPrincipal user, Bliss.Api.Security.BlissAuthenticationOptions auth)
    {
        if (Bliss.Api.Controllers.StaffCreativeReadinessController.IsStaff(user, auth)) return "staff";
        if (user.Identity?.IsAuthenticated != true) return "not-signed-in";
        if (!auth.Enabled || !auth.SupabaseEnabled || !auth.StaffCreativeReadinessRequested
            || string.IsNullOrWhiteSpace(auth.Authority) || string.IsNullOrWhiteSpace(auth.RoleClaimType)) return "staff-access-not-configured";
        var tenant = new[] { BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType,
            BlissAuthenticationOptions.AdvertiserSelfServiceMarkerClaimType, BlissAuthenticationOptions.CreatorRegistrationPendingMarkerClaimType,
            auth.AdvertiserIdClaimType, auth.CreatorIdClaimType, auth.ReviewerWorkspaceClaimType };
        if (user.Claims.Any(c => tenant.Contains(c.Type, StringComparer.OrdinalIgnoreCase))) return "customer-or-applicant-identity";
        var subjects = user.Claims.Where(c => string.Equals(c.Type, "sub", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (subjects.Length != 1 || subjects[0].Type != "sub" || string.IsNullOrWhiteSpace(subjects[0].Value)) return "subject-missing";
        var sub = subjects[0].Value;
        if (auth.ApprovedAdvertiserSubjects.Contains(sub, StringComparer.Ordinal) || auth.ApprovedCreatorSubjects.Contains(sub, StringComparer.Ordinal))
            return "subject-is-customer-account";
        if (!auth.ApprovedTestSubjects.Contains(sub, StringComparer.Ordinal)) return "subject-not-in-approved-test-subjects";
        if (!auth.ApprovedRegistrationOperatorSubjects.Contains(sub, StringComparer.Ordinal)) return "subject-not-in-approved-registration-operators";
        var roles = user.Claims.Where(c => string.Equals(c.Type, auth.RoleClaimType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, System.Security.Claims.ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "role", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Type, "roles", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (roles.Length == 0) return "no-staff-role";
        if (roles.Length > 1) return "more-than-one-role";
        if (roles[0].Issuer != auth.Authority || roles[0].OriginalIssuer != auth.Authority || roles[0].Type != auth.RoleClaimType) return "role-not-from-configured-issuer";
        return "role-is-not-operator-or-admin";
    }

    public static string ExecutiveAccessDeniedPage(System.Security.Claims.ClaimsPrincipal user, string reason)
    {
        static string H(string? v) => System.Net.WebUtility.HtmlEncode(v ?? "");
        var subject = user.Claims.Where(c => c.Type == "sub").Select(c => c.Value).FirstOrDefault();
        return "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<title>Staff access required | Alpha Global Media</title><link rel=\"stylesheet\" href=\"/alpha-brand-system.css\"></head>"
            + "<body class=\"agm-app-main\"><main style=\"max-width:720px;margin:48px auto\">"
            + "<p class=\"agm-kicker\">Operations</p><h1 class=\"agm-page-heading\">Staff access required</h1>"
            + "<div class=\"agm-state agm-state--error\" role=\"alert\"><p class=\"agm-state__title\">You are signed in, but this account is not an approved staff identity.</p>"
            + "<p>Staff access is granted by an owner to an issuer subject, never by email address. Send the two values below to the owner.</p></div>"
            + "<div class=\"agm-table-wrap\" style=\"margin-top:16px\"><table class=\"agm-table\"><tbody>"
            + "<tr><th scope=\"row\">Your issuer subject</th><td><code>" + H(subject) + "</code></td></tr>"
            + "<tr><th scope=\"row\">Reason code</th><td><code>" + H(reason) + "</code></td></tr>"
            + "</tbody></table></div>"
            + "<p class=\"agm-actions\" style=\"margin-top:16px\"><a class=\"agm-button agm-button--secondary\" href=\"/\">Return to the home page</a></p>"
            + "</main></body></html>";
    }

    // All operations-console departments, read-only, for authenticated issuer-bound staff (same IsStaff admission as the
    // Executive overview). Own default-off switch Runtime:StaffConsole:ReadAccessEnabled, effective only together with the
    // Executive switch. GET/HEAD only; the path must sit under one of the console's fixed API prefixes and every further
    // segment must be a lowercase word, which includes a lowercase GUID (max depth 9). Writes, audit exports, auth and every other prefix stay
    // closed, and each controller still applies its own policy (StaffRead, Review, etc.).
    public static readonly IReadOnlyList<string[]> StaffConsoleReadPrefixes = new[]
    {
        "advertiser-opportunities", "advertiser-programs", "advertisers", "affiliate-networks", "audit/verify",
        "bliss/matches", "campaign-bindings", "campaign-placement-runs", "campaign-placements", "campaigns", "content-items",
        "creator-ingestions", "creators", "data-provenances", "economics", "match-evaluation-runs", "match-formation-runs",
        "match-review-decisions", "match-reviews", "network-accesses", "operations", "program-accesses", "rule-versions",
        "runtime", "wedding-planner", "financials/mock-review", "internal/factory-console"
    }.Select(p => p.Split('/')).ToArray();
    private static readonly System.Text.RegularExpressions.Regex StaffConsoleSegment =
        new(@"\A[a-z0-9]+(-[a-z0-9]+)*\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    public static bool StaffConsoleReadPath(string? method, string value)
    {
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
            return false;
        var s = value.Split('/');
        // Max depth 9 below /api (planner production reads such as …/briefs/{id}/candidates/{id}/image).
        if (s.Length < 3 || s.Length > 11 || s[0] != "" || s[1] != "api") return false;
        var rest = s[2..];
        // Lowercase words only; a lowercase GUID is such a word, an uppercase one is not.
        if (rest.Any(x => !StaffConsoleSegment.IsMatch(x))) return false;
        if (rest.Contains("export")) return false;
        return StaffConsoleReadPrefixes.Any(prefix => rest.Length >= prefix.Length && prefix.SequenceEqual(rest[..prefix.Length]));
    }

    // Staff console internal workflows (POST only), exact route shapes taken from the console's own calls. Own default-off
    // switch Runtime:StaffConsole:WriteAccessEnabled, effective only with the read and Executive switches; same IsStaff
    // admission; the global CSRF check and each controller's Write/Review policy still apply. Never listed: contact-route
    // transmission (outreach), Academy image generation (unmetered legacy provider path), economics research, payment,
    // /api/internal/*, auth and every PUT/PATCH/DELETE.
    public static readonly IReadOnlySet<string> StaffConsoleWriteTemplates = new HashSet<string>(StringComparer.Ordinal)
    {
        "/api/bliss/matches", "/api/bliss/matches/{id}/evaluate-rules",
        "/api/creator-ingestions", "/api/campaign-placements", "/api/match-review-decisions",
        // Chapel TEST acceptance: a NEW SYNTHETIC_FIXTURE ACTIVE opportunity under an owner-designated synthetic advertiser only
        // (Runtime:SyntheticFixtures:AdvertiserIds, empty by default); never verifiable, quoted, placed, sent or paid.
        "/api/advertiser-opportunities/synthetic-fixtures",
        "/api/economics/quotes", "/api/economics/quotes/{id}/approvals", "/api/economics/quotes/{id}/outcomes",
        "/api/economics/campaign-performance", "/api/economics/compensation-illustrations",
        "/api/economics/historical-placements", "/api/economics/recommendations",
        "/api/wedding-planner/workspaces", "/api/wedding-planner/workspaces/{id}/sessions",
        "/api/wedding-planner/sessions/{id}/messages", "/api/wedding-planner/sessions/{id}/economics/recommendations",
        "/api/operations/tempo", "/api/operations/week", "/api/operations/rotation", "/api/operations/models",
        "/api/operations/metrics", "/api/operations/measure", "/api/operations/learning", "/api/operations/handoff",
        "/api/operations/hosted", "/api/operations/creative", "/api/operations/acceptance", "/api/operations/ledger/review",
        "/api/operations/academy/acceptance-voyages", "/api/operations/academy/parity", "/api/operations/academy/production-brief",
        // Ask Alpha catalog turns and Blueprint adaptation: deterministic (RealEstateCatalog.Reply / CreativeAcademy adaptation),
        // modelCalls is always 0 and delivery NOT_SENT. Academy image generation stays closed: its legacy generator owns no
        // USD ledger (CreativeGenerationOptions.Configured refuses OpenAI), so it is not an authorized metered path.
        "/api/operations/blueprint/ask", "/api/operations/blueprint/adapt",
        "/api/audit/verify",
        // P0 milestone 2: Planner workflow (Brand DNA -> Academy production -> Handoff -> Measurement), exact shapes from
        // brand-intake.js, production.js, campaign-handoff.js and campaign-measurement.js. No provider calls (candidates
        // are staff-supplied files; ControlledAi stays its own route); controllers keep workspace access, Review policy and
        // idempotency. Academy geography evidence is not listed.
        "/api/wedding-planner/workspaces/{id}/brand-dna", "/api/wedding-planner/workspaces/{id}/brand-dna/confirm",
        "/api/wedding-planner/workspaces/{id}/production/briefs",
        "/api/wedding-planner/workspaces/{id}/production/briefs/{id}/candidates",
        "/api/wedding-planner/workspaces/{id}/production/briefs/{id}/candidates/{id}/reviews",
        "/api/wedding-planner/workspaces/{id}/handoff/candidates/{id}/approvals",
        "/api/wedding-planner/workspaces/{id}/handoff/campaigns", "/api/wedding-planner/workspaces/{id}/handoff/plans",
        "/api/wedding-planner/workspaces/{id}/measurement/observations", "/api/wedding-planner/workspaces/{id}/measurement/proposals",
        "/api/wedding-planner/workspaces/{id}/measurement/proposals/{id}/reviews",
        // Financial review notes (the console's only financial write; the mock review never moves money).
        "/api/financials/mock-review/notes"
    };
    public static bool StaffConsoleWritePath(string? method, string value)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)) return false;
        var s = value.Split('/');
        for (var i = 0; i < s.Length; i++)
            if (Guid.TryParseExact(s[i], "D", out var id) && id != Guid.Empty && s[i] == s[i].ToLowerInvariant()) s[i] = "{id}";
        return StaffConsoleWriteTemplates.Contains(string.Join('/', s));
    }

    // ControlledAi workspace for staff (same switches and IsStaff admission as the console workflows). Spend stays governed
    // by ControlledAi's own default-off controls: Runtime:ControlledAi:Enabled (false), per-kind configuration, zero default
    // daily/total USD budgets and call quota, the USD reservation ledger, explicit data-sharing consent, billing-anomaly halt
    // and idempotency. This entry only lets an approved staff identity reach that page and those exact routes.
    public static readonly IReadOnlySet<string> StaffControlledAiStatic = new HashSet<string>(StringComparer.Ordinal)
        { "/ai-workspace.html", "/ai-workspace.js", "/brand-intake.css", "/production.css" };
    public static bool StaffControlledAiPath(string? method, string value)
    {
        var get = string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
        var post = string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase);
        if (get && StaffControlledAiStatic.Contains(value)) return true;
        var s = value.Split('/');
        for (var i = 0; i < s.Length; i++)
            if (Guid.TryParseExact(s[i], "D", out var id) && id != Guid.Empty && s[i] == s[i].ToLowerInvariant()) s[i] = "{id}";
        var shape = string.Join('/', s);
        return get ? shape == "/api/wedding-planner/workspaces/{id}/ai/runs/{id}/image"
            : post && shape is "/api/wedding-planner/workspaces/{id}/ai/runs" or "/api/wedding-planner/workspaces/{id}/ai/runs/{id}/cancel"
                or "/api/wedding-planner/workspaces/{id}/ai/runs/{id}/attach-candidate";
    }

    // Unified departments (P0 milestone 1): the existing staff department pages that the registration-only gate closed,
    // static files only (GET/HEAD), for the same authenticated issuer-bound staff and read switch as the console reads.
    // Their APIs keep their own gate entries and controller policies; pages carry no data.
    public static readonly IReadOnlySet<string> StaffDepartmentPages = new HashSet<string>(StringComparer.Ordinal)
    {
        // Commercial Desk
        "/commercial-desk.html", "/commercial-desk.js", "/commercial-desk.css", "/commercial-desk-model.js",
        "/commercial-quotes.js", "/commercial-quotes.css",
        // Planner workspace (Brand Intake -> Production -> Handoff -> Measurement)
        "/production.html", "/production.js", "/production.css", "/brand-intake.html", "/brand-intake.js", "/brand-intake.css",
        "/campaign-handoff.html", "/campaign-handoff.js", "/campaign-measurement.html", "/campaign-measurement.js",
        // Financial review (built SPA under /operations/financial-review/)
        "/operations/financial-review", "/operations/financial-review/", "/operations/financial-review/index.html"
    };
    private static readonly System.Text.RegularExpressions.Regex FinancialReviewAsset =
        new(@"\A/operations/financial-review/assets/[A-Za-z0-9_-]+\.(js|css)\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    public static bool StaffDepartmentPagePath(string? method, string value) =>
        (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
        && (StaffDepartmentPages.Contains(value) || FinancialReviewAsset.IsMatch(value));

    public const string CorporateOrigin = "https://alphacreativecontent.com";
    public static readonly IReadOnlySet<string> CorporateOnlyPages = new HashSet<string>(StringComparer.Ordinal)
    {
        "/join-advertiser.html", "/join-creator.html", "/support.html", "/privacy-request.html",
        "/advertising-bucharest.html", "/advertising-medellin.html"
    };

    public static async Task InvokeAsync(HttpContext context, Func<Task> next,
        bool creatorRegistrationEnabled = false, bool staffCreativeReadinessEnabled = false, bool staffCreativePreparationEnabled = false,
        bool starterStripeWebhookEnabled = false, bool geminiMcpEnabled = false, Guid? internalAssessmentWorkspace = null,
        bool economicsResearchStaffEnabled = false, bool commercialReviewStaffEnabled = false, bool executiveOverviewStaffEnabled = false,
        bool staffConsoleReadEnabled = false, bool staffConsoleWriteEnabled = false)
    {
        var releaseMode = creatorRegistrationEnabled
            ? "advertiser-and-creator-registration" : "advertiser-registration-only";
        context.Response.Headers["X-Bliss-Mode"] = releaseMode;
        context.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsGet(context.Request.Method)
            && context.Request.Path == "/preview-status")
        {
            await context.Response.WriteAsJsonAsync(new
            {
                restrictedPreview = true,
                operational = false,
                advertiserRegistrationOpen = true,
                creatorRegistrationOpen = creatorRegistrationEnabled
            });
            return;
        }

        if (IsAllowed(context.Request.Method, context.Request.Path, creatorRegistrationEnabled, staffCreativeReadinessEnabled, staffCreativePreparationEnabled, starterStripeWebhookEnabled, geminiMcpEnabled, economicsResearchStaffEnabled, commercialReviewStaffEnabled))
        {
            await next();
            return;
        }
        // UI-first Executive overview: exact read-only paths, own switch, authenticated issuer-bound staff only.
        if (executiveOverviewStaffEnabled && (ExecutiveOverviewPath(context.Request.Method, context.Request.Path.Value ?? "")
            || (staffConsoleReadEnabled && StaffConsoleReadPath(context.Request.Method, context.Request.Path.Value ?? ""))
            || (staffConsoleReadEnabled && StaffDepartmentPagePath(context.Request.Method, context.Request.Path.Value ?? ""))
            || (staffConsoleReadEnabled && staffConsoleWriteEnabled && StaffConsoleWritePath(context.Request.Method, context.Request.Path.Value ?? ""))
            || (staffConsoleReadEnabled && staffConsoleWriteEnabled && StaffControlledAiPath(context.Request.Method, context.Request.Path.Value ?? ""))))
        {
            var staffAuth = context.RequestServices.GetService(typeof(Bliss.Api.Security.BlissAuthenticationOptions)) as Bliss.Api.Security.BlissAuthenticationOptions;
            var staffResult = await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.AuthenticateAsync(context);
            var staffUser = staffResult.Succeeded ? staffResult.Principal! : new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
            if (staffAuth is not null && Bliss.Api.Controllers.StaffCreativeReadinessController.IsStaff(staffUser, staffAuth))
            {
                context.User = staffUser;
                await next();
                return;
            }
            // A signed-out browser opening the console page goes to the existing sign-in challenge (fixed local return path);
            // every other anonymous request keeps the 401, and an authenticated non-staff identity keeps the 403.
            if (staffUser.Identity?.IsAuthenticated != true && ExecutiveOverviewEntryPages.Contains(context.Request.Path.Value ?? ""))
            {
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = ExecutiveOverviewSignIn;
                return;
            }
            // A signed-in non-staff browser on a console page gets a readable access-denied page with its own issuer
            // subject and a non-secret reason code, so the owner can provision by subject (never by email). No token,
            // claim value other than the user's own subject, or configuration value is shown. Data and assets keep JSON.
            if (staffUser.Identity?.IsAuthenticated == true && staffAuth is not null
                && ExecutiveOverviewEntryPages.Contains(context.Request.Path.Value ?? ""))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.WriteAsync(ExecutiveAccessDeniedPage(staffUser, StaffDenialReason(staffUser, staffAuth)));
                return;
            }
            context.Response.StatusCode = staffUser.Identity?.IsAuthenticated == true ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "The Executive overview requires an authorized staff identity." });
            return;
        }
        // T02 internal Academy assessment console: static files with no data, served only while the internal workspace is configured
        // (every API call it makes is authorized below and by the controllers).
        if (staffCreativeReadinessEnabled && staffCreativePreparationEnabled && internalAssessmentWorkspace is not null
            && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && InternalAcademyConsolePaths.Contains(context.Request.Path.Value ?? ""))
        {
            await next();
            return;
        }
        // T02 internal Academy assessment: opened by method/path/config AND an authenticated, authorized principal, decided here
        // (this gate runs before the authentication middleware, so it authenticates the request itself).
        var internalRoute = staffCreativeReadinessEnabled && staffCreativePreparationEnabled && internalAssessmentWorkspace is { } internalId
            ? InternalAcademyRouteKind(context.Request.Method, context.Request.Path.Value ?? "", internalId) : InternalAcademyRoute.None;
        if (internalRoute != InternalAcademyRoute.None)
        {
            var auth = context.RequestServices.GetService(typeof(Bliss.Api.Security.BlissAuthenticationOptions)) as Bliss.Api.Security.BlissAuthenticationOptions;
            var result = await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.AuthenticateAsync(context);
            var user = result.Succeeded ? result.Principal! : new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
            if (auth is not null && InternalAcademyPrincipalAllowed(user, auth, internalRoute, internalAssessmentWorkspace!.Value))
            {
                context.User = user;
                await next();
                return;
            }
            context.Response.StatusCode = user.Identity?.IsAuthenticated == true ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Internal Academy assessment requires an authorized staff or assigned reviewer identity." });
            return;
        }

        // Public corporate pages that only the official corporate site publishes. Links on shared pages are rewritten
        // client-side (launch-navigation.js), but a direct or bookmarked visit to the application host would answer 503.
        // Send it to the same page on the fixed corporate origin: GET/HEAD only, exact paths, query preserved, never to
        // the Railway host and never for a page this gate serves (that check above runs first).
        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && CorporateOnlyPages.Contains(context.Request.Path.Value ?? ""))
        {
            context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
            context.Response.Headers.Location = CorporateOrigin + context.Request.Path.Value + context.Request.QueryString.Value;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new
        {
            status = "Unavailable",
            mode = releaseMode,
            operational = false,
            error = "This service is limited to advertiser registration. Other operations remain unavailable."
        });
    }
}
