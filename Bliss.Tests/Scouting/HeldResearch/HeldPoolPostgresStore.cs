using Bliss.Domain.Scouting;
using Npgsql;

namespace Bliss.Tests.Scouting.HeldResearch;

/// <summary>
/// TEST-ONLY storage boundary for the held Madrid research pool.
/// The production Creator/Advertiser tables model registered marketplace accounts, so held
/// research prospects are deliberately NOT written there. This schema lives only in a
/// disposable per-test PostgreSQL schema; there is no production migration and no
/// production connection. Held flags are enforced by CHECK constraints as well as in code.
/// </summary>
public sealed class HeldPoolPostgresStore(string connectionString, string schema)
{
    public const string SchemaSql = """
        CREATE TABLE held_pool_meta (
            singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
            manifest_sha256 char(64) NOT NULL UNIQUE CHECK (manifest_sha256 ~ '^[0-9a-f]{64}$'));
        CREATE TABLE held_advertiser (
            canonical_id text PRIMARY KEY,
            name text NOT NULL,
            country_code char(2) NOT NULL,
            city text NOT NULL,
            entity_url text NOT NULL CHECK (entity_url LIKE 'https://%'),
            entity_sha256 char(64) NOT NULL CHECK (entity_sha256 ~ '^[0-9a-f]{64}$'),
            verification_status text NOT NULL,
            commercial_qualification text NOT NULL,
            may_contact boolean NOT NULL CHECK (may_contact = false));
        CREATE TABLE held_creator (
            canonical_id text PRIMARY KEY,
            title text NOT NULL,
            language text NOT NULL,
            publisher_country_code char(2) NOT NULL,
            publisher_city text NOT NULL,
            canonical_rss_url text NOT NULL CHECK (canonical_rss_url LIKE 'https://%'),
            provenance_status text NOT NULL CHECK (provenance_status IN ('FINGERPRINTED','EXTRACT_ONLY_NOT_FINGERPRINTED')),
            audience_geography text NOT NULL CHECK (audience_geography = 'UNKNOWN'),
            qualification text NOT NULL,
            may_contact boolean NOT NULL CHECK (may_contact = false),
            suitability_flags text[] NOT NULL);
        CREATE TABLE held_pairing (
            pairing_id char(16) PRIMARY KEY CHECK (pairing_id ~ '^[0-9a-f]{16}$'),
            advertiser_id text NOT NULL REFERENCES held_advertiser(canonical_id),
            creator_id text NOT NULL REFERENCES held_creator(canonical_id),
            topic_fit text NOT NULL,
            topic_score integer NOT NULL,
            suitability_decision text NOT NULL,
            suitability_flags text[] NOT NULL,
            status text NOT NULL CHECK (status = 'HELD_PRELIMINARY_NOT_COMMERCIAL_MATCH'),
            may_dispatch boolean NOT NULL CHECK (may_dispatch = false),
            UNIQUE (advertiser_id, creator_id),
            UNIQUE (pairing_id, advertiser_id, creator_id));
        CREATE TABLE held_evaluation (
            pairing_id char(16) PRIMARY KEY,
            manifest_sha256 char(64) NOT NULL REFERENCES held_pool_meta(manifest_sha256),
            advertiser_id text NOT NULL,
            creator_id text NOT NULL,
            evaluation_digest char(64) NOT NULL CHECK (evaluation_digest ~ '^[0-9a-f]{64}$'),
            evaluation_json text NOT NULL,
            FOREIGN KEY (pairing_id, advertiser_id, creator_id) REFERENCES held_pairing(pairing_id, advertiser_id, creator_id),
            UNIQUE (manifest_sha256, pairing_id, advertiser_id, creator_id, evaluation_digest));
        CREATE TABLE held_review_decision (
            review_id text PRIMARY KEY,
            manifest_sha256 char(64) NOT NULL,
            pairing_id char(16) NOT NULL UNIQUE,
            advertiser_id text NOT NULL,
            creator_id text NOT NULL,
            evaluation_digest char(64) NOT NULL,
            reviewer_kind text NOT NULL CHECK (reviewer_kind = 'HUMAN'),
            reviewer_ref text NOT NULL CHECK (reviewer_ref !~ '@'),
            decision text NOT NULL CHECK (decision IN ('KEEP_HELD','REJECT_FROM_POOL','NEEDS_MORE_EVIDENCE')),
            decided_at timestamptz NOT NULL,
            audience_status text NOT NULL CHECK (audience_status = 'UNKNOWN'),
            dimensions_json text NOT NULL,
            payload_fingerprint char(64) NOT NULL,
            -- The whole binding, not separate keys: a swapped creator, another valid pair, a stale
            -- evaluation or another manifest cannot satisfy this reference.
            FOREIGN KEY (manifest_sha256, pairing_id, advertiser_id, creator_id, evaluation_digest)
                REFERENCES held_evaluation(manifest_sha256, pairing_id, advertiser_id, creator_id, evaluation_digest));
        """;

    public string Schema => schema;

    private string Scoped => new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;

    public async Task CreateSchemaAsync()
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using (var cmd = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", conn)) await cmd.ExecuteNonQueryAsync();
        await using var scoped = new NpgsqlConnection(Scoped);
        await scoped.OpenAsync();
        await using var create = new NpgsqlCommand(SchemaSql, scoped);
        await create.ExecuteNonQueryAsync();
    }

    public async Task DropSchemaAsync()
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Idempotent seed in one transaction: the same manifest hash is a no-op, a different
    /// hash is refused. Any database error rolls back and propagates (fail closed).
    /// </summary>
    public async Task<bool> SeedAsync(HeldPool pool)
    {
        await using var conn = new NpgsqlConnection(Scoped);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var existing = new NpgsqlCommand("SELECT manifest_sha256 FROM held_pool_meta", conn, tx))
        {
            var current = (string?)await existing.ExecuteScalarAsync();
            if (current is not null)
            {
                if (current != pool.ManifestSha256)
                    throw new HeldPoolRejectedException("MANIFEST_HASH_MISMATCH", "store already holds a different manifest");
                await tx.RollbackAsync();
                // A matching key is not enough: the replayed payload must equal what is stored.
                if (Fingerprint(await ReadAsync()) != Fingerprint(pool))
                    throw new HeldPoolRejectedException("REPLAY_PAYLOAD_MISMATCH", "same manifest hash with a changed payload");
                return false;
            }
        }
        await Exec(conn, tx, "INSERT INTO held_pool_meta (manifest_sha256) VALUES (@sha)", ("sha", pool.ManifestSha256));
        foreach (var a in pool.Advertisers)
            await Exec(conn, tx,
                "INSERT INTO held_advertiser VALUES (@id,@name,@cc,@city,@url,@sha,@ver,@qual,@contact)",
                ("id", a.CanonicalId), ("name", a.Name), ("cc", a.CountryCode), ("city", a.City), ("url", a.EntityUrl),
                ("sha", a.EntitySha256), ("ver", a.VerificationStatus), ("qual", a.CommercialQualification), ("contact", a.MayContact));
        foreach (var c in pool.Creators)
            await Exec(conn, tx,
                "INSERT INTO held_creator VALUES (@id,@title,@lang,@cc,@city,@rss,@prov,@aud,@qual,@contact,@flags)",
                ("id", c.CanonicalId), ("title", c.Title), ("lang", c.Language), ("cc", c.PublisherCountryCode),
                ("city", c.PublisherCity), ("rss", c.CanonicalRssUrl), ("prov", c.ProvenanceStatus), ("aud", c.AudienceGeography),
                ("qual", c.Qualification), ("contact", c.MayContact), ("flags", c.SuitabilityFlags.ToArray()));
        foreach (var p in pool.Pairings)
            await Exec(conn, tx,
                "INSERT INTO held_pairing VALUES (@id,@adv,@cre,@fit,@score,@dec,@flags,@status,@dispatch)",
                ("id", p.PairingId), ("adv", p.AdvertiserId), ("cre", p.CreatorId), ("fit", p.TopicFit), ("score", p.TopicScore),
                ("dec", p.SuitabilityDecision), ("flags", p.SuitabilityFlags.ToArray()), ("status", p.Status), ("dispatch", p.MayDispatch));
        await tx.CommitAsync();
        return true;
    }

    /// <summary>Reads the pool back through the database; rows are ordered for determinism.</summary>
    public async Task<HeldPool> ReadAsync()
    {
        await using var conn = new NpgsqlConnection(Scoped);
        await conn.OpenAsync();
        string sha;
        await using (var meta = new NpgsqlCommand("SELECT manifest_sha256 FROM held_pool_meta", conn))
            sha = (string?)await meta.ExecuteScalarAsync()
                ?? throw new HeldPoolRejectedException("POOL_INCOMPLETE", "store holds no manifest");

        var advertisers = new List<HeldAdvertiserRecord>();
        await using (var cmd = new NpgsqlCommand("SELECT * FROM held_advertiser ORDER BY canonical_id", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                advertisers.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.GetString(5), r.GetString(6), r.GetString(7), r.GetBoolean(8)));

        var creators = new List<HeldCreatorRecord>();
        await using (var cmd = new NpgsqlCommand("SELECT * FROM held_creator ORDER BY canonical_id", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                creators.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8), r.GetBoolean(9), r.GetFieldValue<string[]>(10)));

        var pairings = new List<HeldPairingRecord>();
        await using (var cmd = new NpgsqlCommand("SELECT * FROM held_pairing ORDER BY pairing_id", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                pairings.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4),
                    r.GetString(5), r.GetFieldValue<string[]>(6), r.GetString(7), r.GetBoolean(8)));

        return new(sha, advertisers, creators, pairings);
    }

    /// <summary>
    /// Persists evaluations immutably. An identical evaluation is a no-op; a changed evaluation under
    /// unchanged IDs is refused (EVALUATION_CONFLICT). Returns the number of rows inserted.
    /// </summary>
    public async Task<int> SaveEvaluationsAsync(string manifestSha256, IReadOnlyList<HeldPairEvaluation> results)
    {
        await using var conn = new NpgsqlConnection(Scoped);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var inserted = 0;
        foreach (var e in results)
        {
            var json = HeldPoolCompatibility.EvaluationJson(e);
            var digest = HeldPoolCompatibility.HashText(json);
            string? existing;
            await using (var q = new NpgsqlCommand("SELECT evaluation_digest FROM held_evaluation WHERE pairing_id = @id", conn, tx))
            {
                q.Parameters.AddWithValue("id", e.PairingId);
                existing = (string?)await q.ExecuteScalarAsync();
            }
            if (existing is not null)
            {
                if (existing != digest)
                    throw new HeldPoolRejectedException("EVALUATION_CONFLICT", $"{e.PairingId} changed evaluation under unchanged ids");
                continue;
            }
            await Exec(conn, tx, "INSERT INTO held_evaluation VALUES (@id,@sha,@adv,@cre,@digest,@json)",
                ("id", e.PairingId), ("sha", manifestSha256), ("adv", e.AdvertiserId), ("cre", e.CreatorId),
                ("digest", digest), ("json", json));
            inserted++;
        }
        await tx.CommitAsync();
        return inserted;
    }

    /// <summary>Reads stored evaluations; each stored JSON must still hash to its stored digest.</summary>
    public async Task<IReadOnlyList<StoredEvaluation>> ReadEvaluationsAsync()
    {
        await using var conn = new NpgsqlConnection(Scoped);
        await conn.OpenAsync();
        var list = new List<StoredEvaluation>();
        await using var cmd = new NpgsqlCommand(
            "SELECT pairing_id, advertiser_id, creator_id, evaluation_digest, evaluation_json FROM held_evaluation ORDER BY pairing_id", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var json = r.GetString(4);
            if (HeldPoolCompatibility.HashText(json) != r.GetString(3))
                throw new HeldPoolRejectedException("EVALUATION_PAYLOAD_MISMATCH", r.GetString(0));
            var e = System.Text.Json.JsonSerializer.Deserialize<HeldPairEvaluation>(json)
                ?? throw new HeldPoolRejectedException("MALFORMED_RECORD", r.GetString(0));
            if (e.PairingId != r.GetString(0) || e.AdvertiserId != r.GetString(1) || e.CreatorId != r.GetString(2))
                throw new HeldPoolRejectedException("EVALUATION_PAYLOAD_MISMATCH", r.GetString(0));
            list.Add(new StoredEvaluation(e, r.GetString(3)));
        }
        return list;
    }

    /// <summary>
    /// Records one human review decision. An identical retry is a no-op (returns false); any other
    /// payload for the same review or pairing is refused (REVIEW_CONFLICT). Fails closed on DB errors.
    /// </summary>
    public async Task<bool> RecordReviewAsync(HeldReviewDecision d)
    {
        var fingerprint = HeldReviewRules.Fingerprint(d);
        await using var conn = new NpgsqlConnection(Scoped);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var existing = new NpgsqlCommand(
            "SELECT payload_fingerprint FROM held_review_decision WHERE review_id = @id OR pairing_id = @pairing", conn, tx))
        {
            existing.Parameters.AddWithValue("id", d.ReviewId);
            existing.Parameters.AddWithValue("pairing", d.PairingId);
            var stored = new List<string>();
            await using (var r = await existing.ExecuteReaderAsync())
                while (await r.ReadAsync()) stored.Add(r.GetString(0));
            if (stored.Count > 0)
            {
                await tx.RollbackAsync();
                if (stored.Count == 1 && stored[0] == fingerprint) return false;
                throw new HeldPoolRejectedException("REVIEW_CONFLICT", "a different decision already exists for this review or pairing");
            }
        }
        var dims = System.Text.Json.JsonSerializer.Serialize(
            HeldReviewRules.Dimensions(d).ToDictionary(x => x.Name, x => x.Dimension));
        await Exec(conn, tx,
            "INSERT INTO held_review_decision VALUES (@id,@sha,@pairing,@adv,@cre,@digest,@kind,@ref,@decision,@at,@aud,@dims,@fp)",
            ("id", d.ReviewId), ("sha", d.ManifestSha256), ("pairing", d.PairingId), ("adv", d.AdvertiserId),
            ("cre", d.CreatorId), ("digest", d.EvaluationDigest), ("kind", d.ReviewerKind), ("ref", d.ReviewerRef), ("decision", d.Decision),
            ("at", d.DecidedAt.UtcDateTime), ("aud", d.Audience.Status), ("dims", dims), ("fp", fingerprint));
        await tx.CommitAsync();
        return true;
    }

    public async Task<IReadOnlyList<HeldReviewDecision>> ReadReviewsAsync()
    {
        await using var conn = new NpgsqlConnection(Scoped);
        await conn.OpenAsync();
        var list = new List<HeldReviewDecision>();
        await using var cmd = new NpgsqlCommand(
            "SELECT review_id, manifest_sha256, pairing_id, advertiser_id, creator_id, evaluation_digest, reviewer_kind, reviewer_ref, decision, decided_at, dimensions_json, payload_fingerprint FROM held_review_decision ORDER BY review_id", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var dims = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, HeldReviewDimension>>(r.GetString(10))
                ?? throw new HeldPoolRejectedException("MALFORMED_RECORD", "review dimensions");
            var d = new HeldReviewDecision(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
                r.GetString(7), r.GetString(8), new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(9), DateTimeKind.Utc)),
                dims["geography"], dims["category"], dims["audience"], dims["sponsorship"], dims["brand"], dims["inventory"], dims["relationship"]);
            // Stored payload must still match its own fingerprint.
            if (HeldReviewRules.Fingerprint(d) != r.GetString(11))
                throw new HeldPoolRejectedException("REVIEW_PAYLOAD_MISMATCH", d.ReviewId);
            list.Add(d);
        }
        return list;
    }

    /// <summary>Order-independent payload fingerprint used to verify replays.</summary>
    public static string Fingerprint(HeldPool pool)
    {
        static string J(string[] xs) => string.Join(",", xs.OrderBy(x => x, StringComparer.Ordinal));
        var lines = new List<string> { "m|" + pool.ManifestSha256 };
        lines.AddRange(pool.Advertisers.Select(a => $"a|{a.CanonicalId}|{a.Name}|{a.CountryCode}|{a.City}|{a.EntityUrl}|{a.EntitySha256}|{a.VerificationStatus}|{a.CommercialQualification}|{a.MayContact}"));
        lines.AddRange(pool.Creators.Select(c => $"c|{c.CanonicalId}|{c.Title}|{c.Language}|{c.PublisherCountryCode}|{c.PublisherCity}|{c.CanonicalRssUrl}|{c.ProvenanceStatus}|{c.AudienceGeography}|{c.Qualification}|{c.MayContact}|{J(c.SuitabilityFlags.ToArray())}"));
        lines.AddRange(pool.Pairings.Select(p => $"p|{p.PairingId}|{p.AdvertiserId}|{p.CreatorId}|{p.TopicFit}|{p.TopicScore}|{p.SuitabilityDecision}|{J(p.SuitabilityFlags.ToArray())}|{p.Status}|{p.MayDispatch}"));
        lines.Sort(StringComparer.Ordinal);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines)))).ToLowerInvariant();
    }

    /// <summary>Raw SQL hook used only by injection tests.</summary>
    public async Task<int> ExecuteRawAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Scoped);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task Exec(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }
}
