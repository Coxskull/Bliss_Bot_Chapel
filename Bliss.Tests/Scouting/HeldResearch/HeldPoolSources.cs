using System.Security.Cryptography;
using System.Text.Json;
using Bliss.Domain.Scouting;

namespace Bliss.Tests.Scouting.HeldResearch;

/// <summary>
/// Inputs for the held-pool tests. The accepted manifest is operator-custodied and is never
/// committed to this public repository; tests use a synthetic, structurally identical pool
/// unless BLISS_HELD_MANIFEST_PATH points at the custodied file.
/// </summary>
public static class HeldPoolSources
{
    /// <summary>
    /// Loads the accepted final manifest. The file's SHA-256 is verified BEFORE parsing; a
    /// mismatch refuses ingestion. Language "es" and Madrid publisher location are taken from
    /// the manifest's qualification criterion (every qualified creator passed "Spanish" and
    /// "Madrid-based publisher"); neither is used as audience geography.
    /// </summary>
    public static HeldPool LoadAcceptedManifest(string path, string expectedSha256)
    {
        var bytes = File.ReadAllBytes(path);
        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (actual != expectedSha256)
            throw new HeldPoolRejectedException("MANIFEST_HASH_MISMATCH", "file hash does not equal the accepted manifest hash");

        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var criterion = root.GetProperty("criterion").GetString() ?? "";
        if (!criterion.Contains("Spanish", StringComparison.Ordinal) || !criterion.Contains("Madrid-based publisher", StringComparison.Ordinal))
            throw new HeldPoolRejectedException("MISSING_EVIDENCE", "manifest criterion lacks Spanish / Madrid-based publisher");

        var advertisers = root.GetProperty("advertisers").EnumerateArray().Select(a =>
        {
            var market = a.GetProperty("market").GetString();
            var (cc, city) = market == "Madrid, Spain" ? ("ES", "Madrid") : ("??", market ?? "");
            var sha = a.GetProperty("entity_sha256").GetString() ?? "";
            return new HeldAdvertiserRecord(
                a.GetProperty("key").GetString() ?? "", a.GetProperty("name").GetString() ?? "", cc, city,
                a.GetProperty("entity_url").GetString() ?? "", sha,
                sha.Length == 64 ? "SOURCE_VERIFIED" : "MISSING",
                a.GetProperty("commercialQualification").GetString() ?? "", a.GetProperty("may_contact").GetBoolean());
        }).ToList();

        var creators = root.GetProperty("creators").EnumerateArray().Select(c =>
        {
            var id = c.GetProperty("identity").GetString() ?? "";
            return new HeldCreatorRecord(
                id, c.GetProperty("title").GetString() ?? "", "es", "ES", "Madrid",
                c.GetProperty("canonical_rss").GetString() ?? "",
                HeldPoolCompatibility.ExtractOnlyCreatorIds.Contains(id) ? HeldPoolCompatibility.ExtractOnly : HeldPoolCompatibility.Fingerprinted,
                c.GetProperty("audience_geography").GetString() ?? "", c.GetProperty("qualification").GetString() ?? "",
                c.GetProperty("may_contact").GetBoolean(), Strings(c.GetProperty("suitability_flags")));
        }).ToList();

        var pairings = root.GetProperty("pairings").EnumerateArray().Select(p => new HeldPairingRecord(
            p.GetProperty("pairing_id").GetString() ?? "", p.GetProperty("advertiser").GetString() ?? "",
            p.GetProperty("creator").GetString() ?? "", p.GetProperty("topic_fit").GetString() ?? "",
            p.GetProperty("topic_score").GetInt32(), p.GetProperty("suitability_decision").GetString() ?? "",
            Strings(p.GetProperty("suitability_flags")), p.GetProperty("status").GetString() ?? "",
            p.GetProperty("may_dispatch").GetBoolean())).ToList();

        return new HeldPool(actual, advertisers, creators, pairings);
    }

    /// <summary>Synthetic hash standing in for a manifest in fixture tests.</summary>
    public const string SyntheticManifestSha256 = "5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f";

    /// <summary>
    /// Synthetic 10 x 10 Madrid-shaped pool (example.org URLs, invented IDs). Mirrors the
    /// accepted manifest's structure: one extract-only creator, flagged and unflagged
    /// creators, and every pairing held.
    /// </summary>
    public static HeldPool Synthetic()
    {
        var advertisers = Enumerable.Range(0, 10).Select(i => new HeldAdvertiserRecord(
            $"overture:place:00000000-0000-4000-8000-{i:000000000000}", $"Synthetic Cafe {i}", "ES", "Madrid",
            $"https://cafe{i}.example.org/", Convert.ToHexString(SHA256.HashData(new byte[] { (byte)i })).ToLowerInvariant(),
            "SOURCE_VERIFIED", "RESEARCH_CANDIDATE_PENDING_G4", false)).ToList();

        string[][] flagSets =
        [
            [], ["PUBLISHER_CONCENTRATION_CADENA_SER"], ["BRAND_OWNED_MARKETING_CHANNEL"], [],
            ["NEWS_AND_POLITICAL_TALK_ADJACENCY"], [], [], ["NEWS_ADJACENCY", "PUBLISHER_CONCENTRATION_CADENA_SER"],
            ["COMMUNITY_RADIO_REVIEW"], ["TRUE_CRIME_CONTENT"],
        ];
        string[] fits = ["ADJACENT", "ADJACENT", "ADJACENT", "ADJACENT", "ADJACENT", "ADJACENT", "ADJACENT", "GENERAL", "ADJACENT", "GENERAL"];
        var creators = Enumerable.Range(0, 10).Select(i =>
        {
            // Slot 6 uses the real extract-only identity so the CEO exception path is exercised.
            var id = i == 6 ? "rss:https://feeds.ivoox.com/feed_fg_f11453300_filtro_1.xml"
                : i % 2 == 0 ? $"podcastindex:feed:{900000 + i}" : $"rss:https://feeds.example.org/show{i}.xml";
            return new HeldCreatorRecord(id, $"Synthetic Show {i}", "es", "ES", "Madrid",
                id.StartsWith("rss:", StringComparison.Ordinal) ? id[4..] : $"https://feeds.example.org/pi{i}.xml",
                i == 6 ? HeldPoolCompatibility.ExtractOnly : HeldPoolCompatibility.Fingerprinted,
                "UNKNOWN", "PASS_HELD_ONLY", false, flagSets[i].OrderBy(f => f, StringComparer.Ordinal).ToArray());
        }).ToList();

        var pairings = new List<HeldPairingRecord>();
        foreach (var a in advertisers)
            for (var i = 0; i < creators.Count; i++)
            {
                var c = creators[i];
                pairings.Add(new HeldPairingRecord(
                    HeldPoolCompatibility.PairingId(a.CanonicalId, c.CanonicalId), a.CanonicalId, c.CanonicalId,
                    fits[i], fits[i] == "ADJACENT" ? 1 : 0,
                    c.SuitabilityFlags.Count > 0 ? HeldPoolCompatibility.SuitabilityHold : HeldPoolCompatibility.SuitabilityNoFlag,
                    c.SuitabilityFlags, HeldPoolCompatibility.HeldStatus, false));
            }
        return new HeldPool(SyntheticManifestSha256, advertisers, creators, pairings);
    }

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
}
