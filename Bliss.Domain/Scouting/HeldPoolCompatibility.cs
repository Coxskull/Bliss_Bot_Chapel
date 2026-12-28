using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Bliss.Domain.Scouting;

/// <summary>
/// A held-only research advertiser read back from storage. Research evidence, not a
/// registered marketplace advertiser: it carries no account, consent or contact authority.
/// </summary>
public sealed record HeldAdvertiserRecord(
    string CanonicalId,
    string Name,
    string CountryCode,
    string City,
    string EntityUrl,
    string EntitySha256,
    string VerificationStatus,
    string CommercialQualification,
    bool MayContact);

/// <summary>
/// A held-only research creator. Publisher location is NOT audience geography;
/// <see cref="AudienceGeography"/> must stay UNKNOWN until audience evidence exists.
/// </summary>
public sealed record HeldCreatorRecord(
    string CanonicalId,
    string Title,
    string Language,
    string PublisherCountryCode,
    string PublisherCity,
    string CanonicalRssUrl,
    string ProvenanceStatus,
    string AudienceGeography,
    string Qualification,
    bool MayContact,
    IReadOnlyList<string> SuitabilityFlags);

public sealed record HeldPairingRecord(
    string PairingId,
    string AdvertiserId,
    string CreatorId,
    string TopicFit,
    int TopicScore,
    string SuitabilityDecision,
    IReadOnlyList<string> SuitabilityFlags,
    string Status,
    bool MayDispatch);

public sealed record HeldPool(
    string ManifestSha256,
    IReadOnlyList<HeldAdvertiserRecord> Advertisers,
    IReadOnlyList<HeldCreatorRecord> Creators,
    IReadOnlyList<HeldPairingRecord> Pairings);

public sealed record HeldPairEvaluation(
    string PairingId,
    string AdvertiserId,
    string CreatorId,
    ScoutCompatibilityFinding Finding,
    string TopicFit,
    int TopicScore,
    string SuitabilityDecision,
    IReadOnlyList<string> SuitabilityFlags,
    string AudienceGeography,
    string CreatorProvenance,
    IReadOnlyList<string> ReasonCodes,
    IReadOnlyList<string> EvidenceRefs,
    string Status,
    bool ContactPermitted,
    bool DispatchPermitted,
    bool RegistrationPermitted,
    bool SpendPermitted,
    bool PricingPermitted);

/// <summary>ID-free receipt facts for independent review (bridge 8125043210 item 3).</summary>
public sealed record HeldPoolSummary(
    IReadOnlyDictionary<string, int> IdentitiesByNamespace,
    int UniqueCanonicalIds,
    int UniqueProjectedIds,
    int SourcePairs,
    int ReloadedPairs,
    bool SourcePairMappingEqualAfterReload,
    int Evaluations,
    int SuitabilityHolds,
    int ExtractOnlyEvaluations,
    int CommercialOrContactPermitted,
    int DistinctCanonicalFeeds,
    int CrossNamespaceFeedCollisions);

public sealed class HeldPoolRejectedException(string code, string detail)
    : InvalidOperationException($"{code}: {detail}")
{
    public string Code { get; } = code;
}

/// <summary>
/// Offline, held-only evaluation of an accepted advertiser x creator research pool through
/// <see cref="ScoutCompatibilityReview"/>. Fails closed on any malformed, duplicate,
/// out-of-market or unauthorised input. It never prices, contacts, registers, dispatches
/// or spends, and its output is review evidence only.
/// </summary>
public static class HeldPoolCompatibility
{
    /// <summary>AGM-STEP1-CLOSURE-004 accepted final manifest (bridge 8124903528).</summary>
    public const string AcceptedManifestSha256 = "223467e6ffc4aee1df82caa9ed2c6cf22c535dd046285d98161ca4e2e1aa76f1";

    /// <summary>CEO exception 8124852502: RSS-derived fields summary-only, not fingerprinted.</summary>
    public static readonly IReadOnlySet<string> ExtractOnlyCreatorIds = new HashSet<string>(StringComparer.Ordinal)
    {
        "rss:https://feeds.ivoox.com/feed_fg_f11453300_filtro_1.xml",
    };

    public const int ExpectedAdvertisers = 10;
    public const int ExpectedCreators = 10;
    public const int ExpectedPairings = ExpectedAdvertisers * ExpectedCreators;
    public const string MarketCountry = "ES";
    public const string MarketCity = "Madrid";
    public const string HeldStatus = "HELD_PRELIMINARY_NOT_COMMERCIAL_MATCH";
    public const string AudienceUnknown = "UNKNOWN";
    public const string Fingerprinted = "FINGERPRINTED";
    public const string ExtractOnly = "EXTRACT_ONLY_NOT_FINGERPRINTED";
    public const string SuitabilityHold = "HOLD_PENDING_SUITABILITY_REVIEW";
    public const string SuitabilityNoFlag = "NO_FLAG_RAISED_PENDING_G4";

    public static readonly IReadOnlySet<string> KnownSuitabilityFlags = new HashSet<string>(StringComparer.Ordinal)
    {
        "BRAND_OWNED_MARKETING_CHANNEL", "COMMUNITY_RADIO_REVIEW", "NEWS_ADJACENCY",
        "NEWS_AND_POLITICAL_TALK_ADJACENCY", "PUBLISHER_CONCENTRATION_CADENA_SER", "TRUE_CRIME_CONTENT",
    };

    private static readonly IReadOnlyDictionary<string, int> TopicScores = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["FOOD"] = 2, ["ADJACENT"] = 1, ["GENERAL"] = 0,
    };

    private static readonly Regex AdvertiserId = new("^overture:place:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.CultureInvariant);
    private static readonly Regex CreatorId = new("^(podcastindex:feed:[1-9][0-9]{0,9}|rss:https://[^\\s#]{4,2000})$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Hex = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex PairingIdHex = new("^[0-9a-f]{16}$", RegexOptions.CultureInvariant);

    /// <summary>Stable pairing id: first 16 hex of sha256("advertiser|creator").</summary>
    public static string PairingId(string advertiserId, string creatorId) =>
        Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"{advertiserId}|{creatorId}")))[..16];

    public static IReadOnlyList<HeldPairEvaluation> EvaluateAll(HeldPool pool, string expectedManifestSha256)
    {
        Validate(pool, expectedManifestSha256);
        var advertisers = pool.Advertisers.ToDictionary(a => a.CanonicalId, StringComparer.Ordinal);
        var creators = pool.Creators.ToDictionary(c => c.CanonicalId, StringComparer.Ordinal);
        var results = new List<HeldPairEvaluation>(pool.Pairings.Count);
        foreach (var pairing in pool.Pairings.OrderBy(p => p.PairingId, StringComparer.Ordinal))
            results.Add(Evaluate(pool.ManifestSha256, pairing, advertisers[pairing.AdvertiserId], creators[pairing.CreatorId]));
        return results;
    }

    public static void Validate(HeldPool pool, string expectedManifestSha256)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (pool.Advertisers is null || pool.Creators is null || pool.Pairings is null)
            throw Reject("POOL_INCOMPLETE", "advertisers, creators and pairings are required");
        if (!Sha256Hex.IsMatch(expectedManifestSha256 ?? "") || !string.Equals(pool.ManifestSha256, expectedManifestSha256, StringComparison.Ordinal))
            throw Reject("MANIFEST_HASH_MISMATCH", "pool manifest hash does not equal the accepted manifest hash");
        if (pool.Advertisers.Count != ExpectedAdvertisers || pool.Creators.Count != ExpectedCreators || pool.Pairings.Count != ExpectedPairings)
            throw Reject("POOL_SIZE", $"expected {ExpectedAdvertisers}/{ExpectedCreators}/{ExpectedPairings}, got {pool.Advertisers.Count}/{pool.Creators.Count}/{pool.Pairings.Count}");

        var advertiserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in pool.Advertisers)
        {
            if (a is null || !AdvertiserId.IsMatch(a.CanonicalId ?? "")) throw Reject("MALFORMED_IDENTITY", "advertiser canonical id");
            if (!advertiserIds.Add(a.CanonicalId)) throw Reject("DUPLICATE_IDENTITY", a.CanonicalId);
            if (string.IsNullOrWhiteSpace(a.Name) || a.Name.Length > 256 || a.Name.Trim() != a.Name) throw Reject("MALFORMED_RECORD", $"{a.CanonicalId} name");
            if (a.CountryCode != MarketCountry || a.City != MarketCity) throw Reject("WRONG_MARKET", a.CanonicalId);
            if (!IsHttps(a.EntityUrl) || !Sha256Hex.IsMatch(a.EntitySha256 ?? "")) throw Reject("MISSING_EVIDENCE", $"{a.CanonicalId} entity observation");
            if (a.VerificationStatus != "SOURCE_VERIFIED") throw Reject("UNKNOWN_AUTHORITY", $"{a.CanonicalId} verification {a.VerificationStatus}");
            if (a.CommercialQualification != "RESEARCH_CANDIDATE_PENDING_G4") throw Reject("UNKNOWN_AUTHORITY", $"{a.CanonicalId} qualification {a.CommercialQualification}");
            if (a.MayContact) throw Reject("HELD_FLAG_VIOLATION", $"{a.CanonicalId} may_contact");
        }

        var creatorIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var feedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var creatorFlags = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var c in pool.Creators)
        {
            if (c is null || !CreatorId.IsMatch(c.CanonicalId ?? "")) throw Reject("MALFORMED_IDENTITY", "creator canonical id");
            if (!creatorIds.Add(c.CanonicalId)) throw Reject("DUPLICATE_IDENTITY", c.CanonicalId);
            if (advertiserIds.Contains(c.CanonicalId)) throw Reject("DUPLICATE_IDENTITY", "creator equals advertiser");
            if (string.IsNullOrWhiteSpace(c.Title) || c.Title.Length > 256 || c.Title.Trim() != c.Title) throw Reject("MALFORMED_RECORD", $"{c.CanonicalId} title");
            if (c.Language != "es") throw Reject("WRONG_MARKET", $"{c.CanonicalId} language");
            if (c.PublisherCountryCode != MarketCountry || c.PublisherCity != MarketCity) throw Reject("WRONG_MARKET", c.CanonicalId);
            if (!IsHttps(c.CanonicalRssUrl)) throw Reject("MISSING_EVIDENCE", $"{c.CanonicalId} canonical RSS");
            // rss: identities are bound to their full, case-preserved feed URL (review 8126249160).
            if (c.CanonicalId.StartsWith("rss:", StringComparison.Ordinal)
                && !string.Equals(c.CanonicalRssUrl, c.CanonicalId[4..], StringComparison.Ordinal))
                throw Reject("RSS_IDENTITY_MISMATCH", c.CanonicalId);
            // One feed may back only one creator, across all identity namespaces.
            if (!feedUrls.Add(c.CanonicalRssUrl)) throw Reject("DUPLICATE_FEED_URL", c.CanonicalId);
            if (c.AudienceGeography != AudienceUnknown) throw Reject("UNSUPPORTED_AUDIENCE_CLAIM", $"{c.CanonicalId} audience geography must stay UNKNOWN");
            if (c.Qualification != "PASS_HELD_ONLY") throw Reject("UNKNOWN_AUTHORITY", $"{c.CanonicalId} qualification {c.Qualification}");
            var expectedProvenance = ExtractOnlyCreatorIds.Contains(c.CanonicalId) ? ExtractOnly : Fingerprinted;
            if (c.ProvenanceStatus != expectedProvenance) throw Reject("PROVENANCE_MISMATCH", $"{c.CanonicalId} expected {expectedProvenance}");
            if (c.MayContact) throw Reject("HELD_FLAG_VIOLATION", $"{c.CanonicalId} may_contact");
            var flags = NormaliseFlags(c.SuitabilityFlags, c.CanonicalId);
            creatorFlags[c.CanonicalId] = flags;
        }

        var pairingIds = new HashSet<string>(StringComparer.Ordinal);
        var pairs = new HashSet<(string, string)>();
        foreach (var p in pool.Pairings)
        {
            if (p is null || !PairingIdHex.IsMatch(p.PairingId ?? "")) throw Reject("MALFORMED_IDENTITY", "pairing id");
            if (!pairingIds.Add(p.PairingId)) throw Reject("DUPLICATE_PAIRING", p.PairingId);
            if (!advertiserIds.Contains(p.AdvertiserId ?? "") || !creatorFlags.ContainsKey(p.CreatorId ?? ""))
                throw Reject("UNKNOWN_REFERENCE", p.PairingId);
            if (!pairs.Add((p.AdvertiserId!, p.CreatorId!))) throw Reject("DUPLICATE_PAIRING", p.PairingId);
            if (p.PairingId != PairingId(p.AdvertiserId!, p.CreatorId!)) throw Reject("PAIRING_ID_MISMATCH", p.PairingId);
            if (!TopicScores.TryGetValue(p.TopicFit ?? "", out var score) || score != p.TopicScore)
                throw Reject("UNKNOWN_AUTHORITY", $"{p.PairingId} topic {p.TopicFit}/{p.TopicScore}");
            if (p.Status != HeldStatus) throw Reject("HELD_FLAG_VIOLATION", $"{p.PairingId} status {p.Status}");
            if (p.MayDispatch) throw Reject("HELD_FLAG_VIOLATION", $"{p.PairingId} may_dispatch");
            var flags = NormaliseFlags(p.SuitabilityFlags, p.PairingId);
            if (!flags.SequenceEqual(creatorFlags[p.CreatorId!])) throw Reject("SUITABILITY_MISMATCH", p.PairingId);
            var expectedDecision = flags.Length > 0 ? SuitabilityHold : SuitabilityNoFlag;
            if (p.SuitabilityDecision != expectedDecision) throw Reject("SUITABILITY_MISMATCH", $"{p.PairingId} decision {p.SuitabilityDecision}");
        }
        if (pairs.Count != ExpectedPairings) throw Reject("INCOMPLETE_CARTESIAN", $"{pairs.Count} unique pairs");

        // Bounded evaluator IDs must stay one-to-one with the full, case-preserved canonical IDs.
        var projected = pool.Advertisers.Select(a => ProjectAdvertiser(a.CanonicalId))
            .Concat(pool.Creators.Select(c => ProjectCreator(c.CanonicalId))).ToList();
        if (projected.Distinct(StringComparer.Ordinal).Count() != projected.Count) throw Reject("PROJECTION_COLLISION", "bounded evaluator ids collide");
    }

    /// <summary>Canonical JSON of one evaluation; the stored bytes are what a reviewer sees and what is hashed.</summary>
    public static string EvaluationJson(HeldPairEvaluation e) => System.Text.Json.JsonSerializer.Serialize(e);

    public static string HashText(string text) => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Bounded (<=128) evaluator id; the full canonical id is kept in every output.</summary>
    public static string ProjectAdvertiser(string canonicalId) => "adv:" + ShortHash(canonicalId);

    public static string ProjectCreator(string canonicalId) => "cre:" + ShortHash(canonicalId);

    public static string IdentityNamespace(string canonicalId) =>
        canonicalId.StartsWith("overture:place:", StringComparison.Ordinal) ? "overture:place"
        : canonicalId.StartsWith("podcastindex:feed:", StringComparison.Ordinal) ? "podcastindex:feed"
        : canonicalId.StartsWith("rss:", StringComparison.Ordinal) ? "rss" : "unknown";

    public static HeldPoolSummary Summarize(HeldPool source, HeldPool reloaded, IReadOnlyList<HeldPairEvaluation> results)
    {
        var ids = source.Advertisers.Select(a => a.CanonicalId).Concat(source.Creators.Select(c => c.CanonicalId)).ToList();
        var projected = source.Advertisers.Select(a => ProjectAdvertiser(a.CanonicalId))
            .Concat(source.Creators.Select(c => ProjectCreator(c.CanonicalId)));
        static HashSet<(string, string, string)> Map(HeldPool p) =>
            p.Pairings.Select(x => (x.PairingId, x.AdvertiserId, x.CreatorId)).ToHashSet();
        var sourceMap = Map(source); var reloadMap = Map(reloaded);
        return new HeldPoolSummary(
            ids.GroupBy(IdentityNamespace).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            ids.Distinct(StringComparer.Ordinal).Count(),
            projected.Distinct(StringComparer.Ordinal).Count(),
            sourceMap.Count, reloadMap.Count, sourceMap.SetEquals(reloadMap),
            results.Count,
            results.Count(r => r.SuitabilityDecision == SuitabilityHold),
            results.Count(r => r.CreatorProvenance == ExtractOnly),
            results.Count(r => r.Finding.IsCommercialMatch || r.Finding.IsOutreachAuthorized || r.ContactPermitted
                || r.DispatchPermitted || r.RegistrationPermitted || r.SpendPermitted || r.PricingPermitted),
            source.Creators.Select(c => c.CanonicalRssUrl).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            source.Creators.GroupBy(c => c.CanonicalRssUrl, StringComparer.OrdinalIgnoreCase)
                .Count(g => g.Select(c => IdentityNamespace(c.CanonicalId)).Distinct(StringComparer.Ordinal).Count() > 1));
    }

    private static HeldPairEvaluation Evaluate(string manifestSha, HeldPairingRecord pairing, HeldAdvertiserRecord a, HeldCreatorRecord c)
    {
        var extractOnly = c.ProvenanceStatus == ExtractOnly;
        var advertiserProspect = new ScoutReviewProspect(
            RecordId: ProjectAdvertiser(a.CanonicalId),
            Name: a.Name,
            CountryCode: a.CountryCode,
            City: a.City,
            Category: "specialty_coffee",
            PublicSourceUrl: a.EntityUrl,
            VerificationMethod: "INDEPENDENT_PUBLIC_WEB_REVIEW",
            VerificationStatus: a.VerificationStatus,
            GeographicVerification: "PUBLIC_SOURCE_SUPPORTED",
            EvidenceId: "entity:" + a.EntitySha256[..16],
            Language: null);
        var creatorProspect = new ScoutReviewProspect(
            RecordId: ProjectCreator(c.CanonicalId),
            Name: c.Title,
            CountryCode: c.PublisherCountryCode,
            City: c.PublisherCity,
            Category: "podcast:" + pairing.TopicFit.ToLowerInvariant(),
            PublicSourceUrl: c.CanonicalRssUrl,
            VerificationMethod: "INDEPENDENT_PUBLIC_WEB_REVIEW",
            // Summary-only RSS evidence is never presented as a verified source claim.
            VerificationStatus: extractOnly ? ExtractOnly : "SOURCE_VERIFIED",
            // Publisher location only; see AudienceGeography for the audience.
            GeographicVerification: "PUBLIC_SOURCE_SUPPORTED",
            EvidenceId: "manifest:" + manifestSha[..16],
            Language: c.Language);

        var finding = ScoutCompatibilityReview.Evaluate(new ScoutReviewPair(creatorProspect, advertiserProspect));
        if (finding.IsCommercialMatch || finding.IsOutreachAuthorized || finding.Delivery != "NOT_SENT")
            throw Reject("HELD_FLAG_VIOLATION", $"{pairing.PairingId} evaluator returned commercial authority");

        var reasons = new List<string>
        {
            finding.ReviewStatus,
            "GEO_" + finding.GeographicCompatibility,
            "LANG_" + finding.LanguageCompatibility,
            "PUBLISHER_LOCATION_NOT_AUDIENCE",
            "AUDIENCE_GEOGRAPHY_UNKNOWN",
            "BRAND_SUITABILITY_" + finding.BrandSuitability,
            pairing.SuitabilityFlags.Count > 0 ? "SUITABILITY_REVIEW_REQUIRED" : "SUITABILITY_NOT_FLAGGED_NOT_CLEARED",
            "HELD_DO_NOT_CONTACT",
        };
        if (extractOnly) reasons.Add("CREATOR_PROVENANCE_EXTRACT_ONLY_CEO_EXCEPTION_8124852502");

        return new HeldPairEvaluation(
            pairing.PairingId, a.CanonicalId, c.CanonicalId, finding,
            pairing.TopicFit, pairing.TopicScore, pairing.SuitabilityDecision,
            pairing.SuitabilityFlags.OrderBy(f => f, StringComparer.Ordinal).ToArray(),
            c.AudienceGeography, c.ProvenanceStatus, reasons,
            [$"manifest:{manifestSha}", $"advertiser-entity:{a.EntitySha256}", $"creator-rss:{c.CanonicalRssUrl}"],
            pairing.Status,
            ContactPermitted: false, DispatchPermitted: false, RegistrationPermitted: false,
            SpendPermitted: false, PricingPermitted: false);
    }

    private static string[] NormaliseFlags(IReadOnlyList<string>? flags, string owner)
    {
        if (flags is null) throw Reject("MALFORMED_RECORD", $"{owner} suitability flags");
        var sorted = flags.OrderBy(f => f, StringComparer.Ordinal).ToArray();
        if (sorted.Distinct(StringComparer.Ordinal).Count() != sorted.Length) throw Reject("MALFORMED_RECORD", $"{owner} duplicate flag");
        foreach (var f in sorted)
            if (!KnownSuitabilityFlags.Contains(f)) throw Reject("UNKNOWN_AUTHORITY", $"{owner} flag {f}");
        return sorted;
    }

    private static bool IsHttps(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(u.UserInfo) && string.IsNullOrEmpty(u.Fragment);

    private static string ShortHash(string value) => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static HeldPoolRejectedException Reject(string code, string detail) => new(code, detail);
}
