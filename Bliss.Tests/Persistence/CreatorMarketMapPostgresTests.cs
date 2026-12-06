using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Real PostgreSQL (disposable schema): the supply side of the creator market map is one REPEATABLE READ, READ ONLY
// snapshot that counts only VERIFIED creators with effectively available inventory (available and not held by the
// commercial hold ledger) in the declared market, groups by declared language (absent stays UNKNOWN), and reports
// creators with no usable declared country as unattributed rather than assigning them a market.
public sealed class CreatorMarketMapPostgresTests
{
    [CampaignAuthorityPostgresFact]
    public async Task Supply_counts_declared_market_and_language_and_never_infers_unknowns()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "market_map_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var now = DateTime.UtcNow;
            Creator C(string? country, string? language, string status = "VERIFIED") => new()
                { Id = Guid.NewGuid(), Name = "Creator", CountryCode = country, PrimaryLanguage = language, AuthorityStatus = status, CreatedAt = now, UpdatedAt = now };
            var fil = C("PH", "FIL"); var en = C("ph", "en-PH"); var none = C("PH", null); var es = C("PH", "es");
            var unverified = C("PH", "fil", "UNVERIFIED"); var noSlot = C("PH", "fil"); var ro = C("RO", "ro"); var nowhere = C(null, "fil");
            var malformed = C("P1", "fil"); var legacy = C("PH", "English / Tagalog");
            var creators = new[] { fil, en, none, es, unverified, noSlot, ro, nowhere, malformed, legacy };
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(creators);
                foreach (var (creator, available, unavailable) in new[] { (fil, 2, 1), (en, 1, 0), (none, 1, 0), (es, 1, 0), (unverified, 3, 0),
                    (noSlot, 0, 2), (ro, 1, 0), (nowhere, 1, 0), (malformed, 1, 0), (legacy, 1, 0) })
                {
                    var item = new ContentItem { Id = Guid.NewGuid(), CreatorId = creator.Id, ContentType = "VIDEO", Title = "Item", CreatedAt = now };
                    db.Add(item);
                    for (var i = 0; i < available + unavailable; i++)
                        db.Add(new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = item.Id, SlotType = "MID_ROLL", IsAvailable = i < available });
                }
                // es's only slot carries an active commercial hold; fil's second slot carries an expired one.
                var advertiser = Guid.NewGuid(); var workspace = Guid.NewGuid();
                db.Add(new Advertiser { Id = advertiser, Name = "TEST Holds", CreatedAt = now });
                db.Add(new WeddingPlannerWorkspace { Id = workspace, AdvertiserId = advertiser, IsPrimary = true, Status = "ACTIVE", SourceSystem = "HOLD_TEST",
                    IdempotencyKey = "holds-" + workspace.ToString("N"), CreatedAt = now, UpdatedAt = now });
                await db.SaveChangesAsync();
                var esSlot = await db.AdInventorySlots.Where(x => x.ContentItem.CreatorId == es.Id).Select(x => x.Id).SingleAsync();
                var filSlot = await db.AdInventorySlots.Where(x => x.ContentItem.CreatorId == fil.Id && x.IsAvailable).OrderBy(x => x.Id).Select(x => x.Id).FirstAsync();
                foreach (var (slot, expires) in new[] { (esSlot, now.AddHours(48)), (filSlot, now.AddHours(-1)) })
                {
                    var h = new CommercialPlacementOffer.Hold(CommercialPlacementOffer.HoldSchema, Guid.NewGuid(), slot, 0, expires.AddHours(-72), expires);
                    db.Add(new WeddingPlannerAuditEvent { Id = CommercialPlacementOffer.HoldId(slot, 0), AdvertiserId = advertiser, WorkspaceId = workspace,
                        Action = CommercialPlacementOffer.HoldAction, ActorType = "SYSTEM", ActorLabel = "test", Outcome = "HELD",
                        RequestId = slot.ToString("N"), Detail = CommercialPlacementOffer.HoldDetail(h), OccurredAt = h.HeldAtUtc });
                }
                await db.SaveChangesAsync();
            }

            await using (var db = new BlissDbContext(options))
            {
                var snap = await CreatorMarketMap.ReadSupplyAsync(db, "PH", now, default);
                Assert.Equal("READ", snap.Status);
                var ph = snap.Market!;
                // fil (2, one with an expired hold), en ("ph" still declares PH), none, legacy: 4 creators, 5 slots. es is held (1 slot);
                // unverified, slot-less, other-market, missing and malformed-country creators are excluded from supply.
                Assert.Equal((4, 5, 1, 0, 0, false), (ph.Creators, ph.AvailableSlots, ph.HeldSlots, ph.ExhaustedSlots, ph.LedgerInvalidSlots, ph.LanguagesTruncated));
                var byLanguage = ph.ByLanguage.ToDictionary(l => l.Language);
                Assert.Equal(new[] { "UNKNOWN", "UNRECOGNIZED_DECLARATION", "en-ph", "fil" }, byLanguage.Keys.Order(StringComparer.Ordinal));
                Assert.Null(byLanguage["UNRECOGNIZED_DECLARATION"].MarketLanguage);   // legacy free text is never mapped
                Assert.Equal((1, 2, (bool?)true), (byLanguage["fil"].Creators, byLanguage["fil"].AvailableSlots, byLanguage["fil"].MarketLanguage));
                Assert.True(byLanguage["en-ph"].MarketLanguage);
                // Absent language is UNKNOWN: never assigned a market language.
                Assert.Null(byLanguage["UNKNOWN"].MarketLanguage);
                Assert.Equal(2, CreatorMarketMap.LocalLanguageCreators(ph));
                // Missing ("nowhere") and malformed ("P1") countries are reported, not attributed to a market; RO is out of scope.
                Assert.Equal(2, snap.UnattributedCreators);
                Assert.Null(db.Database.CurrentTransaction);   // the snapshot transaction is closed

                var roSupply = (await CreatorMarketMap.ReadSupplyAsync(db, "RO", now, default)).Market!;
                Assert.Equal((1, 1), (roSupply.Creators, roSupply.AvailableSlots));
                var co = (await CreatorMarketMap.ReadSupplyAsync(db, "CO", now, default)).Market!;
                Assert.Equal((0, 0, 0), (co.Creators, co.AvailableSlots, co.ByLanguage.Count));
                // After the hold on es expires, es counts again.
                var later = (await CreatorMarketMap.ReadSupplyAsync(db, "PH", now.AddHours(49), default)).Market!;
                Assert.Equal((5, 6, 0), (later.Creators, later.AvailableSlots, later.HeldSlots));
            }
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
