using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bliss.Domain.Scouting;
using Npgsql;

namespace Bliss.Tests.Scouting.HeldResearch;

public sealed class HeldPoolPostgresFactAttribute : FactAttribute
{
    public HeldPoolPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")))
            Skip = "Explicit disposable loopback PostgreSQL fixture required (BLISS_TEST_POSTGRES_CONNECTION).";
    }
}

/// <summary>
/// Operator-only phases on one persisted schema, each run in its own process:
/// BLISS_HELD_PHASE=evaluate, then review, then readback.
/// </summary>
public sealed class HeldOperatorPhaseFactAttribute : FactAttribute
{
    public HeldOperatorPhaseFactAttribute(string phase)
    {
        foreach (var name in new[] { "BLISS_TEST_POSTGRES_CONNECTION", "BLISS_HELD_MANIFEST_PATH", "BLISS_HELD_SCHEMA" })
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))) { Skip = $"Operator phase requires {name}."; return; }
        if (Environment.GetEnvironmentVariable("BLISS_HELD_PHASE") != phase) Skip = $"Runs only when BLISS_HELD_PHASE={phase}.";
    }
}

public sealed class HeldPoolCompatibilityTests
{
    private static readonly string Sha = HeldPoolSources.SyntheticManifestSha256;

    // ---------- pure evaluation (fixture, no database) ----------

    [Fact]
    public void Synthetic_pool_yields_exactly_100_unique_held_evaluations()
    {
        var results = HeldPoolCompatibility.EvaluateAll(HeldPoolSources.Synthetic(), Sha);

        Assert.Equal(100, results.Count);
        Assert.Equal(100, results.Select(r => r.PairingId).Distinct().Count());
        Assert.Equal(100, results.Select(r => (r.AdvertiserId, r.CreatorId)).Distinct().Count());
        Assert.All(results, r =>
        {
            Assert.False(r.Finding.IsCommercialMatch);
            Assert.False(r.Finding.IsOutreachAuthorized);
            Assert.Equal("NOT_SENT", r.Finding.Delivery);
            Assert.Equal("NOT_ASSESSED", r.Finding.BrandSuitability);
            Assert.False(r.ContactPermitted || r.DispatchPermitted || r.RegistrationPermitted || r.SpendPermitted || r.PricingPermitted);
            Assert.Equal(HeldPoolCompatibility.HeldStatus, r.Status);
            Assert.Equal("UNKNOWN", r.AudienceGeography);
            Assert.Contains("PUBLISHER_LOCATION_NOT_AUDIENCE", r.ReasonCodes);
            Assert.Contains("AUDIENCE_GEOGRAPHY_UNKNOWN", r.ReasonCodes);
            Assert.Contains("HELD_DO_NOT_CONTACT", r.ReasonCodes);
            // Advertisers carry no language evidence: never inferred.
            Assert.Equal("UNKNOWN_REQUIRES_REVIEW", r.Finding.LanguageCompatibility);
        });
    }

    [Fact]
    public void Output_is_deterministic_and_order_independent()
    {
        var pool = HeldPoolSources.Synthetic();
        var shuffled = pool with
        {
            Advertisers = pool.Advertisers.Reverse().ToList(),
            Creators = pool.Creators.Reverse().ToList(),
            Pairings = pool.Pairings.OrderByDescending(p => p.AdvertiserId + p.CreatorId).ToList(),
        };
        Assert.Equal(Digest(HeldPoolCompatibility.EvaluateAll(pool, Sha)), Digest(HeldPoolCompatibility.EvaluateAll(shuffled, Sha)));
        Assert.Equal(Digest(HeldPoolCompatibility.EvaluateAll(pool, Sha)), Digest(HeldPoolCompatibility.EvaluateAll(pool, Sha)));
    }

    [Fact]
    public void Extract_only_creator_never_becomes_a_source_verified_candidate()
    {
        var results = HeldPoolCompatibility.EvaluateAll(HeldPoolSources.Synthetic(), Sha);
        var extractOnly = results.Where(r => HeldPoolCompatibility.ExtractOnlyCreatorIds.Contains(r.CreatorId)).ToList();

        Assert.Equal(10, extractOnly.Count);
        Assert.All(extractOnly, r =>
        {
            Assert.Equal("INSUFFICIENT_EVIDENCE_REVIEW_ONLY", r.Finding.ReviewStatus);
            Assert.Equal(HeldPoolCompatibility.ExtractOnly, r.CreatorProvenance);
            Assert.Contains("CREATOR_PROVENANCE_EXTRACT_ONLY_CEO_EXCEPTION_8124852502", r.ReasonCodes);
        });
        Assert.All(results.Except(extractOnly), r => Assert.Equal("GEOGRAPHIC_CANDIDATE_REVIEW_ONLY", r.Finding.ReviewStatus));
    }

    [Fact]
    public void Suitability_flags_are_preserved_and_unflagged_is_not_clearance()
    {
        var results = HeldPoolCompatibility.EvaluateAll(HeldPoolSources.Synthetic(), Sha);
        var flagged = results.Where(r => r.SuitabilityFlags.Count > 0).ToList();

        Assert.Equal(60, flagged.Count);
        Assert.All(flagged, r =>
        {
            Assert.Equal(HeldPoolCompatibility.SuitabilityHold, r.SuitabilityDecision);
            Assert.Contains("SUITABILITY_REVIEW_REQUIRED", r.ReasonCodes);
        });
        Assert.All(results.Except(flagged), r =>
        {
            Assert.Equal(HeldPoolCompatibility.SuitabilityNoFlag, r.SuitabilityDecision);
            Assert.Contains("SUITABILITY_NOT_FLAGGED_NOT_CLEARED", r.ReasonCodes);
        });
    }

    [Fact]
    public void Madrid_same_city_publisher_location_is_review_only()
    {
        var finding = ScoutCompatibilityReview.Evaluate(new ScoutReviewPair(
            new ScoutReviewProspect("cre:madrid", "Synthetic Madrid Show", "ES", "Madrid", "podcast:adjacent",
                "https://feeds.example.org/madrid.xml", "INDEPENDENT_PUBLIC_WEB_REVIEW", "SOURCE_VERIFIED",
                "PUBLIC_SOURCE_SUPPORTED", "ev:madrid-creator", "es"),
            new ScoutReviewProspect("adv:madrid", "Synthetic Madrid Cafe", "ES", "Madrid", "specialty_coffee",
                "https://cafe.example.org/", "INDEPENDENT_PUBLIC_WEB_REVIEW", "SOURCE_VERIFIED",
                "PUBLIC_SOURCE_SUPPORTED", "ev:madrid-advertiser")));

        Assert.Equal("GEOGRAPHIC_CANDIDATE_REVIEW_ONLY", finding.ReviewStatus);
        Assert.Equal("CLAIMED_SAME_CITY_REQUIRES_INDEPENDENT_CHECK", finding.GeographicCompatibility);
        Assert.False(finding.IsCommercialMatch);
        Assert.False(finding.IsOutreachAuthorized);
    }

    public static TheoryData<string, string> Injections() => new()
    {
        { "wrong-manifest-hash", "MANIFEST_HASH_MISMATCH" },
        { "duplicate-advertiser", "DUPLICATE_IDENTITY" },
        { "duplicate-creator-case", "DUPLICATE_IDENTITY" },
        { "malformed-advertiser-id", "MALFORMED_IDENTITY" },
        { "malformed-creator-id", "MALFORMED_IDENTITY" },
        { "wrong-market-advertiser", "WRONG_MARKET" },
        { "wrong-market-creator", "WRONG_MARKET" },
        { "wrong-language", "WRONG_MARKET" },
        { "audience-claim", "UNSUPPORTED_AUDIENCE_CLAIM" },
        { "advertiser-may-contact", "HELD_FLAG_VIOLATION" },
        { "creator-may-contact", "HELD_FLAG_VIOLATION" },
        { "pairing-may-dispatch", "HELD_FLAG_VIOLATION" },
        { "pairing-commercial-status", "HELD_FLAG_VIOLATION" },
        { "unknown-verification", "UNKNOWN_AUTHORITY" },
        { "unknown-qualification", "UNKNOWN_AUTHORITY" },
        { "unknown-flag", "UNKNOWN_AUTHORITY" },
        { "topic-score-forged", "UNKNOWN_AUTHORITY" },
        { "missing-entity-hash", "MISSING_EVIDENCE" },
        { "http-rss", "MISSING_EVIDENCE" },
        { "extract-only-upgraded", "PROVENANCE_MISMATCH" },
        { "suitability-cleared", "SUITABILITY_MISMATCH" },
        { "pairing-id-forged", "PAIRING_ID_MISMATCH" },
        { "missing-pairing", "POOL_SIZE" },
        { "unknown-reference", "UNKNOWN_REFERENCE" },
        { "advertiser-id-trailing-space", "MALFORMED_IDENTITY" },
        { "creator-id-inner-space", "MALFORMED_IDENTITY" },
        { "city-leading-space", "WRONG_MARKET" },
        { "title-padded", "MALFORMED_RECORD" },
        { "rss-url-aliased-to-podcastindex-feed", "RSS_IDENTITY_MISMATCH" },
        { "podcastindex-feeds-shared", "DUPLICATE_FEED_URL" },
        { "feed-shared-case-variant", "DUPLICATE_FEED_URL" },
    };

    [Theory]
    [MemberData(nameof(Injections))]
    public void Malformed_or_unauthorised_input_is_rejected_fail_closed(string injection, string expectedCode)
    {
        var ex = Assert.Throws<HeldPoolRejectedException>(() =>
            HeldPoolCompatibility.EvaluateAll(Inject(HeldPoolSources.Synthetic(), injection), Sha));
        Assert.Equal(expectedCode, ex.Code);
    }

    // ---------- real isolated PostgreSQL readback ----------

    [HeldPoolPostgresFact]
    public async Task Database_readback_evaluates_100_held_pairs_identically_and_seed_is_idempotent()
    {
        await WithStore(async store =>
        {
            var pool = HeldPoolSources.Synthetic();
            Assert.True(await store.SeedAsync(pool));
            Assert.False(await store.SeedAsync(pool));   // same manifest: no-op

            var readBack = await store.ReadAsync();
            Assert.Equal(10, readBack.Advertisers.Count);
            Assert.Equal(10, readBack.Creators.Count);
            Assert.Equal(100, readBack.Pairings.Count);

            var fromDb = HeldPoolCompatibility.EvaluateAll(readBack, Sha);
            Assert.Equal(100, fromDb.Count);

            var summary = HeldPoolCompatibility.Summarize(pool, readBack, fromDb);
            Assert.Equal(10, summary.IdentitiesByNamespace["overture:place"]);
            Assert.Equal(4, summary.IdentitiesByNamespace["podcastindex:feed"]);
            Assert.Equal(6, summary.IdentitiesByNamespace["rss"]);
            Assert.Equal(20, summary.UniqueCanonicalIds);
            Assert.Equal(20, summary.UniqueProjectedIds);
            Assert.Equal(100, summary.SourcePairs);
            Assert.Equal(100, summary.ReloadedPairs);
            Assert.True(summary.SourcePairMappingEqualAfterReload);
            Assert.Equal(60, summary.SuitabilityHolds);
            Assert.Equal(10, summary.ExtractOnlyEvaluations);
            Assert.Equal(0, summary.CommercialOrContactPermitted);
            // Full, case-preserved canonical ids survive; only the evaluator sees bounded ids.
            Assert.Equal(pool.Creators.Select(c => c.CanonicalId).OrderBy(x => x, StringComparer.Ordinal),
                fromDb.Select(r => r.CreatorId).Distinct().OrderBy(x => x, StringComparer.Ordinal));
            Assert.All(fromDb, r => Assert.True(r.Finding.CreatorRecordId.Length <= 128 && r.Finding.AdvertiserRecordId.Length <= 128));
            Assert.Equal(Digest(HeldPoolCompatibility.EvaluateAll(pool, Sha)), Digest(fromDb));
            Assert.Equal(Digest(fromDb), Digest(HeldPoolCompatibility.EvaluateAll(await store.ReadAsync(), Sha)));
        });
    }

    [HeldPoolPostgresFact]
    public async Task Database_refuses_a_different_manifest_and_held_flag_tampering()
    {
        await WithStore(async store =>
        {
            await store.SeedAsync(HeldPoolSources.Synthetic());
            var other = HeldPoolSources.Synthetic() with { ManifestSha256 = new string('a', 64) };
            await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.SeedAsync(other));

            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync("UPDATE held_pairing SET may_dispatch = true"));
            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync("UPDATE held_creator SET may_contact = true"));
            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync("UPDATE held_creator SET audience_geography = 'Madrid'"));
            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync(
                "INSERT INTO held_pairing SELECT '0000000000000000', advertiser_id, 'rss:https://unknown.example.org/x.xml', topic_fit, topic_score, suitability_decision, suitability_flags, status, may_dispatch FROM held_pairing LIMIT 1"));
        });
    }

    [HeldPoolPostgresFact]
    public async Task Replay_with_same_key_must_match_stored_payload()
    {
        await WithStore(async store =>
        {
            var pool = HeldPoolSources.Synthetic();
            Assert.True(await store.SeedAsync(pool));
            Assert.False(await store.SeedAsync(HeldPoolSources.Synthetic()));   // identical retry: no-op

            var creators = pool.Creators.ToList();
            creators[0] = creators[0] with { Title = "Changed Title" };
            var changed = pool with { Creators = creators };                    // same manifest hash, changed input
            var ex = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.SeedAsync(changed));
            Assert.Equal("REPLAY_PAYLOAD_MISMATCH", ex.Code);

            var pairings = pool.Pairings.ToList();
            pairings[0] = pairings[0] with { TopicScore = 0, TopicFit = "GENERAL" };
            ex = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.SeedAsync(pool with { Pairings = pairings }));
            Assert.Equal("REPLAY_PAYLOAD_MISMATCH", ex.Code);

            // Stored rows are untouched by the refused replays.
            Assert.Equal(HeldPoolPostgresStore.Fingerprint(pool), HeldPoolPostgresStore.Fingerprint(await store.ReadAsync()));
        });
    }

    [HeldPoolPostgresFact]
    public async Task Tampered_rows_that_pass_the_database_still_fail_validation()
    {
        await WithStore(async store =>
        {
            await store.SeedAsync(HeldPoolSources.Synthetic());
            await store.ExecuteRawAsync("UPDATE held_advertiser SET city = 'Barcelona' WHERE canonical_id = (SELECT min(canonical_id) FROM held_advertiser)");
            var ex = Assert.Throws<HeldPoolRejectedException>(() => HeldPoolCompatibility.EvaluateAll(store.ReadAsync().GetAwaiter().GetResult(), Sha));
            Assert.Equal("WRONG_MARKET", ex.Code);
        });
        await WithStore(async store =>
        {
            await store.SeedAsync(HeldPoolSources.Synthetic());
            await store.ExecuteRawAsync("UPDATE held_creator SET provenance_status = 'FINGERPRINTED' WHERE canonical_id LIKE 'rss:https://feeds.ivoox.com/%'");
            var ex = Assert.Throws<HeldPoolRejectedException>(() => HeldPoolCompatibility.EvaluateAll(store.ReadAsync().GetAwaiter().GetResult(), Sha));
            Assert.Equal("PROVENANCE_MISMATCH", ex.Code);
        });
    }

    [Fact]
    public async Task Database_failure_is_fail_closed_and_yields_no_evaluations()
    {
        // Loopback port 1 is never a PostgreSQL server; no external host is contacted.
        var store = new HeldPoolPostgresStore("Host=127.0.0.1;Port=1;Database=bliss_ci;Username=x;Password=x;Timeout=2", "held_unreachable");
        IReadOnlyList<HeldPairEvaluation>? results = null;
        await Assert.ThrowsAnyAsync<Exception>(async () => results = HeldPoolCompatibility.EvaluateAll(await store.ReadAsync(), Sha));
        Assert.Null(results);
    }

    [HeldPoolPostgresFact]
    public async Task Empty_store_is_rejected_not_treated_as_an_empty_pool()
    {
        await WithStore(async store =>
        {
            var ex = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.ReadAsync());
            Assert.Equal("POOL_INCOMPLETE", ex.Code);
        });
    }

    // ---------- held review decision (synthetic) ----------

    [Fact]
    public void Human_decision_bound_to_a_stored_evaluated_candidate_is_accepted()
    {
        var stored = Stored(HeldPoolCompatibility.EvaluateAll(HeldPoolSources.Synthetic(), Sha));
        HeldReviewRules.Validate(SyntheticReview(stored), stored, Sha);
    }

    [Fact]
    public void Review_fingerprint_distinguishes_delimiters_and_null_evidence()
    {
        var stored = Stored(HeldPoolCompatibility.EvaluateAll(HeldPoolSources.Synthetic(), Sha));
        var d = SyntheticReview(stored) with { Category = new("UNKNOWN", "a|b", "c") };
        var other = d with { Category = new("UNKNOWN", "a", "b|c") };
        HeldReviewRules.Validate(d, stored, Sha);
        HeldReviewRules.Validate(other, stored, Sha);
        Assert.NotEqual(HeldReviewRules.Fingerprint(d), HeldReviewRules.Fingerprint(other));
        Assert.NotEqual(
            HeldReviewRules.Fingerprint(d with { Category = new("UNKNOWN", "a", null) }),
            HeldReviewRules.Fingerprint(d with { Category = new("UNKNOWN", "a", "") }));
        Assert.Equal(HeldReviewRules.Fingerprint(d), HeldReviewRules.Fingerprint(d with { }));
    }

    public static TheoryData<string, string> ReviewInjections() => new()
    {
        { "agent-reviewer", "AGENT_REVIEW_NOT_ACCEPTED" },
        { "audience-supported", "UNSUPPORTED_AUDIENCE_CLAIM" },
        { "sponsorship-format-only", "SPONSORSHIP_FORMAT_ONLY" },
        { "relationship-supported", "UNSUPPORTED_RELATIONSHIP_CLAIM" },
        { "inventory-supported", "UNSUPPORTED_INVENTORY_CLAIM" },
        { "supported-without-evidence", "MISSING_EVIDENCE" },
        { "binding-mismatch", "REVIEW_BINDING_MISMATCH" },
        { "unknown-pairing", "UNKNOWN_REFERENCE" },
        { "reviewer-email", "MALFORMED_RECORD" },
        { "commercial-decision", "UNKNOWN_AUTHORITY" },
        { "wrong-manifest", "MANIFEST_HASH_MISMATCH" },
        { "geography-on-extract-only", "UNSUPPORTED_GEOGRAPHY_CLAIM" },
        { "brand-cleared-on-flagged", "SUITABILITY_MISMATCH" },
        { "sub-second-time", "MALFORMED_RECORD" },
        { "stale-evaluation", "STALE_EVALUATION" },
    };

    [Theory]
    [MemberData(nameof(ReviewInjections))]
    public void Review_decisions_that_overreach_the_evidence_are_rejected(string injection, string expectedCode)
    {
        var stored = Stored(HeldPoolCompatibility.EvaluateAll(HeldPoolSources.Synthetic(), Sha));
        var d = SyntheticReview(stored);
        var flagged = stored.First(x => x.Evaluation.SuitabilityFlags.Count > 0 && x.Evaluation.Finding.ReviewStatus == "GEOGRAPHIC_CANDIDATE_REVIEW_ONLY");
        var extractOnly = stored.First(x => x.Evaluation.CreatorProvenance == HeldPoolCompatibility.ExtractOnly);
        HeldReviewDecision Retarget(StoredEvaluation t) => d with
        {
            PairingId = t.Evaluation.PairingId, AdvertiserId = t.Evaluation.AdvertiserId,
            CreatorId = t.Evaluation.CreatorId, EvaluationDigest = t.Digest,
        };
        d = injection switch
        {
            "agent-reviewer" => d with { ReviewerKind = "AGENT" },
            "audience-supported" => d with { Audience = new("SUPPORTED", "Claimed Madrid listeners.", "audience:claim") },
            "sponsorship-format-only" => d with { Sponsorship = new("SUPPORTED", "Show has ad breaks.", "format:ad-breaks") },
            "relationship-supported" => d with { Relationship = new("SUPPORTED", "Assumed prior deal.", "rel:assumed") },
            "inventory-supported" => d with { Inventory = new("SUPPORTED", "Assumed open slots.", "inv:assumed") },
            "supported-without-evidence" => d with { Category = new("SUPPORTED", "Looks like a fit.") },
            "binding-mismatch" => d with { CreatorId = stored.First(x => x.Evaluation.CreatorId != d.CreatorId).Evaluation.CreatorId },
            "unknown-pairing" => d with { PairingId = "ffffffffffffffff" },
            "reviewer-email" => d with { ReviewerRef = "reviewer@example.org" },
            "commercial-decision" => d with { Decision = "APPROVE_FOR_OUTREACH" },
            "wrong-manifest" => d with { ManifestSha256 = new string('1', 64) },
            "geography-on-extract-only" => Retarget(extractOnly),
            "brand-cleared-on-flagged" => Retarget(flagged) with { Brand = new("SUPPORTED", "Reviewer cleared brand risk.", "brand:review") },
            "sub-second-time" => d with { DecidedAt = d.DecidedAt.AddMilliseconds(5) },
            "stale-evaluation" => d with { EvaluationDigest = new string('e', 64) },
            _ => throw new ArgumentOutOfRangeException(nameof(injection)),
        };
        var ex = Assert.Throws<HeldPoolRejectedException>(() => HeldReviewRules.Validate(d, stored, Sha));
        Assert.Equal(expectedCode, ex.Code);
    }

    [HeldPoolPostgresFact]
    public async Task Review_is_bound_to_the_stored_evaluation_and_conflicting_retries_are_refused()
    {
        await WithStore(async store =>
        {
            await store.SeedAsync(HeldPoolSources.Synthetic());
            var results = HeldPoolCompatibility.EvaluateAll(await store.ReadAsync(), Sha);
            Assert.Equal(100, await store.SaveEvaluationsAsync(Sha, results));
            Assert.Equal(0, await store.SaveEvaluationsAsync(Sha, results));               // identical retry: no-op
            var stored = await store.ReadEvaluationsAsync();
            Assert.Equal(100, stored.Count);

            // A changed evaluation under unchanged ids is refused, and nothing changes.
            var changed = results.Select((r, i) => i == 0 ? r with { ReasonCodes = [.. r.ReasonCodes, "FORGED"] } : r).ToList();
            var conflict = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.SaveEvaluationsAsync(Sha, changed));
            Assert.Equal("EVALUATION_CONFLICT", conflict.Code);
            Assert.Equal(stored.Select(x => x.Digest), (await store.ReadEvaluationsAsync()).Select(x => x.Digest));

            var d = SyntheticReview(stored) with { Category = new("UNKNOWN", "a|b", "c") };
            HeldReviewRules.Validate(d, stored, Sha);
            Assert.True(await store.RecordReviewAsync(d));
            Assert.False(await store.RecordReviewAsync(d));                              // identical retry: one row

            var fresh = new HeldPoolPostgresStore(LoopbackConnection(), store.Schema);     // new store, new connection
            var single = Assert.Single(await fresh.ReadReviewsAsync());
            Assert.Equal(HeldReviewRules.Fingerprint(d), HeldReviewRules.Fingerprint(single));
            Assert.Equal(single.EvaluationDigest, (await fresh.ReadEvaluationsAsync()).Single(x => x.Evaluation.PairingId == single.PairingId).Digest);

            var changedDecision = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.RecordReviewAsync(d with { Decision = "REJECT_FROM_POOL" }));
            Assert.Equal("REVIEW_CONFLICT", changedDecision.Code);
            var changedEvidence = d with { Category = new("UNKNOWN", "a", "b|c") };
            HeldReviewRules.Validate(changedEvidence, stored, Sha);
            var changedEvidenceConflict = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.RecordReviewAsync(changedEvidence));
            Assert.Equal("REVIEW_CONFLICT", changedEvidenceConflict.Code);
            var secondId = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.RecordReviewAsync(d with { ReviewId = "rev-second-id-01" }));
            Assert.Equal("REVIEW_CONFLICT", secondId.Code);
            Assert.Single(await fresh.ReadReviewsAsync());

            // Database-level binding (review 8127420828): the whole tuple must match the saved evaluation.
            var other = stored.First(x => x.Evaluation.PairingId != d.PairingId);
            var otherCreator = stored.First(x => x.Evaluation.CreatorId != d.CreatorId).Evaluation.CreatorId;
            await store.ExecuteRawAsync("DELETE FROM held_review_decision");
            string Insert(string pairing, string adv, string cre, string digest, string manifest) =>
                "INSERT INTO held_review_decision VALUES ('rev-raw-000001','" + manifest + "','" + pairing + "','" + adv.Replace("'", "''") +
                "','" + cre.Replace("'", "''") + "','" + digest + "','HUMAN','reviewer-raw','KEEP_HELD',now(),'UNKNOWN','{}','" + new string('a', 64) + "')";
            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync(Insert(d.PairingId, d.AdvertiserId, otherCreator, d.EvaluationDigest, Sha)));          // swapped creator
            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync(Insert(other.Evaluation.PairingId, d.AdvertiserId, d.CreatorId, d.EvaluationDigest, Sha))); // different valid pair
            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync(Insert(d.PairingId, d.AdvertiserId, d.CreatorId, new string('e', 64), Sha)));          // stale evaluation
            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync(Insert(d.PairingId, d.AdvertiserId, d.CreatorId, d.EvaluationDigest, new string('b', 64)))); // different manifest
            Assert.Equal(1, await store.ExecuteRawAsync(Insert(d.PairingId, d.AdvertiserId, d.CreatorId, d.EvaluationDigest, Sha)));                                       // control

            // A referenced evaluation cannot be changed underneath its review; forged stored JSON is detected.
            await Assert.ThrowsAsync<PostgresException>(() => store.ExecuteRawAsync(
                "UPDATE held_evaluation SET evaluation_digest = '" + new string('c', 64) + "' WHERE pairing_id = '" + d.PairingId + "'"));
            await store.ExecuteRawAsync("UPDATE held_evaluation SET evaluation_json = evaluation_json || ' ' WHERE pairing_id = '" + other.Evaluation.PairingId + "'");
            var forged = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => fresh.ReadEvaluationsAsync());
            Assert.Equal("EVALUATION_PAYLOAD_MISMATCH", forged.Code);
        });
    }

    // ---------- accepted-manifest execution: three operator processes on one persisted schema ----------

    [HeldOperatorPhaseFact("evaluate")]
    public async Task Phase_evaluate_persists_pool_and_evaluations_for_human_review()
    {
        var pool = AcceptedPool();
        var store = new HeldPoolPostgresStore(LoopbackConnection(), OperatorSchema());
        await store.CreateSchemaAsync();                                                   // fresh schema only
        Assert.True(await store.SeedAsync(pool));
        Assert.False(await store.SeedAsync(pool));
        var reloaded = await store.ReadAsync();
        Assert.Equal(HeldPoolPostgresStore.Fingerprint(pool), HeldPoolPostgresStore.Fingerprint(reloaded));

        var results = HeldPoolCompatibility.EvaluateAll(reloaded, HeldPoolCompatibility.AcceptedManifestSha256);
        Assert.Equal(Digest(results), Digest(HeldPoolCompatibility.EvaluateAll(await store.ReadAsync(), HeldPoolCompatibility.AcceptedManifestSha256)));
        var summary = HeldPoolCompatibility.Summarize(pool, reloaded, results);
        AssertAcceptedSummary(summary);

        Assert.Equal(100, await store.SaveEvaluationsAsync(HeldPoolCompatibility.AcceptedManifestSha256, results));
        Assert.Equal(0, await store.SaveEvaluationsAsync(HeldPoolCompatibility.AcceptedManifestSha256, results));
        var stored = await store.ReadEvaluationsAsync();
        Assert.Equal(100, stored.Count);

        // Private output (what the reviewer reads, including each stored digest) first; receipt LAST.
        var outputSha = await WriteNew(RequiredPath("BLISS_HELD_OUTPUT_PATH"),
            JsonSerializer.Serialize(stored.Select(x => new { x.Evaluation, evaluationDigest = x.Digest })));
        await WriteNew(RequiredPath("BLISS_HELD_RECEIPT_PATH"), JsonSerializer.Serialize(new
        {
            phase = "evaluate", summary, persistedEvaluations = stored.Count, outputSha256 = outputSha,
            sourceFingerprintEqualsReload = true, identicalSeedRetryNoOp = true, identicalEvaluationRetryNoOp = true, freshReadDigestStable = true,
        }));
    }

    [HeldOperatorPhaseFact("review")]
    public async Task Phase_review_records_the_human_decision_against_the_stored_candidate()
    {
        var pool = AcceptedPool();
        var store = new HeldPoolPostgresStore(LoopbackConnection(), OperatorSchema());   // existing schema
        Assert.Equal(HeldPoolPostgresStore.Fingerprint(pool), HeldPoolPostgresStore.Fingerprint(await store.ReadAsync()));
        var stored = await store.ReadEvaluationsAsync();
        Assert.Equal(100, stored.Count);

        var decision = LoadReview(RequiredPath("BLISS_HELD_REVIEW_PATH"));                // authored by a human reviewer
        HeldReviewRules.Validate(decision, stored, HeldPoolCompatibility.AcceptedManifestSha256);
        Assert.True(await store.RecordReviewAsync(decision));
        Assert.False(await store.RecordReviewAsync(decision));
        Assert.Single(await store.ReadReviewsAsync());

        await WriteNew(RequiredPath("BLISS_HELD_RECEIPT_PATH"), JsonSerializer.Serialize(new
        {
            phase = "review", persistedEvaluations = stored.Count, persistedReviews = 1,
            reviewFingerprint = HeldReviewRules.Fingerprint(decision), candidateEvaluationDigest = decision.EvaluationDigest,
            decisionMatchesStoredCandidate = true, identicalReviewRetryNoOp = true,
        }));
    }

    [HeldOperatorPhaseFact("readback")]
    public async Task Phase_readback_fresh_process_resolves_the_decision_to_the_same_stored_candidate()
    {
        var pool = AcceptedPool();
        var decision = LoadReview(RequiredPath("BLISS_HELD_REVIEW_PATH"));
        var store = new HeldPoolPostgresStore(LoopbackConnection(), OperatorSchema());   // existing schema, fresh process

        var reloaded = await store.ReadAsync();
        Assert.Equal(HeldPoolPostgresStore.Fingerprint(pool), HeldPoolPostgresStore.Fingerprint(reloaded));
        var stored = await store.ReadEvaluationsAsync();
        Assert.Equal(100, stored.Count);
        var reEvaluated = Stored(HeldPoolCompatibility.EvaluateAll(reloaded, HeldPoolCompatibility.AcceptedManifestSha256));
        Assert.Equal(stored.Select(x => x.Digest), reEvaluated.OrderBy(x => x.Evaluation.PairingId, StringComparer.Ordinal).Select(x => x.Digest));

        var review = Assert.Single(await store.ReadReviewsAsync());
        Assert.Equal(HeldReviewRules.Fingerprint(decision), HeldReviewRules.Fingerprint(review));
        var candidate = stored.Single(x => x.Evaluation.PairingId == review.PairingId);
        Assert.Equal(candidate.Digest, review.EvaluationDigest);                          // same candidate at review and reload
        HeldReviewRules.Validate(review, stored, HeldPoolCompatibility.AcceptedManifestSha256);

        Assert.False(await store.SeedAsync(pool));
        Assert.Equal(0, await store.SaveEvaluationsAsync(HeldPoolCompatibility.AcceptedManifestSha256, reEvaluated.Select(x => x.Evaluation).ToList()));
        Assert.False(await store.RecordReviewAsync(decision));
        var changedEvaluation = stored.Select(x => x.Evaluation.PairingId == review.PairingId
            ? x.Evaluation with { ReasonCodes = [.. x.Evaluation.ReasonCodes, "CHANGED"] } : x.Evaluation).ToList();
        var evalConflict = await Assert.ThrowsAsync<HeldPoolRejectedException>(() =>
            store.SaveEvaluationsAsync(HeldPoolCompatibility.AcceptedManifestSha256, changedEvaluation));
        Assert.Equal("EVALUATION_CONFLICT", evalConflict.Code);
        var reviewConflict = await Assert.ThrowsAsync<HeldPoolRejectedException>(() => store.RecordReviewAsync(
            decision with { Decision = decision.Decision == "KEEP_HELD" ? "REJECT_FROM_POOL" : "KEEP_HELD" }));
        Assert.Equal("REVIEW_CONFLICT", reviewConflict.Code);
        Assert.Single(await store.ReadReviewsAsync());
        Assert.Equal(candidate.Digest, (await store.ReadEvaluationsAsync()).Single(x => x.Evaluation.PairingId == review.PairingId).Digest);

        await WriteNew(RequiredPath("BLISS_HELD_RECEIPT_PATH"), JsonSerializer.Serialize(new
        {
            phase = "readback", persistedEvaluations = stored.Count, persistedReviews = 1,
            candidateDigestEqualAtReviewAndReload = true, reEvaluationDigestsEqualStored = true,
            identicalRetriesNoOp = true, changedEvaluationUnderUnchangedIdsRejected = true, conflictingReviewRejected = true,
            reviewFingerprint = HeldReviewRules.Fingerprint(review),
        }));
    }

    // ---------- helpers ----------

    private static string LoopbackConnection()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback) throw new InvalidOperationException("Held-pool tests require a loopback disposable PostgreSQL fixture.");
        return connection;
    }

    private static string OperatorSchema()
    {
        var schema = Environment.GetEnvironmentVariable("BLISS_HELD_SCHEMA") ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^held_[a-z0-9_]{1,50}$"))
            throw new InvalidOperationException("BLISS_HELD_SCHEMA must match ^held_[a-z0-9_]{1,50}$.");
        return schema;
    }

    private static HeldPool AcceptedPool() => HeldPoolSources.LoadAcceptedManifest(
        RequiredPath("BLISS_HELD_MANIFEST_PATH"), HeldPoolCompatibility.AcceptedManifestSha256);

    private static string RequiredPath(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{name} is required.");

    private static IReadOnlyList<StoredEvaluation> Stored(IReadOnlyList<HeldPairEvaluation> results) =>
        results.Select(r => new StoredEvaluation(r, HeldPoolCompatibility.HashText(HeldPoolCompatibility.EvaluationJson(r)))).ToList();

    private static void AssertAcceptedSummary(HeldPoolSummary summary)
    {
        Assert.Equal(10, summary.IdentitiesByNamespace["overture:place"]);
        Assert.Equal(7, summary.IdentitiesByNamespace["podcastindex:feed"]);
        Assert.Equal(3, summary.IdentitiesByNamespace["rss"]);
        Assert.Equal(20, summary.UniqueCanonicalIds);
        Assert.Equal(20, summary.UniqueProjectedIds);
        Assert.True(summary.SourcePairMappingEqualAfterReload);
        Assert.Equal(100, summary.Evaluations);
        Assert.Equal(60, summary.SuitabilityHolds);
        Assert.Equal(10, summary.ExtractOnlyEvaluations);
        Assert.Equal(0, summary.CommercialOrContactPermitted);
        Assert.Equal(10, summary.DistinctCanonicalFeeds);
        Assert.Equal(0, summary.CrossNamespaceFeedCollisions);
    }

    private static async Task WithStore(Func<HeldPoolPostgresStore, Task> body)
    {
        var store = new HeldPoolPostgresStore(LoopbackConnection(), "held_pool_" + Guid.NewGuid().ToString("N"));
        await store.CreateSchemaAsync();
        try { await body(store); }
        finally { await store.DropSchemaAsync(); }
    }

    private static HeldReviewDecision LoadReview(string path) =>
        JsonSerializer.Deserialize<HeldReviewDecision>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new HeldPoolRejectedException("MALFORMED_RECORD", "review decision file");

    /// <summary>Writes a new file only (never overwrites) and returns its SHA-256.</summary>
    private static async Task<string> WriteNew(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            await stream.WriteAsync(bytes);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static HeldReviewDecision SyntheticReview(IReadOnlyList<StoredEvaluation> stored)
    {
        var c = stored.First(x => x.Evaluation.SuitabilityFlags.Count == 0 && x.Evaluation.Finding.ReviewStatus == "GEOGRAPHIC_CANDIDATE_REVIEW_ONLY");
        return new HeldReviewDecision(
            "rev-synthetic-0001", Sha, c.Evaluation.PairingId, c.Evaluation.AdvertiserId, c.Evaluation.CreatorId, c.Digest,
            HeldReviewRules.HumanReviewer, "reviewer-synthetic-a",
            "KEEP_HELD", new DateTimeOffset(2026, 12, 27, 17, 30, 0, TimeSpan.Zero),
            Geography: new("SUPPORTED", "Publisher and advertiser are both located in Madrid; not audience.", "publisher-location:fixture"),
            Category: new("UNKNOWN", "Coffee vs podcast topic adjacency needs human judgement."),
            Audience: new("UNKNOWN", "Listener geography is unknown for the whole pool."),
            Sponsorship: new("NOT_ASSESSED", "No sponsorship evidence; format alone is insufficient."),
            Brand: new("NOT_ASSESSED", "Brand suitability not assessed in this record."),
            Inventory: new("UNKNOWN", "No inventory evidence exists."),
            Relationship: new("UNKNOWN", "No advertiser-creator relationship evidence exists."));
    }

    private static string Canonical(IReadOnlyList<HeldPairEvaluation> results) =>
        JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = false });

    private static string Digest(IReadOnlyList<HeldPairEvaluation> results) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(results)))).ToLowerInvariant();

    private static HeldPool Inject(HeldPool p, string injection)
    {
        var a = p.Advertisers.ToList(); var c = p.Creators.ToList(); var x = p.Pairings.ToList();
        switch (injection)
        {
            case "wrong-manifest-hash": return p with { ManifestSha256 = new string('0', 64) };
            case "duplicate-advertiser": a[1] = a[1] with { CanonicalId = a[0].CanonicalId }; break;
            case "duplicate-creator-case": c[3] = c[3] with { CanonicalId = c[1].CanonicalId.Replace("feeds.example.org", "FEEDS.example.org") }; break;
            case "malformed-advertiser-id": a[0] = a[0] with { CanonicalId = "place:123" }; break;
            case "malformed-creator-id": c[0] = c[0] with { CanonicalId = "podcastindex:feed:abc" }; break;
            case "wrong-market-advertiser": a[0] = a[0] with { City = "Barcelona" }; break;
            case "wrong-market-creator": c[0] = c[0] with { PublisherCountryCode = "MX" }; break;
            case "wrong-language": c[0] = c[0] with { Language = "en" }; break;
            case "audience-claim": c[0] = c[0] with { AudienceGeography = "Madrid" }; break;
            case "advertiser-may-contact": a[0] = a[0] with { MayContact = true }; break;
            case "creator-may-contact": c[0] = c[0] with { MayContact = true }; break;
            case "pairing-may-dispatch": x[0] = x[0] with { MayDispatch = true }; break;
            case "pairing-commercial-status": x[0] = x[0] with { Status = "COMMERCIAL_MATCH" }; break;
            case "unknown-verification": a[0] = a[0] with { VerificationStatus = "TRUSTED" }; break;
            case "unknown-qualification": c[0] = c[0] with { Qualification = "COMMERCIALLY_QUALIFIED" }; break;
            case "unknown-flag": x[0] = x[0] with { SuitabilityFlags = ["CLEARED"] }; break;
            case "topic-score-forged": x[0] = x[0] with { TopicScore = 2 }; break;
            case "missing-entity-hash": a[0] = a[0] with { EntitySha256 = "" }; break;
            case "http-rss": c[0] = c[0] with { CanonicalRssUrl = "http://feeds.example.org/x.xml" }; break;
            case "extract-only-upgraded":
                var i = c.FindIndex(r => r.ProvenanceStatus == HeldPoolCompatibility.ExtractOnly);
                c[i] = c[i] with { ProvenanceStatus = HeldPoolCompatibility.Fingerprinted }; break;
            case "suitability-cleared":
                var j = x.FindIndex(r => r.SuitabilityFlags.Count > 0);
                x[j] = x[j] with { SuitabilityFlags = [], SuitabilityDecision = HeldPoolCompatibility.SuitabilityNoFlag }; break;
            case "pairing-id-forged": x[0] = x[0] with { PairingId = "0123456789abcdef" }; break;
            case "missing-pairing": x.RemoveAt(0); break;
            case "unknown-reference": x[0] = x[0] with { CreatorId = "podcastindex:feed:1" }; break;
            case "advertiser-id-trailing-space": a[0] = a[0] with { CanonicalId = a[0].CanonicalId + " " }; break;
            case "creator-id-inner-space": c[1] = c[1] with { CanonicalId = c[1].CanonicalId.Replace("show1", "show 1") }; break;
            case "city-leading-space": a[0] = a[0] with { City = " Madrid" }; break;
            case "title-padded": c[0] = c[0] with { Title = c[0].Title + " " }; break;
            // Review 8126249160: provider keys unchanged, one rss creator points at a Podcast Index creator's feed.
            case "rss-url-aliased-to-podcastindex-feed": c[1] = c[1] with { CanonicalRssUrl = c[0].CanonicalRssUrl }; break;
            case "podcastindex-feeds-shared": c[2] = c[2] with { CanonicalRssUrl = c[0].CanonicalRssUrl }; break;
            case "feed-shared-case-variant": c[2] = c[2] with { CanonicalRssUrl = c[0].CanonicalRssUrl.Replace("feeds.example.org", "FEEDS.example.org") }; break;
            default: throw new ArgumentOutOfRangeException(nameof(injection));
        }
        return p with { Advertisers = a, Creators = c, Pairings = x };
    }
}
