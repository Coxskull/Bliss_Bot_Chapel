using System.Data;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Bliss.Api.Operations;

/// <summary>
/// AGM-015 T02: NON-AUTHORIZING preview of a proposed audited verification workflow for an advertiser commercial
/// opportunity. Today no application path sets <c>AdvertiserOpportunity.AuthorityStatus = "VERIFIED"</c> (only seeders or
/// direct data entry do), while quotes, matches, budget links and proposals all require it. This evaluator reports, for one
/// EXISTING opportunity, which structural preconditions hold and which requirements are NOT ESTABLISHED, using existing
/// records only. It never writes: no authority change, no audit event, no quote, offer, order, payment or link.
///
/// It never claims eligibility. While any requirement is not established or any owner policy is undecided (which is always
/// the case today), readiness is at best <see cref="NotEstablished"/>; there is no "complete" or "verified" outcome.
/// Specifically:
/// - Baseline account consent (privacy/terms on registration) is reported as such and is NOT commercial authorization;
///   opportunity-specific commercial scope consent is NOT_ESTABLISHED (no such record exists).
/// - A caller-supplied provenance digest is checked for FORMAT only; provenance evidence itself is NOT_ESTABLISHED.
/// - The reviewer check is a limited membership-conflict check, not proof of an independent evidence review.
/// - Revocation is NOT_ESTABLISHED: only budget links re-validate at read time; other commercial readers do not consult a
///   revocation, so an authorizing workflow would first need every relevant reader to honour it.
/// - Advertiser authority is evaluated separately from downstream creator, match and rate readiness, which is not evaluated.
/// - All reads must run in one REPEATABLE READ (or SERIALIZABLE) transaction; otherwise the snapshot is reported UNAVAILABLE
///   and readiness is BLOCKED, so a mixed read can never look current.
/// </summary>
public static class OpportunityAuthorityVerification
{
    public const string Schema = "alpha.opportunity-authority-verification-preview/v2";
    public const string DraftProgramMarker = "alpha:customer-campaign-draft:v1";

    public const string Pass = "PASS", Fail = "FAIL", NotProvided = "NOT_PROVIDED", Unavailable = "UNAVAILABLE",
        NotEstablishedResult = "NOT_ESTABLISHED", PolicyUndecided = "POLICY_UNDECIDED", Info = "INFO";

    public const string Blocked = "BLOCKED", Incomplete = "INCOMPLETE", NotEstablished = "NOT_ESTABLISHED";

    /// <summary>Proposed provenance kinds. A proposal only: accepting any of them is an owner policy decision.</summary>
    public static readonly IReadOnlyList<string> ProposedProvenanceKinds =
        ["SIGNED_INSERTION_ORDER", "ADVERTISER_WRITTEN_AUTHORIZATION", "ADVERTISER_PLATFORM_ACCOUNT_RECORD"];

    /// <summary>Owner decisions the workflow needs before any VERIFIED write could be built or enabled.</summary>
    public static readonly IReadOnlyList<string> MissingPolicyDecisions =
    [
        "AUTHORIZING_WORKFLOW_PERMITTED: whether any application path may record advertiser opportunity authority at all",
        "WHO_MAY_VERIFY: which staff role(s) and allowlist may submit and which may independently review",
        "TWO_PERSON_RULE: whether a second, different reviewer must confirm",
        "COMMERCIAL_CONSENT: the exact consent purpose, scope, version and capture point for opportunity-specific commercial authorization",
        "ACCEPTED_PROVENANCE: which source documents count, how the source is authenticated, where they are kept and how integrity is proven",
        "FRESHNESS_AND_EXPIRY: whether verification and its evidence lapse and must be re-reviewed",
        "REVOCATION_EFFECT: what revocation does to links, quotes, matches, proposals and reconsideration, and the requirement that every such reader honours it",
        "STORAGE_AND_RETENTION: append-only audit event consulted by readers, or compare-and-set of the existing AuthorityStatus column with an audit event; retention and access"
    ];

    public sealed record Check(string Id, string Result, string Detail);

    /// <param name="StoredAuthorityStatus">The stored status as read in <paramref name="Snapshot"/>: an observation, never readiness.</param>
    public sealed record Preview(string Schema, Guid AdvertiserId, Guid OpportunityId, string StoredAuthorityStatus, string Readiness,
        string Snapshot, IReadOnlyList<Check> Checks, IReadOnlyList<string> MissingPolicyDecisions, string DownstreamReadiness,
        string AuthorityChange, string QuoteIssuance);

    public static bool Digest(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Market(string? value) => value is { Length: 2 } && value.All(c => c is >= 'A' and <= 'Z');

    /// <summary>
    /// The readiness implied by a set of checks alone. FAIL or UNAVAILABLE blocks first (an already VERIFIED opportunity is a
    /// FAIL on AUTHORITY_CANDIDATE); a missing input is incomplete; anything not established or policy-undecided is
    /// NOT_ESTABLISHED. The stored authority status is reported separately and never decides readiness. No combination
    /// yields eligibility.
    /// </summary>
    public static string ReadinessOf(IReadOnlyList<Check> checks) =>
        checks.Any(c => c.Result is Fail or Unavailable) ? Blocked
        : checks.Any(c => c.Result == NotProvided) ? Incomplete
        : NotEstablished;

    /// <summary>
    /// Evaluates one existing opportunity of the given advertiser. Returns null when the opportunity does not exist for that
    /// advertiser (callers answer with a non-disclosing 404). Read-only (no tracking, no writes). Call inside a REPEATABLE
    /// READ or SERIALIZABLE transaction for a coherent snapshot.
    /// </summary>
    public static async Task<Preview?> EvaluateAsync(BlissDbContext db, Guid advertiserId, Guid opportunityId, string reviewerSubject,
        string? provenanceKind, string? provenanceSha256, CancellationToken ct)
    {
        if (advertiserId == Guid.Empty || opportunityId == Guid.Empty) return null;
        var snapshot = SnapshotOf(db);
        var o = await db.AdvertiserOpportunities.AsNoTracking()
            .Where(x => x.Id == opportunityId && x.AdvertiserProgram.AdvertiserId == advertiserId)
            .Select(x => new { x.AuthorityStatus, x.Status, ProgramStatus = x.AdvertiserProgram.Status,
                x.AdvertiserProgram.ExternalProgramId, x.MarketCountryCode, x.ExternalOpportunityId })
            .SingleOrDefaultAsync(ct);
        if (o is null) return null;

        var checks = new List<Check>
        {
            snapshot == "COHERENT"
                ? new Check("COHERENT_SNAPSHOT", Pass, "All reads in one repeatable-read or serializable transaction.")
                : new Check("COHERENT_SNAPSHOT", Unavailable, "Not read in one repeatable-read or serializable transaction; the result may mix states and is not current."),
            o.AuthorityStatus switch
            {
                "UNVERIFIED" => new Check("AUTHORITY_CANDIDATE", Pass, "Currently UNVERIFIED."),
                "VERIFIED" => new Check("AUTHORITY_CANDIDATE", Fail, "ALREADY_VERIFIED: nothing to review."),
                "SYNTHETIC_FIXTURE" => new Check("AUTHORITY_CANDIDATE", Fail, "SYNTHETIC_FIXTURE records can never be verified."),
                _ => new Check("AUTHORITY_CANDIDATE", Fail, "Unknown authority status.")
            },
            // The customer's own campaign draft lives under the reserved draft program identity and stays DRAFT/UNVERIFIED.
            o.ExternalProgramId == DraftProgramMarker
                ? new Check("NOT_RESERVED_CUSTOMER_DRAFT_PROGRAM", Fail, "The program is the reserved customer campaign draft identity.")
                : new Check("NOT_RESERVED_CUSTOMER_DRAFT_PROGRAM", Pass, "The program is not the reserved customer campaign draft identity."),
            o.Status == "ACTIVE" && o.ProgramStatus == "ACTIVE"
                ? new Check("ACTIVE_COMMERCIAL_STATUS", Pass, "Opportunity and program are ACTIVE. Status alone does not prove separation from a draft.")
                : new Check("ACTIVE_COMMERCIAL_STATUS", Fail, "Opportunity or program is not ACTIVE."),
            await DraftLineageAsync(db, advertiserId, opportunityId, ct),
            Market(o.MarketCountryCode)
                ? new Check("MARKET_DECLARED", Pass, "Market country recorded.")
                : new Check("MARKET_DECLARED", Fail, "No valid two-letter market country recorded."),
            await StarterServiceOffer.ActiveMember(db, advertiserId, null, ct)
                ? new Check("BASELINE_ACCOUNT_CONSENT", Pass, "An ACTIVE advertiser member holds the current registration privacy/terms consent. Baseline account consent only: NOT commercial authorization.")
                : new Check("BASELINE_ACCOUNT_CONSENT", Fail, "No ACTIVE advertiser member with the current registration privacy/terms consent."),
            new Check("COMMERCIAL_SCOPE_CONSENT", NotEstablishedResult, "No opportunity-specific commercial authorization record exists; purpose, scope and version are undecided."),
        };

        var conflict = string.IsNullOrWhiteSpace(reviewerSubject) || await db.AdvertiserAccountMemberships.AsNoTracking()
            .AnyAsync(m => m.AdvertiserId == advertiserId && m.Subject == reviewerSubject, ct);
        checks.Add(conflict
            ? new Check("REVIEWER_MEMBERSHIP_CONFLICT", Fail, "The reviewer is missing or holds a membership in this advertiser.")
            : new Check("REVIEWER_MEMBERSHIP_CONFLICT", Pass, "Limited check: the reviewer holds no membership in this advertiser. Not proof of independent evidence review."));
        checks.Add(new Check("INDEPENDENT_EVIDENCE_REVIEW", NotEstablishedResult, "No reviewed evidence snapshot exists; reviewer independence from the evidence is not established."));
        checks.Add(new Check("SECOND_REVIEWER", PolicyUndecided, "Two-person rule not decided by the owner."));

        if (provenanceKind is null && provenanceSha256 is null)
            checks.Add(new Check("PROVENANCE_REFERENCE_FORMAT", NotProvided, "No provenance reference supplied."));
        else if (provenanceKind is not null && ProposedProvenanceKinds.Contains(provenanceKind) && Digest(provenanceSha256))
            checks.Add(new Check("PROVENANCE_REFERENCE_FORMAT", Pass, "Format only: a proposed kind and a lowercase 64-hex digest. The document is not inspected."));
        else
            checks.Add(new Check("PROVENANCE_REFERENCE_FORMAT", Fail, "Needs a proposed kind and a lowercase 64-hex SHA-256 digest."));
        checks.Add(new Check("PROVENANCE_EVIDENCE", NotEstablishedResult, "UNVERIFIED: no authenticated source, integrity proof or binding to this opportunity exists."));
        checks.Add(new Check("REVOCATION_HONOURED_BY_READERS", NotEstablishedResult,
            "Only budget links re-validate at read time; quote, match, proposal and reconsideration readers do not consult a revocation."));
        checks.Add(new Check("FRESHNESS_AND_EXPIRY", PolicyUndecided, "Freshness and expiry not decided by the owner."));
        checks.Add(new Check("EXTERNAL_REFERENCE", Info, string.IsNullOrWhiteSpace(o.ExternalOpportunityId)
            ? "No external opportunity id."
            : "External opportunity id present. An identifier is not authority or provenance."));

        return new Preview(Schema, advertiserId, opportunityId, o.AuthorityStatus, ReadinessOf(checks), snapshot,
            checks, MissingPolicyDecisions,
            DownstreamReadiness: "NOT_EVALUATED: creator authority, approved match and evidence-backed rate are separate requirements",
            AuthorityChange: "NONE", QuoteIssuance: "UNCHANGED");
    }

    private static string SnapshotOf(BlissDbContext db)
    {
        if (!db.Database.IsRelational()) return "NON_TRANSACTIONAL";
        var tx = db.Database.CurrentTransaction?.GetDbTransaction();
        return tx?.IsolationLevel is IsolationLevel.RepeatableRead or IsolationLevel.Serializable or IsolationLevel.Snapshot
            ? "COHERENT" : "NON_TRANSACTIONAL";
    }

    // Draft lineage per existing rules: a customer budget statement is stated on the customer's own draft scope, and a link
    // target may never be that scope. An opportunity named as any statement's source scope is draft lineage. Only PostgreSQL
    // holds the statement store; elsewhere, or without the store, the lineage cannot be checked and the result fails closed.
    private static async Task<Check> DraftLineageAsync(BlissDbContext db, Guid advertiserId, Guid opportunityId, CancellationToken ct)
    {
        const string Id = "NO_CUSTOMER_DRAFT_LINEAGE";
        if (db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
            return new Check(Id, Unavailable, "Draft lineage can only be checked against the PostgreSQL budget statement store.");
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) await db.Database.OpenConnectionAsync(ct);
        var tx = db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction;
        await using (var present = new NpgsqlCommand("SELECT to_regclass('commercial.customer_budget_statements') IS NOT NULL", connection, tx))
            if (await present.ExecuteScalarAsync(ct) is not true)
                return new Check(Id, Unavailable, "The budget statement store is absent; absence of the store is not evidence that no draft lineage exists.");
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM commercial.customer_budget_statements WHERE advertiser_id = @a AND advertiser_opportunity_id = @o)",
            connection, tx);
        command.Parameters.AddWithValue("a", advertiserId);
        command.Parameters.AddWithValue("o", opportunityId);
        return await command.ExecuteScalarAsync(ct) is true
            ? new Check(Id, Fail, "A customer budget statement names this opportunity as its own draft scope.")
            : new Check(Id, Pass, "No customer budget statement names this opportunity as a draft scope.");
    }
}
