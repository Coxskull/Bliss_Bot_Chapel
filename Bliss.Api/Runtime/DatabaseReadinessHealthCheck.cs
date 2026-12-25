using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bliss.Api.Runtime;

public sealed class DatabaseReadinessHealthCheck(
    IServiceScopeFactory scopeFactory) : IHealthCheck
{
    public const string PendingMigrationsKey = "pendingMigrations";

    public static IReadOnlyList<string> PendingMigrations(HealthReportEntry? entry) =>
        entry is { } e && e.Data.TryGetValue(PendingMigrationsKey, out var value) && value is string[] ids ? ids : [];

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
            var connected = await db.Database.CanConnectAsync(cancellationToken);
            if (!connected)
                return HealthCheckResult.Unhealthy("Database connection failed.");
            if (!db.Database.IsRelational())
                return HealthCheckResult.Unhealthy("A relational application database is required.");
            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToArray();
            if (pending.Length > 0)
                // Same status and description as before. The exact pending IDs (read from __EFMigrationsHistory, no write)
                // travel only in Data, which the public health writer does not serialize; the staff runtime status shows them.
                return HealthCheckResult.Unhealthy("Application database migrations are pending.",
                    data: new Dictionary<string, object> { [PendingMigrationsKey] = pending });
            return HealthCheckResult.Healthy("Database connection succeeded and application migrations are current.");
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Unhealthy(
                $"Database readiness check failed ({exception.GetType().Name}).");
        }
    }
}
