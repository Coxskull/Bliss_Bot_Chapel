using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-ENG-INTEGRATION-REUSE-001: the v1 campaign binding is id \n name \n brief, so "Spring\nSale" + "Bright photo"
// and "Spring" + "Sale\nBright photo" hash identically. A row created before the single-line name guard must fail
// closed at every current consumer instead of presenting that digest as verified; its stored offer, acceptance and
// digest bytes are never rewritten or recomputed. Disposable PostgreSQL schema, fictional rows only; no provider,
// payment, Factory or network call is reachable.
public sealed class LegacyMultilineCampaignNamePostgresTests
{
    private const string LegacyName = "Spring\nSale", LegacyBrief = "Bright photo";
    private const string ResplitName = "Spring", ResplitBrief = "Sale\nBright photo";

    [Fact]
    public void Bound_digest_is_null_only_for_a_multiline_name_and_v1_bytes_are_unchanged()
    {
        var id = Guid.Parse("3f2b6c1e-0000-4000-8000-000000000001");
        Assert.Equal(StaffCreativePreparationController.CampaignDigest(id, LegacyName, LegacyBrief),
            StaffCreativePreparationController.CampaignDigest(id, ResplitName, ResplitBrief));     // the collision
        foreach (var name in new[] { LegacyName, "Spring\rSale", "Spring\r\nSale" })
            Assert.Null(StaffCreativePreparationController.BoundCampaignDigest(id, name, LegacyBrief));
        // Ordinary names, including multiline briefs, keep the exact v1 digest.
        Assert.Equal(StaffCreativePreparationController.CampaignDigest(id, ResplitName, ResplitBrief),
            StaffCreativePreparationController.BoundCampaignDigest(id, ResplitName, ResplitBrief));
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            id.ToString("D") + "\nFictional Campaign\nLine one.\nLine two."))).ToLowerInvariant();
        Assert.Equal(expected, StaffCreativePreparationController.BoundCampaignDigest(id, "Fictional Campaign", "Line one.\nLine two."));
    }

    [CampaignAuthorityPostgresFact]
    public async Task Legacy_multiline_name_row_fails_closed_at_acceptance_and_keeps_its_stored_bytes()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "legacy_name_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            await using (var db = new BlissDbContext(options))
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();

            // Control: an ordinary single-line name with a multiline brief is accepted as before.
            var (control, controlOffer, _) = await SeedAcceptedOffer(options, ResplitName, ResplitBrief);
            await using (var db = new BlissDbContext(options))
                Assert.NotNull(await StarterServiceOffer.CurrentAccepted(db, control, controlOffer, default));

            // Legacy: the same accepted-offer evidence on a row whose name predates the guard.
            var (legacy, legacyOffer, storedDetail) = await SeedAcceptedOffer(options, LegacyName, LegacyBrief);
            await using (var db = new BlissDbContext(options))
            {
                Assert.Null(await StarterServiceOffer.CurrentAccepted(db, legacy, legacyOffer, default));
                var row = await db.Campaigns.AsNoTracking().Include(x => x.AdvertiserOpportunity).SingleAsync(x => x.Id == legacy);
                Assert.Null(StaffCreativePreparationController.BoundCampaignDigest(legacy, row.Name, row.AdvertiserOpportunity!.Description!));
                // Historical evidence is preserved byte for byte; nothing was re-hashed or overwritten.
                var offer = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x => x.Id == legacyOffer);
                Assert.Equal(storedDetail, offer.Detail);
                Assert.Equal(StaffCreativePreparationController.CampaignDigest(legacy, LegacyName, LegacyBrief),
                    StarterServiceOffer.Parse(offer.Detail)!.CampaignDigest);
                Assert.Equal(ControlledAiService.Hash(storedDetail), (await db.WeddingPlannerAuditEvents.AsNoTracking()
                    .SingleAsync(x => x.Id == StarterServiceOffer.AcceptanceId(legacyOffer))).Detail);
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }

    // A current-shaped accepted Starter offer exactly as stored before the guard (digest computed with CampaignDigest).
    private static async Task<(Guid Campaign, Guid OfferId, string Detail)> SeedAcceptedOffer(
        DbContextOptions<BlissDbContext> options, string name, string brief)
    {
        var now = DateTime.UtcNow.AddHours(-1);
        Guid advertiser = Guid.NewGuid(), program = Guid.NewGuid(), opportunity = Guid.NewGuid(), campaign = Guid.NewGuid(), workspace = Guid.NewGuid();
        var customer = "legacy-fixture-" + campaign.ToString("N")[..8];
        var digest = StaffCreativePreparationController.CampaignDigest(campaign, name, brief);
        var detail = StarterServiceOffer.Serialize(new StarterServiceOffer.Terms(campaign, digest, StarterServiceOffer.CurrentScope,
            "Fictional fixture terms.", 14900, "usd", StarterServiceOffer.CurrentPackageVersion));
        var offerId = StarterServiceOffer.OfferId(campaign, digest);
        await using var db = new BlissDbContext(options);
        db.Add(new Advertiser { Id = advertiser, Name = "Fictional Legacy Advertiser", CountryCode = "PH", CreatedAt = now });
        db.Add(new AdvertiserProgram { Id = program, AdvertiserId = advertiser, Name = "Draft", ExternalProgramId = "alpha:customer-campaign-draft:v1", Status = "DRAFT" });
        db.Add(new AdvertiserOpportunity { Id = opportunity, AdvertiserProgramId = program, Name = name, Description = brief, Status = "DRAFT",
            AuthorityStatus = "UNVERIFIED", MarketCountryCode = "PH", Language = "en" });
        db.Add(new Campaign { Id = campaign, AdvertiserOpportunityId = opportunity, Name = name, Status = "DRAFT", AuthorityStatus = "UNVERIFIED", CreatedAt = now });
        db.Add(new WeddingPlannerWorkspace { Id = workspace, AdvertiserId = advertiser, IsPrimary = true, Status = "ACTIVE", SourceSystem = "LEGACY_NAME_TEST",
            IdempotencyKey = "legacy-name-" + workspace.ToString("N"), CreatedAt = now, UpdatedAt = now });
        db.Add(new AdvertiserAccountMembership { Id = Guid.NewGuid(), Subject = customer, AdvertiserId = advertiser, Status = "ACTIVE", CreatedAt = now });
        db.Add(new AdvertiserRegistrationReceipt { Id = Guid.NewGuid(), RequestKey = Guid.NewGuid(), Subject = customer, AdvertiserId = advertiser,
            RequestSha256 = new string('0', 64), PrivacyNoticeVersion = AdvertiserRegistrationController.PrivacyNoticeVersion,
            TermsVersion = AdvertiserRegistrationController.TermsVersion, ProcessingConsent = true, TermsAccepted = true, CreatedAt = now });
        db.Add(new WeddingPlannerAuditEvent { Id = offerId, AdvertiserId = advertiser, WorkspaceId = workspace, Action = StarterServiceOffer.OfferAction,
            ActorType = "OPERATOR", ActorLabel = "staff", Outcome = "OFFERED", Detail = detail, OccurredAt = now.AddMinutes(1) });
        db.Add(new WeddingPlannerAuditEvent { Id = StarterServiceOffer.AcceptanceId(offerId), AdvertiserId = advertiser, WorkspaceId = workspace,
            Action = StarterServiceOffer.AcceptAction, ActorType = "ADVERTISER", ActorLabel = customer, Outcome = "ACCEPTED",
            Detail = ControlledAiService.Hash(detail), OccurredAt = now.AddMinutes(2) });
        await db.SaveChangesAsync();
        return (campaign, offerId, detail);
    }
}
