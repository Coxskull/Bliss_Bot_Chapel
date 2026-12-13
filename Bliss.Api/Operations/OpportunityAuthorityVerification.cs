using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

/// <summary>
/// AGM-015 T02: NON-AUTHORIZING preview of a proposed audited verification workflow for an advertiser commercial
/// opportunity. Today no application path sets <c>AdvertiserOpportunity.AuthorityStatus = "VERIFIED"</c> (only seeders or
/// direct data entry do), while quotes, matches, budget links and proposals all require it. This evaluator reports which
/// proposed verification criteria an EXISTING opportunity would meet, using existing records only. It never writes: no
/// authority change, no audit event, no quote, offer, order, payment or link. Readiness is never "VERIFIED"; the best
/// possible outcome is <see cref="EligiblePendingPolicy"/>, because the owner has not yet decided the verification policy
/// (<see cref="MissingPolicyDecisions"/>).
///
/// The proposed criteria mirror the existing creator channel verification (CreatorOperatorReviewController.VerifyChannel):
/// a human reviewer independent of the applicant, current customer consent, explicit provenance, and a compare-and-set at
/// the write boundary. That write is NOT implemented here.
/// </summary>
public static class OpportunityAuthorityVerification
{
    public const string Schema = "alpha.opportunity-authority-verification-preview/v1";
    public const string Pass = "PASS", Fail = "FAIL", NotProvided = "NOT_PROVIDED", PolicyUndecided = "POLICY_UNDECIDED", Info = "INFO";
    public const string NotEligible = "NOT_ELIGIBLE", Incomplete = "INCOMPLETE", EligiblePendingPolicy = "ELIGIBLE_PENDING_POLICY",
        AlreadyVerified = "ALREADY_VERIFIED";

    /// <summary>Proposed provenance kinds. A proposal only: accepting any of them is an owner policy decision.</summary>
    public static readonly IReadOnlyList<string> ProposedProvenanceKinds =
        ["SIGNED_INSERTION_ORDER", "ADVERTISER_WRITTEN_AUTHORIZATION", "ADVERTISER_PLATFORM_ACCOUNT_RECORD"];

    /// <summary>Owner decisions the workflow needs before any VERIFIED write could be built or enabled.</summary>
    public static readonly IReadOnlyList<string> MissingPolicyDecisions =
    [
        "WHO_MAY_VERIFY: which staff role(s) and allowlist may record an advertiser opportunity verification",
        "TWO_PERSON_RULE: whether a second, different reviewer must confirm before the status changes",
        "ACCEPTED_PROVENANCE: which evidence documents count, where they are kept, and how their digest is recorded",
        "EXPIRY: whether verification lapses after a period and must be re-reviewed",
        "REVOCATION_EFFECT: what happens to existing links, quotes and proposals when consent or provenance is revoked",
        "STORAGE: whether the decision is an append-only audit event (existing store, no schema) that readers consult, or a compare-and-set of the existing AuthorityStatus column with an audit event"
    ];

    public sealed record Check(string Id, string Result, string Detail);

    public sealed record Preview(string Schema, Guid AdvertiserId, Guid OpportunityId, string CurrentAuthority, string Readiness,
        IReadOnlyList<Check> Checks, IReadOnlyList<string> MissingPolicyDecisions, string AuthorityChange, string QuoteIssuance);

    public static bool Digest(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Market(string? value) => value is { Length: 2 } && value.All(c => c is >= 'A' and <= 'Z');

    /// <summary>
    /// Evaluates one existing opportunity of the given advertiser. Returns null when the opportunity does not exist for that
    /// advertiser. Read-only (no tracking, no writes).
    /// </summary>
    public static async Task<Preview?> EvaluateAsync(BlissDbContext db, Guid advertiserId, Guid opportunityId, string reviewerSubject,
        string? provenanceKind, string? provenanceSha256, CancellationToken ct)
    {
        if (advertiserId == Guid.Empty || opportunityId == Guid.Empty) return null;
        var o = await db.AdvertiserOpportunities.AsNoTracking()
            .Where(x => x.Id == opportunityId && x.AdvertiserProgram.AdvertiserId == advertiserId)
            .Select(x => new { x.AuthorityStatus, x.Status, ProgramStatus = x.AdvertiserProgram.Status, x.MarketCountryCode, x.ExternalOpportunityId })
            .SingleOrDefaultAsync(ct);
        if (o is null) return null;

        var checks = new List<Check>();
        checks.Add(o.AuthorityStatus switch
        {
            "UNVERIFIED" => new Check("AUTHORITY_CANDIDATE", Pass, "Currently UNVERIFIED; a candidate for review."),
            "VERIFIED" => new Check("AUTHORITY_CANDIDATE", Fail, "ALREADY_VERIFIED: nothing to review."),
            "SYNTHETIC_FIXTURE" => new Check("AUTHORITY_CANDIDATE", Fail, "SYNTHETIC_FIXTURE records can never be verified."),
            _ => new Check("AUTHORITY_CANDIDATE", Fail, "Unknown authority status.")
        });
        // The customer's own campaign draft is created as a DRAFT program with a DRAFT opportunity and must stay so; the
        // verified opportunity must be a separate commercial record.
        checks.Add(o.Status == "ACTIVE" && o.ProgramStatus == "ACTIVE"
            ? new Check("SEPARATE_FROM_CUSTOMER_DRAFT", Pass, "Opportunity and program are ACTIVE commercial records, not a customer draft.")
            : new Check("SEPARATE_FROM_CUSTOMER_DRAFT", Fail, "Opportunity or program is not ACTIVE (customer drafts stay DRAFT/UNVERIFIED)."));
        checks.Add(Market(o.MarketCountryCode)
            ? new Check("MARKET_DECLARED", Pass, "Market country recorded.")
            : new Check("MARKET_DECLARED", Fail, "No valid two-letter market country recorded."));
        checks.Add(await StarterServiceOffer.ActiveMember(db, advertiserId, null, ct)
            ? new Check("ADVERTISER_CONSENT_CURRENT", Pass, "At least one ACTIVE advertiser member with the current privacy and terms consent.")
            : new Check("ADVERTISER_CONSENT_CURRENT", Fail, "No ACTIVE advertiser member with the current privacy and terms consent."));
        var reviewerIsMember = !string.IsNullOrWhiteSpace(reviewerSubject) && await db.AdvertiserAccountMemberships.AsNoTracking()
            .AnyAsync(m => m.AdvertiserId == advertiserId && m.Subject == reviewerSubject, ct);
        checks.Add(string.IsNullOrWhiteSpace(reviewerSubject) || reviewerIsMember
            ? new Check("INDEPENDENT_REVIEWER", Fail, "The reviewer must be a signed-in staff subject with no membership in this advertiser.")
            : new Check("INDEPENDENT_REVIEWER", Pass, "The reviewer has no membership in this advertiser."));
        if (provenanceKind is null && provenanceSha256 is null)
            checks.Add(new Check("PROVENANCE_EVIDENCE", NotProvided, "No provenance reference supplied."));
        else if (provenanceKind is not null && ProposedProvenanceKinds.Contains(provenanceKind) && Digest(provenanceSha256))
            checks.Add(new Check("PROVENANCE_EVIDENCE", Pass,
                "Reference is well formed. UNVERIFIED: the document itself is not inspected or stored by this preview."));
        else
            checks.Add(new Check("PROVENANCE_EVIDENCE", Fail, "Provenance needs a proposed kind and a lowercase 64-hex SHA-256 digest."));
        checks.Add(new Check("EXTERNAL_REFERENCE", Info, string.IsNullOrWhiteSpace(o.ExternalOpportunityId)
            ? "No external opportunity id. Informational only."
            : "External opportunity id present. Informational only: an identifier is not authority."));
        checks.Add(new Check("SECOND_REVIEWER", PolicyUndecided, "Two-person rule not yet decided by the owner."));
        checks.Add(new Check("REVOCATION_AND_EXPIRY", PolicyUndecided, "Revocation effect and expiry not yet decided by the owner."));

        var readiness = o.AuthorityStatus == "VERIFIED" ? AlreadyVerified
            : checks.Any(c => c.Result == Fail) ? NotEligible
            : checks.Any(c => c.Result == NotProvided) ? Incomplete
            : EligiblePendingPolicy;
        return new Preview(Schema, advertiserId, opportunityId, o.AuthorityStatus, readiness, checks, MissingPolicyDecisions,
            AuthorityChange: "NONE", QuoteIssuance: "UNCHANGED");
    }
}
