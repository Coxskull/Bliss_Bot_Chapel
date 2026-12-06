using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Real PostgreSQL (disposable schema): the supply side of the creator market map counts only VERIFIED creators
// with available inventory in the declared market, groups by declared language (absent stays UNKNOWN), and
// reports creators with no usable declared country as unattributed rather than assigning them a market.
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
            var creators = new[] { fil, en, none, es, unverified, noSlot, ro, nowhere };
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(creators);
                foreach (var (creator, available, unavailable) in new[] { (fil, 2, 1), (en, 1, 0), (none, 1, 0), (es, 1, 0), (unverified, 3, 0),
                    (noSlot, 0, 2), (ro, 1, 0), (nowhere, 1, 0) })
                {
                    var item = new ContentItem { Id = Guid.NewGuid(), CreatorId = creator.Id, ContentType = "VIDEO", Title = "Item", CreatedAt = now };
                    db.Add(item);
                    for (var i = 0; i < available + unavailable; i++)
                        db.Add(new AdInventorySlot { Id = Guid.NewGuid(), ContentItemId = item.Id, SlotType = "MID_ROLL", IsAvailable = i < available });
                }
                await db.SaveChangesAsync();
            }

            await using (var db = new BlissDbContext(options))
            {
                var ph = await CreatorMarketMap.ReadSupplyAsync(db, "PH", default);
                // fil, en (lower-case "ph" still declares PH), none, es: 4 creators, 5 available slots. Unverified, slot-less,
                // other-market and unattributed creators are excluded.
                Assert.Equal((4, 5, false), (ph.Creators, ph.AvailableSlots, ph.LanguagesTruncated));
                var byLanguage = ph.ByLanguage.ToDictionary(l => l.Language);
                Assert.Equal(new[] { "UNKNOWN", "en-ph", "es", "fil" }, byLanguage.Keys.Order(StringComparer.Ordinal));
                Assert.Equal((1, 2, (bool?)true), (byLanguage["fil"].Creators, byLanguage["fil"].AvailableSlots, byLanguage["fil"].MarketLanguage));
                Assert.True(byLanguage["en-ph"].MarketLanguage);
                Assert.False(byLanguage["es"].MarketLanguage);
                // Absent language is UNKNOWN: never assigned a market language.
                Assert.Null(byLanguage["UNKNOWN"].MarketLanguage);
                Assert.Equal(2, CreatorMarketMap.LocalLanguageCreators(ph));

                var roSupply = await CreatorMarketMap.ReadSupplyAsync(db, "RO", default);
                Assert.Equal((1, 1), (roSupply.Creators, roSupply.AvailableSlots));
                var co = await CreatorMarketMap.ReadSupplyAsync(db, "CO", default);
                Assert.Equal((0, 0, 0), (co.Creators, co.AvailableSlots, co.ByLanguage.Count));
                // The creator with no declared country is reported, not attributed to a market.
                Assert.Equal(1, await CreatorMarketMap.UnattributedAsync(db, default));
            }
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
