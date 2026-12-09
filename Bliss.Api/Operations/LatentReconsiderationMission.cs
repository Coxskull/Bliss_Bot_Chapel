using System.Data;
using Bliss.Api.Controllers;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-019 Task 7, Pumpkin Principle (automatic half): retained unmatched demand and supply are reconsidered without a
// staff click whenever the inputs change. The durable events are the existing ledgers: hold placements, releases and
// expiries (InventoryHoldLedger), opportunities, creators, slots and matches. A pass re-derives everything from them,
// so nothing is lost on restart; the in-process signal only shortens latency after a release.
//
// A pass forms at most MaxFormationsPerPass matches with the existing MatchFormationService (evaluated by the active
// deterministic rule), each in its own serializable transaction that re-validates the exact candidate first (same
// check as staff formation). Idempotency key = latent:<evidence SHA-256>, shared with staff formation, so a pair is
// formed once whoever gets there first. Every automatically formed match still needs a human review decision
// (MatchReviewService) before any quote, proposal or offer can use it (CommercialPlacementOffer.BasisCurrent and
// StaffPlacementQuoteController require the newest APPROVE review). Nothing is priced, held, offered, contacted or paid.
// Default-off: Runtime:LatentDemandFormation:Enabled and Runtime:LatentReconsideration:AutoEnabled must both be true.
public sealed class LatentReconsiderationMission(BlissDbContext db, MatchFormationService formation)
{
    public const string SourceSystem = "BLISS_LATENT_AUTO";
    public const string AutoEnabledKey = "Runtime:LatentReconsideration:AutoEnabled";
    public const string IntervalKey = "Runtime:LatentReconsideration:IntervalMinutes";
    public const int MaxFormationsPerPass = 10;

    public static bool Enabled(IConfiguration config) =>
        config.GetValue<bool>(StaffLatentDemandController.EnabledKey) && config.GetValue<bool>(AutoEnabledKey);
    public static int IntervalMinutes(IConfiguration config) => Math.Clamp(config.GetValue<int?>(IntervalKey) ?? 15, 1, 1440);

    // Status: COMPLETED (every listed count is exact); SKIPPED_FAIL_CLOSED (no active rule or a bound was exceeded:
    // nothing evaluated, counts are null = unknown, never zero); FAILED (an unexpected error: counts cover only what
    // happened before it, Complete=false; formations already committed are listed and remain durable).
    public const string Completed = "COMPLETED", SkippedFailClosed = "SKIPPED_FAIL_CLOSED", Failed = "FAILED";
    public sealed record PassSummary(DateTime StartedAtUtc, DateTime CompletedAtUtc, string Trigger, string Status, string? Error, bool Complete,
        int? Candidates, int? Formed, int? AlreadyFormed, int? Stale, int? Contended, int? Deferred, IReadOnlyList<Guid> FormedMatchIds);
    // AGM-015 T09: one count-only receipt line per pass (no identifiers, names or evidence), so hosted logs distinguish a
    // completed pass with zero candidates from a skipped or failed pass whose counts are unknown.
    public static string ReceiptLine(PassSummary s)
    {
        static string N(int? v) => v is { } x ? x.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown";
        var trigger = new string(s.Trigger.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '+' or ',' or ':').Take(160).ToArray());
        return $"status={s.Status} complete={(s.Complete ? "true" : "false")} trigger={trigger} algorithm={Bliss.Domain.Rules.MatchEvaluationSnapshots.AlgorithmVersion} "
            + $"candidates={N(s.Candidates)} formed={N(s.Formed)} alreadyFormed={N(s.AlreadyFormed)} stale={N(s.Stale)} contended={N(s.Contended)} "
            + $"deferred={N(s.Deferred)} durationMs={(long)Math.Max(0, (s.CompletedAtUtc - s.StartedAtUtc).TotalMilliseconds)}";
    }
    public static PassSummary FailedBeforeLoad(DateTime started, string trigger) =>
        new(started, DateTime.UtcNow, trigger, Failed, "Pass failed before candidates were read; nothing is known about this pass.", false,
            null, null, null, null, null, null, []);

    public async Task<PassSummary> RunPass(DateTime now, string trigger, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var load = await CommercialReconsideration.LoadAsync(db, now, ct);
        if (load.Result is null)
            return new(started, DateTime.UtcNow, trigger, SkippedFailClosed, load.Error, false, null, null, null, null, null, null, []);
        int formed = 0, already = 0, stale = 0, contended = 0;
        var ids = new List<Guid>();
        var candidates = load.Result.Candidates;
        string? failure = null;
        foreach (var c in candidates.Take(MaxFormationsPerPass))
        {
            if (failure is not null) break;
            db.ChangeTracker.Clear();
            var key = StaffLatentDemandController.FormationKey(c.EvidenceSha256);
            try
            {
                // Check-then-form in one serializable transaction; MatchFormationService joins it. A candidate that changed
                // since the load (inventory held, demand matched, rule changed) is skipped and nothing is written.
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                if (await db.MatchFormationRuns.AsNoTracking().AnyAsync(x => x.IdempotencyKey == key
                        && (x.SourceSystem == SourceSystem || x.SourceSystem == StaffLatentDemandController.SourceSystem), ct)) { already++; continue; }
                var current = await StaffLatentDemandController.CurrentCandidate(db, c.OpportunityId, c.CreatorId, ct, now);
                if (current is null || current.RuleVersionId != c.RuleVersionId || current.EvidenceSha256 != c.EvidenceSha256) { stale++; continue; }
                var r = await formation.FormAsync(new MatchFormationCommand(SourceSystem, key, c.CreatorId, c.OpportunityId, c.RuleVersionId, true), ct);
                if (r.IsReplay || r.CreatorId != c.CreatorId || r.AdvertiserOpportunityId != c.OpportunityId) { stale++; continue; }
                await tx.CommitAsync(ct);
                formed++; ids.Add(r.BlissMatchId);
            }
            catch (Exception e) when (CommercialPlacementOffer.Contention(e)) { contended++; }
            catch (InvalidOperationException) { stale++; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { failure = "Unexpected error while forming a candidate; the pass stopped. Earlier formations are committed."; }
        }
        db.ChangeTracker.Clear();
        var deferred = Math.Max(0, candidates.Count - MaxFormationsPerPass);
        return failure is null
            ? new(started, DateTime.UtcNow, trigger, Completed, null, true, candidates.Count, formed, already, stale, contended, deferred, ids)
            : new(started, DateTime.UtcNow, trigger, Failed, failure, false, candidates.Count, formed, already, stale, contended, null, ids);
    }
}

// Coalescing wake-up for the worker plus the last pass summary of this process (status only; durability is in the ledgers).
public sealed class LatentReconsiderationSignal
{
    private readonly SemaphoreSlim pending = new(0, 1);
    private volatile LatentReconsiderationMission.PassSummary? last;
    private volatile string? reason;
    public LatentReconsiderationMission.PassSummary? Last => last;
    public void Notify(string why)
    {
        reason = why;
        try { pending.Release(); } catch (SemaphoreFullException) { /* already pending: coalesced */ }
    }
    public async Task<string?> WaitAsync(TimeSpan timeout, CancellationToken ct) => await pending.WaitAsync(timeout, ct) ? reason ?? "EVENT" : null;
    public void Record(LatentReconsiderationMission.PassSummary summary) => last = summary;
}

// Runs a pass at startup, after a coalesced event (hold release, deferred candidates) and at the configured interval
// (which also observes hold expiries and supply/demand changes made elsewhere). Passes are at least MinSpacing apart.
// On startup and interval passes it first polls the Factory research-lead revision of every allowed market (7 bounded
// reads, existing channel); for a CHANGED or first digest it re-reads research_leads once for that market and records
// the consumed markets in the pass trigger. Research leads are a signal only: they are
// never turned into demand, consent or contact, and an UNKNOWN revision is never treated as unchanged.
public sealed class LatentReconsiderationWorker(IServiceScopeFactory scopes, IConfiguration config, LatentReconsiderationSignal signal,
    ResearchLeadsRevisionTracker revisions, ILogger<LatentReconsiderationWorker> logger) : BackgroundService
{
    public static readonly TimeSpan MinSpacing = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var trigger = "STARTUP";
        while (!stoppingToken.IsCancellationRequested)
        {
            if (LatentReconsiderationMission.Enabled(config))
            {
                var started = DateTime.UtcNow;
                if (trigger is "STARTUP" or "INTERVAL")
                {
                    try
                    {
                        // Markets whose changed revision was consumed (research_leads re-read and agreeing). Per-market
                        // failures are recorded in the tracker and retried on the next poll.
                        var changed = await revisions.PollAsync(new GeminiFactoryInspectionReads(config), stoppingToken);
                        if (changed.Count > 0) trigger += "+FACTORY_RESEARCH_LEADS_REREAD:" + string.Join(",", changed);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                    catch (Exception) { logger.LogWarning("Factory research-lead revision poll failed; revisions stay unknown for this pass."); }
                }
                try
                {
                    using var scope = scopes.CreateScope();
                    var summary = await scope.ServiceProvider.GetRequiredService<LatentReconsiderationMission>().RunPass(DateTime.UtcNow, trigger, stoppingToken);
                    signal.Record(summary);
                    logger.LogInformation("LatentReconsiderationPass {Receipt}", LatentReconsiderationMission.ReceiptLine(summary));
                    if (summary.Deferred > 0) signal.Notify("DEFERRED_CANDIDATES");
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    // Recorded as FAILED with unknown counts: never shown as an empty or successful pass.
                    var failed = LatentReconsiderationMission.FailedBeforeLoad(started, trigger);
                    signal.Record(failed);
                    logger.LogInformation("LatentReconsiderationPass {Receipt}", LatentReconsiderationMission.ReceiptLine(failed));
                    logger.LogWarning("Latent reconsideration pass failed; each formation commits alone and the next pass retries.");
                }
            }
            try
            {
                await Task.Delay(MinSpacing, stoppingToken);
                var interval = TimeSpan.FromMinutes(LatentReconsiderationMission.IntervalMinutes(config));
                trigger = await signal.WaitAsync(interval > MinSpacing ? interval - MinSpacing : TimeSpan.Zero, stoppingToken) ?? "INTERVAL";
            }
            catch (OperationCanceledException) { break; }
        }
    }
}
