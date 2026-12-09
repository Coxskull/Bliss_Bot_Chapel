using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Migrations;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Real PostgreSQL: the exact migration SQL, content-scoped inventory ranking, ownership FK, the revocation
// CHECK (no NULL loophole) and the append-only trigger. Disposable schema only; no hosted database.
public sealed class CreatorIndustryEvidencePostgresTests
{
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [CampaignAuthorityPostgresFact]
    public async Task Migration_scopes_inventory_enforces_ownership_and_keeps_evidence_append_only()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "industry_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var now = DateTime.UtcNow;
            Guid a = Guid.NewGuid(), b = Guid.NewGuid(), a1 = Guid.NewGuid(), a2 = Guid.NewGuid(), b1 = Guid.NewGuid();
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(
                    new Creator { Id = a, Name = "Creator A", CountryCode = "PH", AuthorityStatus = "VERIFIED", CreatedAt = now, UpdatedAt = now },
                    new Creator { Id = b, Name = "Creator B", CountryCode = "PH", AuthorityStatus = "VERIFIED", CreatedAt = now, UpdatedAt = now },
                    new ContentItem { Id = a1, CreatorId = a, ContentType = "VIDEO", Title = "A1", CreatedAt = now },
                    new ContentItem { Id = a2, CreatorId = a, ContentType = "VIDEO", Title = "A2", CreatedAt = now },
                    new ContentItem { Id = b1, CreatorId = b, ContentType = "VIDEO", Title = "B1", CreatedAt = now },
                    new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = a1, SlotType = "MID_ROLL", IsAvailable = true },
                    new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = a1, SlotType = "POST_ROLL", IsAvailable = true },
                    new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = a2, SlotType = "MID_ROLL", IsAvailable = true },
                    new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = b1, SlotType = "MID_ROLL", IsAvailable = true },
                    new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = b1, SlotType = "PRE_ROLL", IsAvailable = false });
                await db.SaveChangesAsync();
                // Raw Npgsql: the SQL contains regex quantifiers such as {64} that EF raw SQL would treat as format items.
                await using var up = new NpgsqlCommand(CreatorIndustryEvidence.UpSql, (NpgsqlConnection)db.Database.GetDbConnection());
                await db.Database.OpenConnectionAsync();
                await up.ExecuteNonQueryAsync();
                Assert.True(await CreatorIndustryEvidenceStore.SchemaPresent(db, default));
            }

            async Task<int> Exec(string sql)
            {
                await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return await cmd.ExecuteNonQueryAsync();
            }
            string Insert(Guid id, Guid creator, Guid? content, string industry) =>
                $"INSERT INTO \"CreatorIndustryEvidence\" (\"Id\",\"CreatorId\",\"ContentItemId\",\"Industry\",\"EvidenceReference\",\"EvidenceSha256\",\"ReviewerSubject\",\"ReviewedAt\") " +
                $"VALUES ('{id}','{creator}',{(content is null ? "NULL" : "'" + content + "'")},'{industry}','review/ref','{Sha}','staff',now())";

            // Content of another creator is refused by the composite ownership FK.
            var foreign = await Assert.ThrowsAsync<PostgresException>(() => Exec(Insert(Guid.NewGuid(), a, b1, "HOTEL")));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, foreign.SqlState);
            // OTHER is never storable.
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Exec(Insert(Guid.NewGuid(), a, null, "OTHER")))).SqlState);

            var scoped = Guid.NewGuid(); var wide = Guid.NewGuid();
            await Exec(Insert(scoped, a, a2, "HOTEL"));   // A: only content A2 (1 available slot)
            await Exec(Insert(wide, b, null, "HOTEL"));   // B: creator-wide (1 available of 2 slots)
            // One active row per creator and industry.
            Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() => Exec(Insert(Guid.NewGuid(), a, null, "HOTEL")))).SqlState);

            await using (var db = new BlissDbContext(options))
            {
                var ranked = await CreatorIndustryEvidenceStore.RankedAsync(db, "PH", "HOTEL", 5, default);
                Assert.Equal(new[] { (a, 1), (b, 1) }.OrderBy(x => x.Item1), ranked.Select(x => (x.CreatorId, x.AvailableSlots)).OrderBy(x => x.Item1));
                Assert.Empty(await CreatorIndustryEvidenceStore.RankedAsync(db, "PH", "FITNESS", 5, default));
                Assert.Empty(await CreatorIndustryEvidenceStore.RankedAsync(db, "RO", "HOTEL", 5, default));
            }

            // Revocation must be complete: NULL reviewer or reason cannot slip through the CHECK.
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
                Exec($"UPDATE \"CreatorIndustryEvidence\" SET \"RevokedAt\"=now() WHERE \"Id\"='{scoped}'"))).SqlState);
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
                Exec($"UPDATE \"CreatorIndustryEvidence\" SET \"RevokedAt\"=now(),\"RevokedBy\"='staff' WHERE \"Id\"='{scoped}'"))).SqlState);
            // Evidence content is immutable and rows cannot be deleted.
            await Assert.ThrowsAsync<PostgresException>(() => Exec($"UPDATE \"CreatorIndustryEvidence\" SET \"Industry\"='RETAIL' WHERE \"Id\"='{scoped}'"));
            await Assert.ThrowsAsync<PostgresException>(() => Exec($"DELETE FROM \"CreatorIndustryEvidence\" WHERE \"Id\"='{scoped}'"));
            Assert.Equal(1, await Exec($"UPDATE \"CreatorIndustryEvidence\" SET \"RevokedAt\"=now(),\"RevokedBy\"='staff',\"RevocationReason\"='wrong evidence' WHERE \"Id\"='{scoped}'"));
            // A revoked row is final.
            await Assert.ThrowsAsync<PostgresException>(() => Exec($"UPDATE \"CreatorIndustryEvidence\" SET \"RevocationReason\"='changed' WHERE \"Id\"='{scoped}'"));

            await using (var db = new BlissDbContext(options))
            {
                var ranked = await CreatorIndustryEvidenceStore.RankedAsync(db, "PH", "HOTEL", 5, default);
                Assert.Equal(b, Assert.Single(ranked).CreatorId);   // revoked evidence no longer ranks
            }
            await Exec(Insert(Guid.NewGuid(), a, null, "HOTEL"));   // replacement after revocation; creator-wide counts A1 + A2
            await using (var db = new BlissDbContext(options))
            {
                var ranked = await CreatorIndustryEvidenceStore.RankedAsync(db, "PH", "HOTEL", 5, default);
                Assert.Equal((a, 3), (ranked[0].CreatorId, ranked[0].AvailableSlots));
            }

            // AGM-015 T07: one declared-market rule across the market map, research-lead supply and industry evidence.
            // " ph\t" declares PH (CreatorMarketMap.CanonicalCountry); "PHL" only contains PH and is not a PH declaration.
            Guid spaced = Guid.NewGuid(), spacedItem = Guid.NewGuid(), longer = Guid.NewGuid(), longerItem = Guid.NewGuid();
            await using (var db = new BlissDbContext(options))
            {
                db.AddRange(
                    new Creator { Id = spaced, Name = "Creator S", CountryCode = " ph\t", AuthorityStatus = "VERIFIED", CreatedAt = now, UpdatedAt = now },
                    new Creator { Id = longer, Name = "Creator L", CountryCode = "PHL", AuthorityStatus = "VERIFIED", CreatedAt = now, UpdatedAt = now },
                    new ContentItem { Id = spacedItem, CreatorId = spaced, ContentType = "VIDEO", Title = "S1", CreatedAt = now },
                    new ContentItem { Id = longerItem, CreatorId = longer, ContentType = "VIDEO", Title = "L1", CreatedAt = now },
                    new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = spacedItem, SlotType = "MID_ROLL", IsAvailable = true },
                    new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = longerItem, SlotType = "MID_ROLL", IsAvailable = true });
                await db.SaveChangesAsync();
            }
            await Exec(Insert(Guid.NewGuid(), spaced, null, "HOTEL"));
            await Exec(Insert(Guid.NewGuid(), longer, null, "HOTEL"));
            await using (var db = new BlissDbContext(options))
            {
                var ranked = await CreatorIndustryEvidenceStore.RankedAsync(db, "PH", "HOTEL", 5, default);
                Assert.Contains(ranked, c => c.CreatorId == spaced && c.AvailableSlots == 1);
                Assert.DoesNotContain(ranked, c => c.CreatorId == longer);
                Assert.Equal(3, ranked.Count);
            }
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
