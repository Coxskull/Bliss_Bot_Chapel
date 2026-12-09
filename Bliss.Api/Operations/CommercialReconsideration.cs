using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bliss.Domain.Common;
using Bliss.Domain.Entities;
using Bliss.Domain.Rules;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-MCIOI-013 #09 Latent Supply and Demand: reconsider retained demand against current supply with the
// existing deterministic match rules. Read-only: it forms no match, writes nothing, contacts nobody and
// invents no audience, price or availability (UNKNOWN stays REVIEW_REQUIRED via the rule evaluator).
public static class CommercialReconsideration
{
    public const string Schema = "alpha.bliss.match-reconsideration/v1";
    public const int MaxDemand = 50, MaxSupply = 200, MaxResults = 100;

    public sealed record Candidate(Guid OpportunityId, Guid CreatorId, string MatchStatus, decimal OverallScore,
        decimal ConfidenceScore, IReadOnlyList<string> ReviewReasons, Guid RuleVersionId, string EvidenceSha256);

    public sealed record Result(string Schema, Guid RuleVersionId, string RuleVersion, int DemandConsidered,
        int SupplyConsidered, int PairsEvaluated, int AlreadyPaired, int Ineligible, IReadOnlyList<Candidate> Candidates,
        bool MatchFormed, bool ContactAuthorized, bool QuoteAuthorized, string AlgorithmVersion = MatchEvaluationSnapshots.AlgorithmVersion);

    // AGM-015 T09: the evidence a reviewer (or the automatic pass) acts on names the evaluator semantics that produced it.
    // A candidate computed by an earlier algorithm hashes differently from the one current code recomputes, so its
    // reviewed evidence can never form a match (staff Form 409 / automatic pass STALE); it must be reloaded.
    public static string EvidenceJson(Guid opportunityId, Guid creatorId, Guid ruleVersionId, string matchStatus, decimal overallScore,
        decimal confidenceScore, IReadOnlyList<string> reasons) =>
        JsonSerializer.Serialize(new { opportunityId, creatorId, ruleVersionId, algorithmVersion = MatchEvaluationSnapshots.AlgorithmVersion,
            matchStatus, overallScore, confidenceScore, reasons });

    // AGM-019 Task 7: one supply predicate for the reconsideration GET, staff formation and automatic passes.
    // Creators (from `creatorIds`) holding at least one slot that is effectively available now: slot flag plus the
    // canonical hold ledger (InventoryHoldLedger.Available: an expired or released hold no longer blocks; held for any
    // offer, exhausted or unreadable does). Null when the bounded ledger read is exceeded (caller fails closed).
    public static async Task<HashSet<Guid>?> EffectiveSupply(BlissDbContext db, IReadOnlyCollection<Guid> creatorIds, DateTime now, CancellationToken ct)
    {
        if (creatorIds.Count == 0) return [];
        var ids = creatorIds.Distinct().ToArray();
        var slots = await db.AdInventorySlots.AsNoTracking().Where(x => x.IsAvailable && !x.CampaignPlacements.Any(p => p.Status == "PLANNED")
                && ids.Contains(x.ContentItem.CreatorId))
            .OrderBy(x => x.Id).Select(x => new { x.Id, x.ContentItem.CreatorId }).Take(CommercialPlacementOffer.MaxLedgerSlots + 1).ToListAsync(ct);
        if (slots.Count > CommercialPlacementOffer.MaxLedgerSlots) return null;
        IReadOnlyDictionary<Guid, InventoryHoldLedger.State> states;
        try { states = await CommercialPlacementOffer.LedgerStates(db, slots.Select(x => x.Id).ToArray(), now, ct); }
        catch (InvalidOperationException) { return null; }
        return slots.Where(x => InventoryHoldLedger.Available(states[x.Id])).Select(x => x.CreatorId).ToHashSet();
    }

    public sealed record Load(Result? Result, string? Error, int DemandBound = MaxDemand, int SupplyBound = MaxSupply);

    // The bounded inputs of one reconsideration (read-only): retained verified demand, effectively placeable verified supply,
    // every existing pair with its match status, and the single active rule. Error codes: NO_SINGLE_ACTIVE_RULE, BOUND_EXCEEDED.
    // HeldOnlySupply: verified creators with available, unplanned slots of which none is placeable now (held, exhausted or
    // unreadable on the hold ledger). They are not supply; they only explain demand that would otherwise have none.
    public sealed record Inputs(IReadOnlyList<AdvertiserOpportunity> Demand, IReadOnlyList<Creator> Supply,
        IReadOnlyDictionary<(Guid OpportunityId, Guid CreatorId), string> ExistingPairs, RuleVersion Rule,
        IReadOnlyList<Creator>? HeldOnlySupply = null);
    public sealed record InputsRead(Inputs? Inputs, string? ErrorCode, string? Error);

    public static async Task<InputsRead> LoadInputsAsync(BlissDbContext db, DateTime now, CancellationToken ct)
    {
        var rules = await db.RuleVersions.AsNoTracking().Where(r => r.IsActive).Take(2).ToArrayAsync(ct);
        if (rules.Length != 1) return new(null, "NO_SINGLE_ACTIVE_RULE", "Exactly one active match rule version is required.");
        var demand = await db.AdvertiserOpportunities.AsNoTracking()
            .Where(o => o.AuthorityStatus == "VERIFIED" && o.Status == "ACTIVE" && o.AdvertiserProgram.Status == "ACTIVE"
                && !db.BlissMatches.Any(m => m.AdvertiserOpportunityId == o.Id && m.Status == "APPROVED"))
            .OrderBy(o => o.Id).Take(MaxDemand + 1).ToArrayAsync(ct);
        var supply = await db.Creators.AsNoTracking()
            .Where(c => c.AuthorityStatus == "VERIFIED" && db.AdInventorySlots.Any(s => s.IsAvailable && s.ContentItem.CreatorId == c.Id
                && !s.CampaignPlacements.Any(p => p.Status == "PLANNED")))
            .OrderBy(c => c.Id).Take(MaxSupply + 1).ToArrayAsync(ct);
        if (demand.Length > MaxDemand || supply.Length > MaxSupply) return new(null, "BOUND_EXCEEDED", "Reconsideration page bound exceeded; nothing evaluated.");
        var placeable = await EffectiveSupply(db, supply.Select(c => c.Id).ToArray(), now, ct);
        if (placeable is null) return new(null, "BOUND_EXCEEDED", "Inventory ledger bound exceeded; nothing evaluated.");
        var heldOnly = supply.Where(c => !placeable.Contains(c.Id)).ToArray();
        var demandIds = demand.Select(o => o.Id).ToArray(); var supplyIds = supply.Select(c => c.Id).ToArray();
        supply = supply.Where(c => placeable.Contains(c.Id)).ToArray();
        var existing = (await db.BlissMatches.AsNoTracking()
            .Where(m => demandIds.Contains(m.AdvertiserOpportunityId) && supplyIds.Contains(m.CreatorId))
            .Select(m => new { m.AdvertiserOpportunityId, m.CreatorId, m.Status }).ToArrayAsync(ct))
            .GroupBy(x => (x.AdvertiserOpportunityId, x.CreatorId))
            // A pair with any match still awaiting review counts as pending; otherwise its (ineligible/rejected) status.
            .ToDictionary(g => g.Key, g => g.Any(x => x.Status == EntityStatuses.ReviewRequired) ? EntityStatuses.ReviewRequired : g.First().Status);
        return new(new Inputs(demand, supply, existing, rules[0], heldOnly), null, null);
    }

    // The full bounded reconsideration as of `now` (read-only), shared by the staff GET and the automatic pass.
    public static async Task<Load> LoadAsync(BlissDbContext db, DateTime now, CancellationToken ct)
    {
        var read = await LoadInputsAsync(db, now, ct);
        if (read.Inputs is not { } i) return new(null, read.Error);
        return new(Reconsider(i.Demand, i.Supply, i.ExistingPairs.Keys.ToHashSet(), i.Rule), null);
    }

    /// <summary>
    /// Demand: verified ACTIVE opportunities without an APPROVED match. Supply: verified creators with available
    /// inventory. Pairs that already have any match record are skipped, because they were already considered.
    /// </summary>
    public static Result Reconsider(IReadOnlyList<AdvertiserOpportunity> demand, IReadOnlyList<Creator> supply,
        IReadOnlySet<(Guid OpportunityId, Guid CreatorId)> existingPairs, RuleVersion rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (demand.Count > MaxDemand || supply.Count > MaxSupply) throw new InvalidOperationException("RECONSIDERATION_PAGE_TOO_LARGE");
        var document = DeterministicRuleEvaluator.ParseDocument(rule.DocumentJson);
        var candidates = new List<Candidate>();
        int evaluated = 0, paired = 0, ineligible = 0;
        foreach (var opportunity in demand)
        foreach (var creator in supply)
        {
            if (existingPairs.Contains((opportunity.Id, creator.Id))) { paired++; continue; }
            evaluated++;
            var outcome = DeterministicRuleEvaluator.Evaluate(creator, opportunity, document);
            if (outcome.MatchStatus == EntityStatuses.Ineligible) { ineligible++; continue; }
            var reasons = outcome.Checks.Where(c => c.Result == EntityStatuses.ReviewRequired)
                .Select(c => c.ReasonCode ?? c.CheckType).ToArray();
            var evidence = EvidenceJson(opportunity.Id, creator.Id, rule.Id, outcome.MatchStatus, outcome.OverallScore, outcome.ConfidenceScore, reasons);
            candidates.Add(new Candidate(opportunity.Id, creator.Id, outcome.MatchStatus, outcome.OverallScore,
                outcome.ConfidenceScore, reasons, rule.Id,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence))).ToLowerInvariant()));
        }
        var ordered = candidates
            .OrderBy(c => c.MatchStatus == EntityStatuses.Approved ? 0 : 1)
            .ThenByDescending(c => c.OverallScore).ThenByDescending(c => c.ConfidenceScore)
            .ThenBy(c => c.OpportunityId).ThenBy(c => c.CreatorId).Take(MaxResults).ToArray();
        return new Result(Schema, rule.Id, rule.Version, demand.Count, supply.Count, evaluated, paired, ineligible,
            ordered, false, false, false);
    }
}
