using System.Security.Claims;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-019 Task 7 on real PostgreSQL: retained unmatched demand meets supply that becomes effectively available again
// (an expired hold), and the automatic pass forms exactly one match for human review, without a staff click.
public sealed class LatentReconsiderationAutoPostgresTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly BlissAuthenticationOptions Auth = new()
    {
        Enabled = true, SupabaseEnabled = true, Authority = "https://issuer.example",
        StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
        ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
    };
    private static T Staff<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
                new Claim("roles", "bliss.operator", ClaimValueTypes.String, Auth.Authority, Auth.Authority) }, "test", "name", "roles")) } };
        return controller;
    }
    private static JsonElement Body(IActionResult r) => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, Web);
    private static int Status(IActionResult r) => Assert.IsAssignableFrom<IStatusCodeActionResult>(r).StatusCode ?? 200;

    [Fact]
    public void Automatic_pass_is_default_off_and_needs_both_flags()
    {
        IConfiguration Config(params (string, string)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(x => x.Item1, x => (string?)x.Item2)).Build();
        Assert.False(LatentReconsiderationMission.Enabled(Config()));
        Assert.False(LatentReconsiderationMission.Enabled(Config((StaffLatentDemandController.EnabledKey, "true"))));
        Assert.False(LatentReconsiderationMission.Enabled(Config((LatentReconsiderationMission.AutoEnabledKey, "true"))));
        Assert.True(LatentReconsiderationMission.Enabled(Config((StaffLatentDemandController.EnabledKey, "true"), (LatentReconsiderationMission.AutoEnabledKey, "true"))));
        Assert.Equal(15, LatentReconsiderationMission.IntervalMinutes(Config()));
        Assert.Equal(1, LatentReconsiderationMission.IntervalMinutes(Config((LatentReconsiderationMission.IntervalKey, "0"))));
        Assert.Equal(1440, LatentReconsiderationMission.IntervalMinutes(Config((LatentReconsiderationMission.IntervalKey, "99999"))));
        const string status = "/api/internal/commercial-opportunities/reconsideration/auto-status";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(status)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(status), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(status), staffCreativePreparationEnabled: true));
    }

    [Fact]
    public async Task Signal_coalesces_and_reports_the_event()
    {
        var signal = new LatentReconsiderationSignal();
        Assert.Null(await signal.WaitAsync(TimeSpan.FromMilliseconds(10), default));
        signal.Notify("HOLD_RELEASED"); signal.Notify("HOLD_RELEASED");
        Assert.Equal("HOLD_RELEASED", await signal.WaitAsync(TimeSpan.FromMilliseconds(10), default));
        Assert.Null(await signal.WaitAsync(TimeSpan.FromMilliseconds(10), default));
    }

    [Fact]
    public void Failed_pass_is_never_reported_as_empty_or_successful()
    {
        var failed = LatentReconsiderationMission.FailedBeforeLoad(DateTime.UtcNow, "INTERVAL");
        Assert.Equal((LatentReconsiderationMission.Failed, false), (failed.Status, failed.Complete));
        Assert.Null(failed.Candidates); Assert.Null(failed.Formed); Assert.Empty(failed.FormedMatchIds);
    }

    [Fact]
    public void Shared_availability_rule_truth_table()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        Assert.True(InventoryHoldLedger.Available(InventoryHoldLedger.State.Free));
        Assert.False(InventoryHoldLedger.Available(InventoryHoldLedger.State.Held, a));
        Assert.True(InventoryHoldLedger.Available(InventoryHoldLedger.State.Held, a, a));
        Assert.False(InventoryHoldLedger.Available(InventoryHoldLedger.State.Held, a, b));
        Assert.False(InventoryHoldLedger.Available(InventoryHoldLedger.State.Exhausted, null, a));
        Assert.False(InventoryHoldLedger.Available(InventoryHoldLedger.State.Invalid, a, a));
    }

    [CampaignAuthorityPostgresFact]
    public async Task Expired_hold_makes_retained_demand_formable_automatically_exactly_once()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "latent_auto_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var on = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [StaffLatentDemandController.EnabledKey] = "true" }).Build();
            var now = DateTime.UtcNow.AddHours(-1);
            Guid advertiser = Guid.NewGuid(), program = Guid.NewGuid(), opportunity = Guid.NewGuid(), rule = Guid.NewGuid(),
                creator = Guid.NewGuid(), content = Guid.NewGuid(), slot = Guid.NewGuid(), workspace = Guid.NewGuid(), otherOffer = Guid.NewGuid();
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(
                    new Advertiser { Id = advertiser, Name = "Auto Advertiser", CountryCode = "PH", CreatedAt = now },
                    new AdvertiserProgram { Id = program, AdvertiserId = advertiser, Name = "Auto Program", Status = "ACTIVE" },
                    new AdvertiserOpportunity { Id = opportunity, AdvertiserProgramId = program, Name = "Retained demand", MarketCountryCode = "PH",
                        Language = "en", Status = "ACTIVE", AuthorityStatus = "VERIFIED" },
                    new RuleVersion { Id = rule, Version = "auto-" + rule.ToString("N"), Name = "Auto rules", IsActive = true, CreatedAt = now,
                        DocumentJson = """{"minAudienceSize":1000,"requireOpportunityMarketCountry":true,"requireLanguageOverlap":true,"prohibitedCategories":["tobacco"]}""" },
                    // Unknown audience: the rule keeps this REVIEW_REQUIRED; a human decides.
                    new Creator { Id = creator, Name = "Auto Creator", CountryCode = "PH", PrimaryLanguage = "en", AudienceSize = null,
                        AuthorityStatus = "VERIFIED", CreatedAt = now, UpdatedAt = now },
                    new ContentItem { Id = content, CreatorId = creator, ContentType = "VIDEO", Title = "Episode", CreatedAt = now },
                    new AdInventorySlot { Id = slot, ContentItemId = content, SlotType = "MID_ROLL", DurationSeconds = 30, IsAvailable = true },
                    new WeddingPlannerWorkspace { Id = workspace, AdvertiserId = advertiser, IsPrimary = true, Status = "ACTIVE", SourceSystem = "AUTO_TEST",
                        IdempotencyKey = "auto-" + workspace.ToString("N"), CreatedAt = now, UpdatedAt = now });
                await db.SaveChangesAsync();
            }
            // The creator's only slot, held for another offer: canonical Task 6 row (exact 72 h, OccurredAt = HeldAtUtc).
            async Task SetHold(DateTime heldAt)
            {
                await using var db = new BlissDbContext(options);
                db.WeddingPlannerAuditEvents.RemoveRange(db.WeddingPlannerAuditEvents.Where(x => x.Action == CommercialPlacementOffer.HoldAction));
                heldAt = DateTime.SpecifyKind(new DateTime(heldAt.Ticks - heldAt.Ticks % 10), DateTimeKind.Utc);
                var h = new CommercialPlacementOffer.Hold(CommercialPlacementOffer.HoldSchema, otherOffer, slot, 0, heldAt, heldAt + CommercialPlacementOffer.HoldDuration);
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = CommercialPlacementOffer.HoldId(slot, 0), AdvertiserId = advertiser,
                    WorkspaceId = workspace, Action = CommercialPlacementOffer.HoldAction, ActorType = "SYSTEM", ActorLabel = "fixture", Outcome = "HELD",
                    RequestId = slot.ToString("N"), Detail = CommercialPlacementOffer.HoldDetail(h), OccurredAt = heldAt });
                await db.SaveChangesAsync();
            }
            async Task<JsonElement> Reconsider()
            {
                await using var db = new BlissDbContext(options);
                return Body(await Staff(new StaffCommercialOpportunityController(db, Auth)).Reconsider(default));
            }
            async Task<LatentReconsiderationMission.PassSummary> Pass()
            {
                await using var db = new BlissDbContext(options);
                return await new LatentReconsiderationMission(db, new MatchFormationService(db, new MatchRuleEvaluationService(db))).RunPass(DateTime.UtcNow, "TEST", default);
            }
            async Task<CommercialReconsideration.Candidate?> Current()
            {
                await using var db = new BlissDbContext(options);
                return await StaffLatentDemandController.CurrentCandidate(db, opportunity, creator, default);
            }

            // All supply held: no candidate in the GET, in formation validation or in the automatic pass; nothing formed.
            await SetHold(DateTime.UtcNow.AddHours(-1));
            await using (var db = new BlissDbContext(options))
                Assert.Equal(InventoryHoldLedger.State.Held, (await CommercialPlacementOffer.Ledger(db, slot, DateTime.UtcNow, default)).State);
            var held = await Reconsider();
            Assert.Equal(0, held.GetProperty("supplyConsidered").GetInt32());
            Assert.Empty(held.GetProperty("candidates").EnumerateArray());
            Assert.Null(await Current());
            var idle = await Pass();
            Assert.Equal((LatentReconsiderationMission.Completed, true, (int?)0, (int?)0), (idle.Status, idle.Complete, idle.Candidates, idle.Formed));

            // The hold expires (past 72 h): the same slot is supply again everywhere.
            await SetHold(DateTime.UtcNow.AddHours(-80));
            var candidate = Assert.Single((await Reconsider()).GetProperty("candidates").EnumerateArray());
            Assert.Equal(candidate.GetProperty("evidenceSha256").GetString(), (await Current())?.EvidenceSha256);

            // Concurrent automatic passes: exactly one match and one durable formation run, keyed by the evidence hash.
            var passes = await Task.WhenAll(Pass(), Pass(), Pass());
            Assert.All(passes, p => Assert.Equal(LatentReconsiderationMission.Completed, p.Status));
            Assert.Equal(1, passes.Sum(p => p.Formed!.Value));
            await using (var db = new BlissDbContext(options))
            {
                var match = await db.BlissMatches.SingleAsync();
                Assert.Equal(("REVIEW_REQUIRED", creator, opportunity), (match.Status, match.CreatorId, match.AdvertiserOpportunityId));
                var run = await db.MatchFormationRuns.SingleAsync();
                Assert.Equal((LatentReconsiderationMission.SourceSystem, StaffLatentDemandController.FormationKey(candidate.GetProperty("evidenceSha256").GetString()!)),
                    (run.SourceSystem, run.IdempotencyKey));
                // Nothing commercial happened: no quote, no new hold or release.
                Assert.Equal(0, await db.Quotes.CountAsync());
                Assert.Equal(1, await db.WeddingPlannerAuditEvents.CountAsync());
            }
            // Retained pair is considered once: a later pass forms nothing new.
            var again = await Pass();
            Assert.Equal(((int?)0, (int?)0), (again.Candidates, again.Formed));

            // The automatically formed match goes through the same human review path.
            Guid matchId, evaluationId;
            await using (var db = new BlissDbContext(options))
            {
                matchId = (await db.BlissMatches.SingleAsync()).Id;
                evaluationId = await db.MatchEvaluationRuns.Where(x => x.BlissMatchId == matchId).Select(x => x.Id).SingleAsync();
            }
            await using (var db = new BlissDbContext(options))
            {
                var reviewed = Body(await Staff(new StaffLatentDemandController(db, Auth, on, new MatchFormationService(db, new MatchRuleEvaluationService(db)), new MatchReviewService(db)))
                    .Review(new(matchId, evaluationId, "APPROVE", "Reviewed the automatically surfaced pair.", true), default));
                Assert.Equal(("APPROVED", false), (reviewed.GetProperty("resultingMatchStatus").GetString(), reviewed.GetProperty("contacted").GetBoolean()));
            }
            await using (var db = new BlissDbContext(options))
            {
                var status = Body(await Staff(new StaffLatentDemandController(db, Auth, on, new MatchFormationService(db, new MatchRuleEvaluationService(db)), new MatchReviewService(db)))
                    .AutoStatus(new LatentReconsiderationSignal(), default));
                Assert.Equal((false, "READ", 1, true), (status.GetProperty("enabled").GetBoolean(), status.GetProperty("durable").GetProperty("status").GetString(),
                    status.GetProperty("durable").GetProperty("autoFormations").GetInt32(), status.GetProperty("reviewRequired").GetBoolean()));
                // Process status is labelled as such and, with no pass in this process, says so instead of showing zeros.
                Assert.Equal(("THIS_PROCESS_ONLY_NOT_DURABLE", "NO_PASS_RECORDED_IN_THIS_PROCESS", "UNKNOWN"),
                    (status.GetProperty("process").GetProperty("scope").GetString(), status.GetProperty("process").GetProperty("lastPassStatus").GetString(),
                     status.GetProperty("workerRegistered").GetString()));
            }
            // Factory revision reasons: a KNOWN market has no reason; an unobserved one says NOT_OBSERVED; only a missing
            // tracker reads TRACKER_NOT_AVAILABLE (Task 7 acceptance note).
            var tracker = new ResearchLeadsRevisionTracker();
            tracker.Observe(new ResearchLeadsRevision.Reading("PH", "KNOWN", null, "alpha.research-leads/v2", 4, new string('a', 64), DateTimeOffset.UtcNow, new string('e', 64)));
            foreach (var (withTracker, market, status, reason) in new[] { (true, "PH", "KNOWN", (string?)null), (true, "RO", "UNKNOWN", "NOT_OBSERVED"),
                         (false, "PH", "UNKNOWN", "TRACKER_NOT_AVAILABLE") })
            {
                await using var db = new BlissDbContext(options);
                var status2 = Body(await Staff(new StaffLatentDemandController(db, Auth, on, new MatchFormationService(db, new MatchRuleEvaluationService(db)), new MatchReviewService(db)))
                    .AutoStatus(new LatentReconsiderationSignal(), default, withTracker ? tracker : null));
                var row = status2.GetProperty("factoryResearchRevision").GetProperty("markets").EnumerateArray().Single(x => x.GetProperty("market").GetString() == market);
                Assert.Equal((status, reason), (row.GetProperty("status").GetString(),
                    row.GetProperty("reason").ValueKind == JsonValueKind.Null ? null : row.GetProperty("reason").GetString()));
            }
            // Fail-closed pass (no active rule): SKIPPED with unknown (null) counts, never an empty successful pass.
            await using (var db = new BlissDbContext(options))
            {
                (await db.RuleVersions.SingleAsync()).IsActive = false; await db.SaveChangesAsync();
            }
            var skipped = await Pass();
            Assert.Equal((LatentReconsiderationMission.SkippedFailClosed, false), (skipped.Status, skipped.Complete));
            Assert.Null(skipped.Candidates); Assert.Null(skipped.Formed); Assert.Null(skipped.Deferred);
            var signal = new LatentReconsiderationSignal();
            signal.Record(skipped);
            await using (var db = new BlissDbContext(options))
            {
                var status = Body(await Staff(new StaffLatentDemandController(db, Auth, on, new MatchFormationService(db, new MatchRuleEvaluationService(db)), new MatchReviewService(db)))
                    .AutoStatus(signal, default));
                var process = status.GetProperty("process");
                Assert.Equal(LatentReconsiderationMission.SkippedFailClosed, process.GetProperty("lastPassStatus").GetString());
                Assert.Equal(JsonValueKind.Null, process.GetProperty("lastPass").GetProperty("candidates").ValueKind);
                Assert.Equal(1, status.GetProperty("durable").GetProperty("autoFormations").GetInt32());
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
