using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Bliss.Domain.Scouting;

/// <summary>One reviewed dimension: SUPPORTED / UNSUPPORTED / UNKNOWN / NOT_ASSESSED, with a reason.</summary>
public sealed record HeldReviewDimension(string Status, string Reason, string? EvidenceRef = null);

/// <summary>
/// A separate human review decision on one evaluated held candidate. It records judgement
/// only: no decision value grants contact, dispatch, registration, pricing or spend, and the
/// candidate stays HELD / DO_NOT_CONTACT whatever the decision.
/// </summary>
public sealed record HeldReviewDecision(
    string ReviewId,
    string ManifestSha256,
    string PairingId,
    string AdvertiserId,
    string CreatorId,
    string EvaluationDigest,
    string ReviewerKind,
    string ReviewerRef,
    string Decision,
    DateTimeOffset DecidedAt,
    HeldReviewDimension Geography,
    HeldReviewDimension Category,
    HeldReviewDimension Audience,
    HeldReviewDimension Sponsorship,
    HeldReviewDimension Brand,
    HeldReviewDimension Inventory,
    HeldReviewDimension Relationship);

/// <summary>A persisted evaluation and the SHA-256 of its stored JSON (verified on every read).</summary>
public sealed record StoredEvaluation(HeldPairEvaluation Evaluation, string Digest);

public static class HeldReviewRules
{
    public const string HumanReviewer = "HUMAN";

    public static readonly IReadOnlySet<string> Decisions = new HashSet<string>(StringComparer.Ordinal)
    {
        "KEEP_HELD", "REJECT_FROM_POOL", "NEEDS_MORE_EVIDENCE",
    };

    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal)
    {
        "SUPPORTED", "UNSUPPORTED", "UNKNOWN", "NOT_ASSESSED",
    };

    private static readonly Regex ReviewIdPattern = new("^rev-[0-9a-z][0-9a-z-]{6,62}$", RegexOptions.CultureInvariant);
    private static readonly Regex ReviewerRefPattern = new("^[A-Za-z0-9._:-]{2,128}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Validates the decision against the STORED evaluated candidate it claims to review (never a
    /// fresh evaluation): the whole (manifest, pairing, advertiser, creator, evaluation digest)
    /// must equal the saved evaluation. Fails closed.
    /// </summary>
    public static void Validate(HeldReviewDecision d, IReadOnlyList<StoredEvaluation> stored, string expectedManifestSha256)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (!ReviewIdPattern.IsMatch(d.ReviewId ?? "")) throw Reject("MALFORMED_IDENTITY", "review id");
        if (d.ManifestSha256 != expectedManifestSha256) throw Reject("MANIFEST_HASH_MISMATCH", d.ReviewId);

        var saved = stored.SingleOrDefault(e => e.Evaluation.PairingId == d.PairingId)
            ?? throw Reject("UNKNOWN_REFERENCE", $"{d.ReviewId} pairing");
        var candidate = saved.Evaluation;
        if (candidate.AdvertiserId != d.AdvertiserId || candidate.CreatorId != d.CreatorId)
            throw Reject("REVIEW_BINDING_MISMATCH", d.ReviewId);
        if (saved.Digest != d.EvaluationDigest) throw Reject("STALE_EVALUATION", d.ReviewId);

        // Agent relays are not human review.
        if (d.ReviewerKind != HumanReviewer) throw Reject("AGENT_REVIEW_NOT_ACCEPTED", d.ReviewId);
        // A pseudonymous reference only; never contact details.
        if (!ReviewerRefPattern.IsMatch(d.ReviewerRef ?? "")) throw Reject("MALFORMED_RECORD", $"{d.ReviewId} reviewer ref");
        if (!Decisions.Contains(d.Decision ?? "")) throw Reject("UNKNOWN_AUTHORITY", $"{d.ReviewId} decision {d.Decision}");
        if (d.DecidedAt == default || d.DecidedAt.Offset != TimeSpan.Zero || d.DecidedAt.Ticks % TimeSpan.TicksPerSecond != 0)
            throw Reject("MALFORMED_RECORD", $"{d.ReviewId} decidedAt must be UTC, whole seconds");

        foreach (var (name, dim) in Dimensions(d))
        {
            if (dim is null || !Statuses.Contains(dim.Status ?? "")) throw Reject("UNKNOWN_AUTHORITY", $"{d.ReviewId} {name} status");
            if (string.IsNullOrWhiteSpace(dim.Reason) || dim.Reason.Length > 500 || dim.Reason.Trim() != dim.Reason)
                throw Reject("MALFORMED_RECORD", $"{d.ReviewId} {name} reason");
            if (dim.Status == "SUPPORTED" && string.IsNullOrWhiteSpace(dim.EvidenceRef))
                throw Reject("MISSING_EVIDENCE", $"{d.ReviewId} {name} supported without evidence");
        }

        // Listener geography is unknown for the whole pool; a reviewer cannot assert it here.
        if (d.Audience.Status != "UNKNOWN") throw Reject("UNSUPPORTED_AUDIENCE_CLAIM", d.ReviewId);
        // Same-city is publisher location only, and only for a source-verified candidate.
        if (d.Geography.Status == "SUPPORTED" && candidate.Finding.ReviewStatus != "GEOGRAPHIC_CANDIDATE_REVIEW_ONLY")
            throw Reject("UNSUPPORTED_GEOGRAPHY_CLAIM", d.ReviewId);
        // Format alone does not establish sponsorship.
        if (d.Sponsorship.Status == "SUPPORTED" && d.Sponsorship.EvidenceRef!.StartsWith("format:", StringComparison.Ordinal))
            throw Reject("SPONSORSHIP_FORMAT_ONLY", d.ReviewId);
        // No inventory or advertiser-creator relationship evidence exists in the held pool.
        if (d.Inventory.Status == "SUPPORTED") throw Reject("UNSUPPORTED_INVENTORY_CLAIM", d.ReviewId);
        if (d.Relationship.Status == "SUPPORTED") throw Reject("UNSUPPORTED_RELATIONSHIP_CLAIM", d.ReviewId);
        // A flagged candidate cannot have its brand suitability cleared by this record.
        if (candidate.SuitabilityFlags.Count > 0 && d.Brand.Status == "SUPPORTED")
            throw Reject("SUITABILITY_MISMATCH", d.ReviewId);
    }

    /// <summary>Order-stable payload fingerprint used to tell an identical retry from a conflict.</summary>
    public static string Fingerprint(HeldReviewDecision d)
    {
        // Serialize typed fields, not a delimiter-joined string: free text may contain
        // pipes or newlines, and null evidence must differ from an empty evidence string.
        var canonical = System.Text.Json.JsonSerializer.Serialize(d with { DecidedAt = d.DecidedAt.ToUniversalTime() });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static IEnumerable<(string Name, HeldReviewDimension Dimension)> Dimensions(HeldReviewDecision d) =>
    [
        ("geography", d.Geography), ("category", d.Category), ("audience", d.Audience), ("sponsorship", d.Sponsorship),
        ("brand", d.Brand), ("inventory", d.Inventory), ("relationship", d.Relationship),
    ];

    private static HeldPoolRejectedException Reject(string code, string detail) => new(code, detail);
}
