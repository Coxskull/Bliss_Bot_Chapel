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
            manifest_sha256 char(64) NOT NULL CHECK (manifest_sha256 ~ '^[0-9a-f]{64}$'));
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
            UNIQUE (advertiser_id, creator_id));
        """;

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
