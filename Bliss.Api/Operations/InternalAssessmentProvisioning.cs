using System.Data;
using System.Text.Json;
using Bliss.Domain.Entities;
using Bliss.Domain.WeddingPlanner;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Operations;

// AGM-015 T02 (owner authorization 7508738600; ChatGPT review 7508844328): default-off, in-process, one-shot provisioning of the
// single internal Creative Academy assessment workspace through the existing Bliss service and database connection.
// Triggered only by ACADEMY_INTERNAL_ASSESSMENT_PROVISIONING = INSPECT | APPLY on the existing Railway service. It runs once
// at startup, prints exactly one non-secret receipt line, and then normal startup continues (no endpoint, no new secret).
// INSPECT never writes. APPLY creates the workspace only when nothing ambiguous exists, in one serializable transaction, and is
// idempotent: later boots re-verify and write nothing. It never sets ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID (activation is a
// separate decision) and never modifies an existing advertiser or workspace.
public static class InternalAssessmentProvisioning
{
    public const string ModeSetting = "ACADEMY_INTERNAL_ASSESSMENT_PROVISIONING";
    public const string Schema = "alpha.bliss-internal-assessment-provisioning/v1";
    public const string ReceiptPrefix = "T02_INTERNAL_ASSESSMENT_RECEIPT ";
    public static readonly Guid AdvertiserId = Guid.Parse("a1fa0215-0002-4000-8000-00000000a001");
    public static readonly Guid WorkspaceId = Guid.Parse("a1fa0215-0002-4000-8000-00000000b001");
    public const string AdvertiserName = "ALPHA INTERNAL - ACADEMY ASSESSMENT (NOT A CUSTOMER)";
    public const string AdvertiserDescription = "Alpha Global Media internal tenant for AGM-015 T02 Academy assessment of held artwork. Not a customer: never billed, contacted, registered or delivered to.";
    public const string SourceSystem = "ALPHA_INTERNAL_ASSESSMENT";
    public const string IdempotencyKey = "agm-015-t02-internal-academy-assessment-v1";
    public const string ProvisioningActor = "OWNER_AUTHORIZED_T02_PROVISIONING";

    public sealed record Candidate(Guid WorkspaceId, Guid AdvertiserId, string Status, string SourceSystem, bool ExactInternalAdvertiser, bool IsProvisioned);
    public sealed record Receipt(string Schema, string Mode, string Outcome, Guid ExpectedWorkspaceId, Guid ExpectedAdvertiserId, bool MigrationsCurrent,
        string Target, int Workspaces, int Advertisers, IReadOnlyList<Candidate> InternalCandidates, bool Created, string? ConfiguredWorkspace,
        string? LatestBrandDnaStatus, string? WorkspaceStatus, string At);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Line(Receipt receipt) => ReceiptPrefix + JsonSerializer.Serialize(receipt, Json);

    // Explicit internal provenance only (never customer names or contacts): the internal status, an internal source system,
    // or an advertiser named as Alpha internal. Anything matching besides the exact provisioned pair makes creation ambiguous.
    private static async Task<List<Candidate>> Inventory(BlissDbContext db, CancellationToken ct) =>
        (await db.WeddingPlannerWorkspaces.AsNoTracking()
            .Where(w => w.Status == WeddingPlannerStatuses.InternalAssessment || w.SourceSystem.ToUpper().Contains("INTERNAL")
                || (w.Advertiser.Name.ToUpper().Contains("ALPHA") && w.Advertiser.Name.ToUpper().Contains("INTERNAL")))
            .Select(w => new { w.Id, w.AdvertiserId, w.Status, w.SourceSystem, w.IdempotencyKey, w.IsPrimary, w.Advertiser.Name, w.Advertiser.Website,
                w.Advertiser.CountryCode, w.Advertiser.Description })
            .ToListAsync(ct))
        .Select(w =>
        {
            var exactAdvertiser = w.AdvertiserId == AdvertiserId && w.Name == AdvertiserName && w.Website is null && w.CountryCode is null
                && w.Description == AdvertiserDescription;
            return new Candidate(w.Id, w.AdvertiserId, w.Status, w.SourceSystem, exactAdvertiser,
                exactAdvertiser && w.Id == WorkspaceId && w.Status == WeddingPlannerStatuses.InternalAssessment && w.IsPrimary
                && w.SourceSystem == SourceSystem && w.IdempotencyKey == IdempotencyKey);
        }).OrderBy(x => x.WorkspaceId).ToList();

    public static async Task<Receipt> RunAsync(BlissDbContext db, string? mode, IConfiguration configuration, Func<CancellationToken, Task<bool>> migrationsCurrent,
        CancellationToken ct, DateTime? now = null)
    {
        var at = (now ?? DateTime.UtcNow).ToString("O");
        var requested = mode?.Trim();
        var configured = configuration[FactoryArtworkCustody.WorkspaceSetting]?.Trim();
        var configuredState = string.IsNullOrEmpty(configured) ? null
            : Guid.TryParseExact(configured, "D", out var cw) && cw == WorkspaceId ? "MATCHES_PROVISIONED" : "OTHER_OR_INVALID";
        Receipt Make(string outcome, bool current = false, string target = "NOT_CHECKED", int workspaces = 0, int advertisers = 0,
            IReadOnlyList<Candidate>? candidates = null, bool created = false, string? brand = null, string? status = null) =>
            new(Schema, requested is "INSPECT" or "APPLY" ? requested : "INVALID", outcome, WorkspaceId, AdvertiserId, current, target,
                workspaces, advertisers, candidates ?? [], created, configuredState, brand, status, at);

        if (requested is not ("INSPECT" or "APPLY")) return Make("REFUSED_INVALID_MODE");
        try
        {
            var target = Target(db, configuration);
            if (target == "MISMATCH") return Make("REFUSED_WRONG_TARGET", target: target);
            if (!await migrationsCurrent(ct)) return Make("REFUSED_MIGRATIONS_NOT_CURRENT", target: target);
            // Activation pointing elsewhere is a configuration conflict: never provision beside it.
            if (configuredState == "OTHER_OR_INVALID") return Make("REFUSED_CONFIGURED_WORKSPACE_CONFLICT", true, target);

            async Task<Receipt> Read(string outcome, bool created)
            {
                var candidates = await Inventory(db, ct);
                var workspace = await db.WeddingPlannerWorkspaces.AsNoTracking().Where(x => x.Id == WorkspaceId).Select(x => x.Status).SingleOrDefaultAsync(ct);
                var brand = await db.WeddingPlannerBrandDna.AsNoTracking().Where(x => x.WorkspaceId == WorkspaceId)
                    .OrderByDescending(x => x.Version).Select(x => x.Status).FirstOrDefaultAsync(ct);
                return Make(outcome, true, target, await db.WeddingPlannerWorkspaces.CountAsync(ct), await db.Advertisers.CountAsync(ct),
                    candidates, created, brand, workspace);
            }
            static string Classify(List<Candidate> candidates, bool idTaken) =>
                candidates.Count == 1 && candidates[0].IsProvisioned ? "PRESENT_VERIFIED"
                : candidates.Count == 0 && !idTaken ? "ABSENT"
                : "AMBIGUOUS_OR_CONFLICTING";

            var before = await Inventory(db, ct);
            var idTaken = await db.Advertisers.AnyAsync(x => x.Id == AdvertiserId, ct) || await db.WeddingPlannerWorkspaces.AnyAsync(x => x.Id == WorkspaceId
                || x.AdvertiserId == AdvertiserId || (x.SourceSystem == SourceSystem && x.IdempotencyKey == IdempotencyKey), ct);
            var state = Classify(before, idTaken && !(before.Count == 1 && before[0].IsProvisioned));
            if (requested == "INSPECT" || state != "ABSENT")
                return await Read(requested == "INSPECT" ? "INSPECT_" + state : state == "PRESENT_VERIFIED" ? "ALREADY_PRESENT_VERIFIED" : "REFUSED_" + state, false);

            // APPLY on a clean, unambiguous database: exactly one advertiser, workspace and opening audit event.
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
                // Re-check inside the transaction; a concurrent creator makes this a no-op.
                if ((await Inventory(db, ct)).Count == 0 && !await db.Advertisers.AnyAsync(x => x.Id == AdvertiserId, ct))
                {
                    var stamp = DateTime.UtcNow;
                    db.Advertisers.Add(new Advertiser { Id = AdvertiserId, Name = AdvertiserName, Description = AdvertiserDescription, CreatedAt = stamp });
                    db.WeddingPlannerWorkspaces.Add(new WeddingPlannerWorkspace { Id = WorkspaceId, AdvertiserId = AdvertiserId, IsPrimary = true,
                        Status = WeddingPlannerStatuses.InternalAssessment, SourceSystem = SourceSystem, IdempotencyKey = IdempotencyKey, CreatedAt = stamp, UpdatedAt = stamp });
                    db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = Guid.NewGuid(), AdvertiserId = AdvertiserId, WorkspaceId = WorkspaceId,
                        Action = WeddingPlannerAuditActions.WorkspaceOpened, ActorType = WeddingPlannerActorTypes.Operator, ActorLabel = ProvisioningActor,
                        Outcome = WeddingPlannerOutcomes.Created, Detail = "Internal Academy assessment workspace provisioned (AGM-015 T02). Not a customer.", OccurredAt = stamp });
                    await db.SaveChangesAsync(ct);
                }
                if (tx is not null) await tx.CommitAsync(ct);
            });
            db.ChangeTracker.Clear();
            var after = await Read("CREATED", true);
            return after.InternalCandidates.Count == 1 && after.InternalCandidates[0].IsProvisioned ? after : after with { Outcome = "REFUSED_POSTCONDITION_FAILED" };
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException or NpgsqlException or TimeoutException)
        {
            // Fixed category only: never echo SQL, connection or exception text.
            return Make("REFUSED_DATABASE_ERROR");
        }
    }

    // When the existing one-shot target pins are configured, the live connection must match them exactly.
    private static string Target(BlissDbContext db, IConfiguration configuration)
    {
        var host = configuration["BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"]; var name = configuration["BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"];
        if (string.IsNullOrWhiteSpace(host) && string.IsNullOrWhiteSpace(name)) return "NOT_PINNED";
        if (!db.Database.IsRelational()) return "MISMATCH";
        var builder = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
        return (string.IsNullOrWhiteSpace(host) || string.Equals(builder.Host, host.Trim(), StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(name) || string.Equals(builder.Database, name.Trim(), StringComparison.Ordinal)) ? "PINNED_MATCH" : "MISMATCH";
    }
}
