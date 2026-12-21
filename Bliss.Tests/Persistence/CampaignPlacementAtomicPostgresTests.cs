using System.Data;
using Bliss.Api.Operations;
using Bliss.Domain.Common;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Tests.Persistence;

public sealed class CampaignPlacementAtomicPostgresTests
{
    private static readonly Guid BrazilSlotId = Guid.Parse("99999999-9999-9999-9999-999999999997");

    private static CampaignPlacementCommand Command(string key, Guid slot) => new(
        "ATOMIC_FIXTURE", key, "TEST_OPERATOR", Phase2DataSeeder.MatchBrazilApprovedId,
        Phase2DataSeeder.Campaign2Id, Phase2DataSeeder.BrazilContentId, slot);

    private static CampaignPlacementService Service(BlissDbContext db) => new(db, new PlacementInventoryGuard(db));

    [CampaignAuthorityPostgresFact]
    public async Task Staging_rollback_distributed_intents_and_overlapping_replay_use_the_canonical_postgres_writer()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        Assert.True(builder.Host is "localhost" or "127.0.0.1" or "::1", "Disposable loopback PostgreSQL required.");
        var database = "placement_atomic_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            builder.Database = database;
            var options = new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(builder.ConnectionString).Options;
            await using (var seed = new BlissDbContext(options))
            {
                await seed.Database.MigrateAsync();
                await new Phase1DataSeeder(seed).SeedAsync();
                await new Phase2DataSeeder(seed).SeedAsync();
            }
            await RejectUnsafeTransactions(options);
            await RollbackRelatedWrites(options);
            await DistributedIntents(options);
            await OverlappingReplay(options);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task RejectUnsafeTransactions(DbContextOptions<BlissDbContext> options)
    {
        await using var db = new BlissDbContext(options);
        var service = Service(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareAsync(Command("missing-tx", BrazilSlotId)));
        foreach (var isolation in new[] { IsolationLevel.ReadCommitted, IsolationLevel.RepeatableRead })
        {
            await using var tx = await db.Database.BeginTransactionAsync(isolation);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareAsync(Command("unsafe-stage", BrazilSlotId)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.BindAsync(Command("unsafe-bind", BrazilSlotId)));
            Assert.Empty(db.ChangeTracker.Entries());
            await tx.RollbackAsync();
        }
        Assert.Equal(0, await db.CampaignPlacementRuns.CountAsync());
    }

    private static async Task RollbackRelatedWrites(DbContextOptions<BlissDbContext> options)
    {
        int before;
        string originalName;
        await using (var db = new BlissDbContext(options))
        {
            before = await db.CampaignPlacements.CountAsync();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var campaign = await db.Campaigns.SingleAsync(x => x.Id == Phase2DataSeeder.Campaign2Id);
            originalName = campaign.Name;
            campaign.Name = "Synthetic related change";
            var result = await Service(db).PrepareAsync(Command("rolled-back", BrazilSlotId));
            Assert.False(result.IsReplay);
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.CampaignPlacementRuns.CountAsync());
            await tx.RollbackAsync();
        }
        await using var check = new BlissDbContext(options);
        Assert.Equal(before, await check.CampaignPlacements.CountAsync());
        Assert.Equal(0, await check.CampaignPlacementRuns.CountAsync());
        var restored = await check.Campaigns.SingleAsync(x => x.Id == Phase2DataSeeder.Campaign2Id);
        Assert.Null(restored.AdvertiserOpportunityId);
        Assert.Equal(originalName, restored.Name);
        Assert.False((await Service(check).BindAsync(Command("rolled-back", BrazilSlotId))).IsReplay);
    }

    private static async Task<Guid> FreshSlot(DbContextOptions<BlissDbContext> options)
    {
        await using var db = new BlissDbContext(options);
        var id = Guid.NewGuid();
        db.AdInventorySlots.Add(new AdInventorySlot
        {
            Id = id, ContentItemId = Phase2DataSeeder.BrazilContentId,
            SlotType = InventorySlotTypes.CornerOverlay, StartSecond = 40, DurationSeconds = 30, IsAvailable = true
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task DistributedIntents(DbContextOptions<BlissDbContext> options)
    {
        var slots = new[] { await FreshSlot(options), await FreshSlot(options), await FreshSlot(options) };
        foreach (var slot in slots)
        {
            await using var db = new BlissDbContext(options);
            var first = await Service(db).BindAsync(Command("distributed-" + slot, slot));
            var replay = await Service(db).BindAsync(Command("distributed-" + slot, slot));
            Assert.False(first.IsReplay);
            Assert.True(replay.IsReplay);
            Assert.Equal(first.RunId, replay.RunId);
        }
        await using var check = new BlissDbContext(options);
        Assert.Equal(3, await check.CampaignPlacements.CountAsync(x => slots.Contains(x.AdInventorySlotId)));
        Assert.Equal(3, await check.CampaignPlacementRuns.CountAsync(x => slots.Contains(x.AdInventorySlotId)));
    }

    private static async Task OverlappingReplay(DbContextOptions<BlissDbContext> options)
    {
        for (var round = 0; round < 4; round++)
        {
            var first = Command("overlap-" + round, await FreshSlot(options));
            var second = round < 2 ? first : first with { AdInventorySlotId = await FreshSlot(options) };
            var firstWins = round % 2 == 0;
            await using (var a = new BlissDbContext(options))
            await using (var b = new BlissDbContext(options))
            {
                await using var txA = await a.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                await using var txB = await b.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                Assert.False((await Service(a).PrepareAsync(first)).IsReplay);
                Assert.False((await Service(b).PrepareAsync(second)).IsReplay);
                var winner = firstWins ? a : b;
                var loser = firstWins ? b : a;
                await winner.SaveChangesAsync();
                await (firstWins ? txA : txB).CommitAsync();
                var failure = await Record.ExceptionAsync(async () =>
                {
                    await loser.SaveChangesAsync();
                    await (firstWins ? txB : txA).CommitAsync();
                });
                Assert.NotNull(failure);
                Assert.True(CommercialPlacementOffer.Contention(failure));
                await (firstWins ? txB : txA).RollbackAsync();
            }
            await using var check = new BlissDbContext(options);
            var accepted = firstWins ? first : second;
            var refused = firstWins ? second : first;
            var replay = await Service(check).BindAsync(accepted);
            Assert.True(replay.IsReplay);
            if (round < 2)
                Assert.Equal(replay.RunId, (await Service(check).BindAsync(refused)).RunId);
            else
                await Assert.ThrowsAsync<PlacementIdempotencyConflictException>(() => Service(check).BindAsync(refused));
            Assert.Equal(1, await check.CampaignPlacementRuns.CountAsync(x => x.IdempotencyKey == first.IdempotencyKey));
            Assert.Equal(1, await check.CampaignPlacements.CountAsync(x =>
                x.AdInventorySlotId == first.AdInventorySlotId || x.AdInventorySlotId == second.AdInventorySlotId));
        }
    }
}
