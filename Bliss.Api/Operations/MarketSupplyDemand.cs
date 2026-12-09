using Bliss.Domain.Common;
using Bliss.Domain.Entities;
using Bliss.Domain.Rules;
using Bliss.Infrastructure.Persistence;

namespace Bliss.Api.Operations;

// AGM-015 T10: count-only per-market supply/demand projection for the Factory Mission Control, carried in the
// operations inspection feed v2. It reuses the bounded reconsideration inputs (at most 50 retained verified demands and
// 200 verified creators with available unplanned slots; the single active rule) and classifies EVERY retained demand
// over the full evaluation, before any candidate truncation, into exactly one class, first match wins:
//   with_approved_candidate     an unpaired placeable creator the active rule APPROVES
//   with_review_candidate_only  only unpaired placeable creators the rule marks REVIEW_REQUIRED (potential, unreviewed)
//   paired_pending_review_only  no unpaired candidate; a formed match awaiting review (REVIEW_REQUIRED) exists
//   rejected_pair_only          no unpaired candidate; only formed matches already rejected/ineligible (history explains it)
//   held_supply_only            none of the above; an unpaired verified creator whose slots are all held now would be a candidate
//   no_candidate                none of the above: no candidate under the active rule and current verified supply
// Formed-match scope: matches with any loaded verified creator, i.e. one with available unplanned slots, whether
// placeable now or held (both are within the 200 bound). Matches with creators outside that set (unverified, or with
// no available slot left) are historical and out of scope. A held creator with a formed match therefore lands in
// pending or rejected, never in held_supply_only or no_candidate.
// Only no_candidate is a shortage signal, and only under the active rule and declared (never verified) data.
// Buckets use the declared market with the registration rule (DeclaredLocale): research markets, OTHER, UNATTRIBUTED.
// No single active rule, a bound or a read failure is UNKNOWN with null counts, never zero. No identifiers, names,
// prices, intent or revenue; nothing is formed, contacted or changed.
public static class MarketSupplyDemand
{
    public const string Basis = "RETAINED_VERIFIED_DEMAND_VS_VERIFIED_CREATOR_SUPPLY_ACTIVE_RULE_DECLARED_GEOGRAPHY";
    public const string Other = "OTHER", Unattributed = "UNATTRIBUTED";
    public static readonly string[] Buckets = ["CO", "DO", "ID", "MY", "PA", "PH", "RO", Other, Unattributed];
    public static readonly string[] RowKeys = ["market", "demand_unmatched", "with_approved_candidate", "with_review_candidate_only",
        "paired_pending_review_only", "rejected_pair_only", "held_supply_only", "no_candidate", "supply_placeable", "supply_held_only"];

    public static string Bucket(string? declared) =>
        DeclaredLocale.CanonicalCountry(declared) is not { } c ? Unattributed : Array.IndexOf(Buckets, c) is >= 0 and < 7 ? c : Other;

    static Dictionary<string, object?> Row(string market, int?[] v)
    {
        var row = new Dictionary<string, object?> { ["market"] = market };
        for (var i = 1; i < RowKeys.Length; i++) row[RowKeys[i]] = v[i - 1];
        return row;
    }

    static Dictionary<string, object?> Block(string status, string? reason, string? ruleVersion, bool? geography, Dictionary<string, object?>[] markets) => new()
    {
        ["status"] = status, ["reason"] = reason, ["rule_version"] = ruleVersion, ["algorithm_version"] = MatchEvaluationSnapshots.AlgorithmVersion,
        ["rule_requires_market_country"] = geography, ["basis"] = Basis, ["markets"] = markets
    };

    public static Dictionary<string, object?> Unknown(string reason) =>
        Block("UNKNOWN", reason, null, null, Buckets.Select(b => Row(b, new int?[RowKeys.Length - 1])).ToArray());

    public static Dictionary<string, object?> Project(CommercialReconsideration.Inputs inputs)
    {
        var document = DeterministicRuleEvaluator.ParseDocument(inputs.Rule.DocumentJson);
        var held = inputs.HeldOnlySupply ?? [];
        var counts = Buckets.ToDictionary(b => b, _ => new int[RowKeys.Length - 1], StringComparer.Ordinal);
        string Outcome(Creator c, AdvertiserOpportunity o) => DeterministicRuleEvaluator.Evaluate(c, o, document).MatchStatus;
        foreach (var o in inputs.Demand)
        {
            bool approved = false, review = false, pending = false, rejected = false;
            foreach (var c in inputs.Supply)
            {
                if (inputs.ExistingPairs.TryGetValue((o.Id, c.Id), out var status))
                {
                    if (status == EntityStatuses.ReviewRequired) pending = true; else rejected = true;
                    continue;
                }
                var r = Outcome(c, o);
                if (r == EntityStatuses.Approved) { approved = true; break; }
                review |= r == EntityStatuses.ReviewRequired;
            }
            if (!approved && !review)
                foreach (var c in held)
                    if (inputs.ExistingPairs.TryGetValue((o.Id, c.Id), out var status)) { if (status == EntityStatuses.ReviewRequired) pending = true; else rejected = true; }
            var cls = approved ? 1 : review ? 2 : pending ? 3 : rejected ? 4
                : held.Any(c => !inputs.ExistingPairs.ContainsKey((o.Id, c.Id)) && Outcome(c, o) != EntityStatuses.Ineligible) ? 5 : 6;
            var row = counts[Bucket(o.MarketCountryCode)];
            row[0]++; row[cls]++;
        }
        foreach (var c in inputs.Supply) counts[Bucket(c.CountryCode)][7]++;
        foreach (var c in held) counts[Bucket(c.CountryCode)][8]++;
        return Block("COMPLETE", null, inputs.Rule.Version, document.RequireOpportunityMarketCountry,
            Buckets.Select(b => Row(b, counts[b].Select(x => (int?)x).ToArray())).ToArray());
    }

    // A rule version that cannot be written into the canonical line is reported as an unknown projection, not mangled.
    static bool CanonicalSafe(string? v) => v is { Length: >= 1 and <= 40 } && v.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-');

    public static async Task<Dictionary<string, object?>> ReadAsync(BlissDbContext db, DateTime now, CancellationToken ct)
    {
        try
        {
            var read = await CommercialReconsideration.LoadInputsAsync(db, now, ct);
            if (read.Inputs is not { } inputs) return Unknown(read.ErrorCode ?? "READ_FAILED");
            if (!CanonicalSafe(inputs.Rule.Version)) return Unknown("READ_FAILED");
            return Project(inputs);
        }
        catch (Exception e) when (e is InvalidOperationException or Microsoft.EntityFrameworkCore.DbUpdateException or System.Data.Common.DbException
            or System.Text.Json.JsonException) { return Unknown("READ_FAILED"); }
    }

    // Canonical lines appended in v2 after the F lines:
    //   D|status|reason|rule_version|algorithm_version|rule_requires_market_country(1/0/-)
    //   M|market|<the nine counts in RowKeys order>   one per bucket, fixed order; "-" for null
    public static IEnumerable<string> CanonicalLines(Dictionary<string, object?> block)
    {
        static string D(object? x) => x switch { null => "-", bool b => b ? "1" : "0", _ => x.ToString()! };
        yield return string.Join('|', "D", block["status"], D(block["reason"]), D(block["rule_version"]), block["algorithm_version"], D(block["rule_requires_market_country"]));
        foreach (var m in (Dictionary<string, object?>[])block["markets"]!)
            yield return "M|" + string.Join('|', RowKeys.Select(k => D(m[k])));
    }
}
