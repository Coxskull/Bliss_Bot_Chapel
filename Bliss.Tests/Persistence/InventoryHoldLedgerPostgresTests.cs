using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Bliss.Tests.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-019 Task 6, real PostgreSQL (disposable schema; no live hold, payment or delivery): concurrent holds on one slot
// produce exactly one winner, expiry and explicit release free the slot for the next generation, concurrent releases
// produce one record, and a tampered ledger fails closed for every writer.
public sealed class InventoryHoldLedgerPostgresTests
{
    [CampaignAuthorityPostgresFact]
    public async Task Concurrent_holds_have_one_winner_and_expiry_release_and_tampering_are_exact()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "hold_ledger_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            Guid advertiser = Guid.NewGuid(), workspace = Guid.NewGuid(), slot = Guid.NewGuid();
            var t0 = DateTime.UtcNow;
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.Advertisers.Add(new Advertiser { Id = advertiser, Name = "Hold ledger fixture", CreatedAt = t0 });
                db.WeddingPlannerWorkspaces.Add(new WeddingPlannerWorkspace { Id = workspace, AdvertiserId = advertiser, IsPrimary = true, Status = "ACTIVE",
                    SourceSystem = "HOLD_TEST", IdempotencyKey = "hold-" + workspace.ToString("N"), CreatedAt = t0, UpdatedAt = t0 });
                await db.SaveChangesAsync();
            }
            WeddingPlannerAuditEvent Offer() => new() { Id = Guid.NewGuid(), AdvertiserId = advertiser, WorkspaceId = workspace };
            var offerA = Offer(); var offerB = Offer();

            // Two concurrent serializable transactions both see a free slot and both try to hold it: exactly one commits.
            await using var dbA = new BlissDbContext(options);
            await using var dbB = new BlissDbContext(options);
            await using var txA = await dbA.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await using var txB = await dbB.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            Assert.NotNull(await CommercialPlacementOffer.PlaceHold(dbA, offerA, slot, "staff-a", t0, default));
            Assert.NotNull(await CommercialPlacementOffer.PlaceHold(dbB, offerB, slot, "staff-b", t0, default));
            await dbA.SaveChangesAsync(); await txA.CommitAsync();
            var loser = await Record.ExceptionAsync(async () => { await dbB.SaveChangesAsync(); await txB.CommitAsync(); });
            Assert.NotNull(loser);
            Assert.True(CommercialPlacementOffer.Contention(loser!));

            await using (var db = new BlissDbContext(options))
            {
                var reading = await CommercialPlacementOffer.Ledger(db, slot, t0.AddHours(1), default);
                Assert.Equal((InventoryHoldLedger.State.Held, (Guid?)offerA.Id, 1), (reading.State, reading.Active?.OfferId, reading.Generations));
                // While held, nobody (including the same offer) can place another generation.
                Assert.Null(await CommercialPlacementOffer.PlaceHold(db, offerB, slot, "staff-b", t0.AddHours(1), default));
                // Only the holding offer can release it.
                Assert.Null(await CommercialPlacementOffer.ReleaseHold(db, offerB, slot, "ADVERTISER_WITHDREW", "staff-b", t0.AddHours(1), default));
                // Expiry frees it: generation 1 for offer B after 72 h.
                Assert.NotNull(await CommercialPlacementOffer.PlaceHold(db, offerB, slot, "staff-b", t0.AddHours(73), default));
                await db.SaveChangesAsync();
            }

            // Concurrent explicit releases of the same hold: one record.
            await using (var r1 = new BlissDbContext(options))
            await using (var r2 = new BlissDbContext(options))
            {
                await using var tx1 = await r1.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                await using var tx2 = await r2.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                Assert.NotNull(await CommercialPlacementOffer.ReleaseHold(r1, offerB, slot, "CREATOR_UNAVAILABLE", "staff-b", t0.AddHours(74), default));
                Assert.NotNull(await CommercialPlacementOffer.ReleaseHold(r2, offerB, slot, "OPERATOR_CORRECTION", "staff-c", t0.AddHours(74), default));
                await r1.SaveChangesAsync(); await tx1.CommitAsync();
                var second = await Record.ExceptionAsync(async () => { await r2.SaveChangesAsync(); await tx2.CommitAsync(); });
                Assert.True(second is not null && CommercialPlacementOffer.Contention(second));
            }

            await using (var db = new BlissDbContext(options))
            {
                var reading = await CommercialPlacementOffer.Ledger(db, slot, t0.AddHours(75), default);
                Assert.Equal(InventoryHoldLedger.State.Free, reading.State);
                Assert.Equal(new[] { "EXPIRED", "RELEASED" }, reading.Entries.Select(e => e.Status));
                Assert.Equal("CREATOR_UNAVAILABLE", reading.Entries[1].Release!.Reason);
                // Released early: generation 2 can be placed before generation 1 would have expired.
                Assert.NotNull(await CommercialPlacementOffer.PlaceHold(db, offerA, slot, "staff-a", t0.AddHours(75), default));
                await db.SaveChangesAsync();
                Assert.Equal((InventoryHoldLedger.State.Held, 3), ((await CommercialPlacementOffer.Ledger(db, slot, t0.AddHours(76), default)).State,
                    (await CommercialPlacementOffer.Ledger(db, slot, t0.AddHours(76), default)).Generations));
                Assert.Equal(1, await db.WeddingPlannerAuditEvents.CountAsync(x => x.Action == InventoryHoldLedger.ReleaseAction));
            }

            // Tampering: a release that matches no recorded hold makes the whole slot unreadable, and every writer refuses.
            await using (var db = new BlissDbContext(options))
            {
                var forged = InventoryHoldLedgerTests.ReleaseRow(slot, 9, offerA.Id, t0.AddHours(76));
                forged.AdvertiserId = advertiser; forged.WorkspaceId = workspace;
                db.WeddingPlannerAuditEvents.Add(forged);
                await db.SaveChangesAsync();
            }
            await using (var db = new BlissDbContext(options))
            {
                var reading = await CommercialPlacementOffer.Ledger(db, slot, t0.AddHours(200), default);
                Assert.Equal(InventoryHoldLedger.State.Invalid, reading.State);
                Assert.Null(await CommercialPlacementOffer.PlaceHold(db, offerB, slot, "staff-b", t0.AddHours(200), default));
                Assert.Null(await CommercialPlacementOffer.ReleaseHold(db, offerA, slot, "OPERATOR_CORRECTION", "staff-a", t0.AddHours(77), default));
                var (_, active) = await CommercialPlacementOffer.SlotHold(db, slot, t0.AddHours(200), default);
                Assert.Equal(Guid.Empty, active!.OfferId);
                // Read-only catalogs use the same eligibility in bulk: free, held and unreadable slots are told apart.
                var free = Guid.NewGuid();
                var states = await CommercialPlacementOffer.LedgerStates(db, [slot, free], t0.AddHours(200), default);
                Assert.Equal((InventoryHoldLedger.State.Invalid, InventoryHoldLedger.State.Free), (states[slot], states[free]));
            }
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
