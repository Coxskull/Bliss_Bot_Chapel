using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bliss.Domain.Common;
using Bliss.Domain.Entities;
using Bliss.Domain.Rules;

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
        bool MatchFormed, bool ContactAuthorized, bool QuoteAuthorized);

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
            var evidence = JsonSerializer.Serialize(new { opportunityId = opportunity.Id, creatorId = creator.Id,
                ruleVersionId = rule.Id, outcome.MatchStatus, outcome.OverallScore, outcome.ConfidenceScore, reasons });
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
