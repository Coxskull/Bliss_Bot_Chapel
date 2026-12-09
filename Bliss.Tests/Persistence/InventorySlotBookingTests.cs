using Bliss.Api.Operations;
using Bliss.Domain.Common;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-015 T04: one inventory slot is never planned for two campaigns, never while its flag is off, and never while the
// canonical hold ledger holds it for another advertiser's offer; a planned slot is booked for every availability reader.
// Synthetic seed data only; nothing is reserved for a real advertiser or creator.
public sealed class InventorySlotBookingTests
{
    private static readonly Guid BrazilSlotId = Guid.Parse("99999999-9999-9999-9999-999999999997");

    private static CampaignPlacementCommand Command(string key, Guid campaignId) => new("ControlledFixture", key, "TEST_OPERATOR",
        Phase2DataSeeder.MatchBrazilApprovedId, campaignId, Phase2DataSeeder.BrazilContentId, BrazilSlotId);

    private static async Task<BlissDbContext> SeedAsync()
    {
        var db = TestDb.CreateContext();
        await new Phase1DataSeeder(db).SeedAsync();
        await new Phase2DataSeeder(db).SeedAsync();
        return db;
    }

    // A second synthetic DRAFT campaign for the same approved opportunity: the only difference is the campaign.
    private static async Task<Guid> OtherCampaign(BlissDbContext db)
    {
        var id = Guid.NewGuid();
        db.Campaigns.Add(new Campaign { Id = id, AdvertiserOpportunityId = Phase2DataSeeder.OpportunityBrId, Name = "Synthetic second campaign",
            Status = EntityStatuses.Draft, AuthorityStatus = RecordAuthorityStatuses.SyntheticFixture, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> BrazilAdvertiser(BlissDbContext db) =>
        await db.AdvertiserOpportunities.Where(x => x.Id == Phase2DataSeeder.OpportunityBrId).Select(x => x.AdvertiserProgram.AdvertiserId).SingleAsync();

    // A real ledger hold, written exactly as an accepted offer writes it.
    private static async Task Hold(BlissDbContext db, Guid advertiserId, DateTime now)
    {
        var offer = new WeddingPlannerAuditEvent { Id = Guid.NewGuid(), AdvertiserId = advertiserId, WorkspaceId = Guid.NewGuid() };
        Assert.NotNull(await CommercialPlacementOffer.PlaceHold(db, offer, BrazilSlotId, "staff-subject", now, default));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_slot_planned_for_one_campaign_cannot_be_planned_for_another_and_nothing_is_written()
    {
        await using var db = await SeedAsync();
        var service = new CampaignPlacementService(db);
        var other = await OtherCampaign(db);
        var first = await service.BindAsync(Command("booking-first", Phase2DataSeeder.Campaign2Id));
        Assert.Equal("PLANNED", first.Outcome);
        var placements = await db.CampaignPlacements.CountAsync();
        var runs = await db.CampaignPlacementRuns.CountAsync();
        var refused = await Assert.ThrowsAsync<InventorySlotUnavailableException>(() => service.BindAsync(Command("booking-second", other)));
        Assert.Contains("another campaign", refused.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(placements, await db.CampaignPlacements.CountAsync());
        Assert.Equal(runs, await db.CampaignPlacementRuns.CountAsync());
        // The same campaign may still record another intent (Phase 7 behavior), and a replay stays a replay.
        Assert.False((await service.BindAsync(Command("booking-same-campaign", Phase2DataSeeder.Campaign2Id))).IsReplay);
        Assert.True((await service.BindAsync(Command("booking-first", Phase2DataSeeder.Campaign2Id))).IsReplay);
        // The slot flag is never changed by planning.
        Assert.True((await db.AdInventorySlots.SingleAsync(x => x.Id == BrazilSlotId)).IsAvailable);
    }

    [Fact]
    public async Task A_slot_whose_flag_is_off_is_never_planned()
    {
        await using var db = await SeedAsync();
        (await db.AdInventorySlots.SingleAsync(x => x.Id == BrazilSlotId)).IsAvailable = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InventorySlotUnavailableException>(() => new CampaignPlacementService(db).BindAsync(Command("flag-off", Phase2DataSeeder.Campaign2Id)));
        Assert.Equal(0, await db.CampaignPlacementRuns.CountAsync());
    }

    [Fact]
    public async Task The_hold_ledger_blocks_planning_for_another_advertiser_and_allows_the_holder()
    {
        var now = DateTime.UtcNow;
        await using (var db = await SeedAsync())
        {
            var guard = new PlacementInventoryGuard(db);
            var advertiser = await BrazilAdvertiser(db);
            Assert.Null(await guard.RefusalAsync(BrazilSlotId, advertiser, now, default));                       // Free
            await Hold(db, Guid.NewGuid(), now.AddMinutes(-1));                                                    // another advertiser
            Assert.Contains("another advertiser", await guard.RefusalAsync(BrazilSlotId, advertiser, now, default));
            await Assert.ThrowsAsync<InventorySlotUnavailableException>(() =>
                new CampaignPlacementService(db, guard).BindAsync(Command("held-other", Phase2DataSeeder.Campaign2Id)));
            Assert.Equal(0, await db.CampaignPlacementRuns.CountAsync());
            // Once the 72 h hold has expired the ledger no longer blocks.
            Assert.Null(await guard.RefusalAsync(BrazilSlotId, advertiser, now.AddHours(73), default));
        }
        await using (var db = await SeedAsync())
        {
            var guard = new PlacementInventoryGuard(db);
            var advertiser = await BrazilAdvertiser(db);
            await Hold(db, advertiser, now.AddMinutes(-1));                                                         // this advertiser's offer
            Assert.Null(await guard.RefusalAsync(BrazilSlotId, advertiser, now, default));
            Assert.Equal("PLANNED", (await new CampaignPlacementService(db, guard).BindAsync(Command("held-self", Phase2DataSeeder.Campaign2Id))).Outcome);
        }
        await using (var db = await SeedAsync())
        {
            // An unreadable ledger record fails closed.
            db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = Guid.NewGuid(), AdvertiserId = Guid.NewGuid(), WorkspaceId = Guid.NewGuid(),
                Action = CommercialPlacementOffer.HoldAction, ActorType = "SYSTEM", ActorLabel = "x", Outcome = "HELD", RequestId = BrazilSlotId.ToString("N"),
                Detail = "{not a hold}", OccurredAt = now.AddMinutes(-1) });
            await db.SaveChangesAsync();
            Assert.Contains("could not be verified", await new PlacementInventoryGuard(db).RefusalAsync(BrazilSlotId, await BrazilAdvertiser(db), now, default));
        }
    }

    [Fact]
    public async Task A_planned_slot_is_booked_for_quoting_offers_holds_and_supply_and_zero_is_reported_as_zero()
    {
        await using var db = await SeedAsync();
        var now = DateTime.UtcNow;
        Assert.True(await CommercialPlacementOffer.SlotEffectivelyAvailable(db, BrazilSlotId, Phase2DataSeeder.BrazilCreatorId, Phase2DataSeeder.BrazilContentId, now, default));
        Assert.Contains(BrazilSlotId, (await CommercialPlacementOffer.LedgerAvailableSlots(db, [BrazilSlotId], now, default))!);
        await new CampaignPlacementService(db).BindAsync(Command("booked", Phase2DataSeeder.Campaign2Id));
        Assert.False(await CommercialPlacementOffer.SlotEffectivelyAvailable(db, BrazilSlotId, Phase2DataSeeder.BrazilCreatorId, Phase2DataSeeder.BrazilContentId, now, default));
        // Truthful empty set (not null, not the slot): nothing placeable remains among the asked slots.
        Assert.Empty((await CommercialPlacementOffer.LedgerAvailableSlots(db, [BrazilSlotId], now, default))!);
        // Effective supply for reconsideration no longer counts this slot.
        var others = await db.AdInventorySlots.Where(x => x.ContentItem.CreatorId == Phase2DataSeeder.BrazilCreatorId && x.Id != BrazilSlotId && x.IsAvailable
            && !x.CampaignPlacements.Any(p => p.Status == "PLANNED")).CountAsync();
        var supply = await CommercialReconsideration.EffectiveSupply(db, [Phase2DataSeeder.BrazilCreatorId], now, default);
        Assert.Equal(others > 0, supply!.Contains(Phase2DataSeeder.BrazilCreatorId));
    }

    // Disposable PostgreSQL: two concurrent plans for one slot from different campaigns; exactly one commits.
    [CampaignAuthorityPostgresFact]
    public async Task Concurrent_plans_for_one_slot_commit_exactly_once_on_postgresql()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        Assert.True(builder.Host is "localhost" or "127.0.0.1" or "::1", "refuse a non-loopback PostgreSQL");
        var database = "slot_booking_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            builder.Database = database;
            var options = new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(builder.ConnectionString).Options;
            Guid other;
            await using (var db = new BlissDbContext(options))
            {
                await db.Database.MigrateAsync();
                await new Phase1DataSeeder(db).SeedAsync();
                await new Phase2DataSeeder(db).SeedAsync();
                other = await OtherCampaign(db);
            }
            for (var round = 0; round < 5; round++)
            {
                var slot = round == 0 ? BrazilSlotId : Guid.Empty;
                if (round > 0)
                {
                    // A fresh synthetic slot per round on the same content, so every round is a real race.
                    await using var db = new BlissDbContext(options);
                    slot = Guid.NewGuid();
                    db.AdInventorySlots.Add(new AdInventorySlot { Id = slot, ContentItemId = Phase2DataSeeder.BrazilContentId,
                        SlotType = InventorySlotTypes.CornerOverlay, StartSecond = 40 + round, DurationSeconds = 5, IsAvailable = true });
                    await db.SaveChangesAsync();
                }
                async Task<bool> Plan(Guid campaign, string key)
                {
                    await using var db = new BlissDbContext(options);
                    try
                    {
                        await new CampaignPlacementService(db, new PlacementInventoryGuard(db)).BindAsync(Command(key, campaign) with { AdInventorySlotId = slot });
                        return true;
                    }
                    catch (Exception e) when (e is InventorySlotUnavailableException || CommercialPlacementOffer.Contention(e)) { return false; }
                }
                var results = await Task.WhenAll(Plan(Phase2DataSeeder.Campaign2Id, $"race-a-{round}"), Plan(other, $"race-b-{round}"));
                Assert.Equal(1, results.Count(x => x));
                await using var check = new BlissDbContext(options);
                Assert.Equal(1, await check.CampaignPlacements.CountAsync(x => x.AdInventorySlotId == slot && x.Status == "PLANNED"));
                Assert.Equal(1, await check.CampaignPlacements.Where(x => x.AdInventorySlotId == slot && x.Status == "PLANNED").Select(x => x.CampaignId).Distinct().CountAsync());
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
