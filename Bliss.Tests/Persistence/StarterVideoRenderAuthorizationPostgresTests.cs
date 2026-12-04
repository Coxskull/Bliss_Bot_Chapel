using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Bliss.Tests.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// The one-render authorization is held in WeddingPlannerAuditEvents.Detail
// (varchar(2000)). Prove on real PostgreSQL that the full canonical form is
// refused by the column and the stored form persists and reloads to the exact
// canonical authorization and digest. Disposable schema; no render dispatch.
public sealed class StarterVideoRenderAuthorizationPostgresTests
{
    [CampaignAuthorityPostgresFact]
    public async Task Stored_authorization_persists_and_reloads_exactly_through_postgres()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "video_auth_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var a = StarterVideoRenderAuthorizationTests.Sample(new string('s', 128));
            var advertiser = Guid.NewGuid();
            WeddingPlannerAuditEvent Row(Guid id, string detail) => new()
            {
                Id = id, AdvertiserId = advertiser, WorkspaceId = a.WorkspaceId, Action = StarterVideoRenderAuthorization.Action,
                ActorType = "OWNER_ADMIN", ActorLabel = a.AuthorizedBy, Outcome = "AUTHORIZED_ONE_RENDER", Detail = detail, OccurredAt = DateTime.UtcNow
            };
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.Advertisers.Add(new Advertiser { Id = advertiser, Name = "Video authorization fixture", CreatedAt = DateTime.UtcNow });
                db.WeddingPlannerWorkspaces.Add(new WeddingPlannerWorkspace { Id = a.WorkspaceId, AdvertiserId = advertiser, IsPrimary = true,
                    Status = "ACTIVE", SourceSystem = "VIDEO_AUTH_TEST", IdempotencyKey = "video-auth-" + a.WorkspaceId.ToString("N"),
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
                // The previous behaviour: the full canonical form cannot be stored.
                db.WeddingPlannerAuditEvents.Add(Row(Guid.NewGuid(), StarterVideoRenderAuthorization.Canonical(a)!));
                var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                Assert.Equal("22001", Assert.IsType<PostgresException>(refused.InnerException).SqlState);
            }
            await using (var db = new BlissDbContext(options))
            {
                db.WeddingPlannerAuditEvents.Add(Row(a.AuthorizationId, StarterVideoRenderAuthorization.StoredDetail(a)!));
                await db.SaveChangesAsync();
            }
            await using (var db = new BlissDbContext(options))
            {
                var row = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x => x.Id == a.AuthorizationId);
                var loaded = StarterVideoRenderAuthorization.ParseStored(row.Detail);
                Assert.NotNull(loaded);
                Assert.Equal(a, loaded);
                Assert.True(StarterVideoRenderAuthorization.Matches(row, advertiser, a.WorkspaceId, loaded!));
                Assert.Equal(StarterVideoRenderAuthorization.Canonical(a), StarterVideoRenderAuthorization.Canonical(loaded));
                Assert.Equal(StarterVideoRenderAuthorization.Digest(a), StarterVideoRenderAuthorization.Digest(loaded!));
                Assert.Equal(StarterVideoRenderAuthorization.RenderBody(a), StarterVideoRenderAuthorization.RenderBody(loaded!));
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
