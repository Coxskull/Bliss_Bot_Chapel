using Bliss.Domain.Common;
using Bliss.Domain.Rules;
using Bliss.Infrastructure.Persistence;

namespace Bliss.Api.Operations;

// AGM-015 T10: count-only per-market supply/demand projection for the Factory Mission Control, carried in the
// operations inspection feed v2. It reuses the bounded reconsideration inputs (retained verified demand, effectively
// placeable verified supply, existing pairs, the single active rule) and classifies EVERY retained demand over the
// full evaluation, before any candidate truncation:
//   with_compatible_supply    at least one unpaired placeable creator the active rule does not find INELIGIBLE
//   paired_pending_review     none of those, but a formed match for it is awaiting review (REVIEW_REQUIRED)
//   without_compatible_supply none of either: true shortage under the active rule and current supply
// Demand and supply buckets use the declared (never verified) market with the registration rule (DeclaredLocale):
// one of the research markets, OTHER (another valid code) or UNATTRIBUTED (missing or malformed).
// Any reason the full evaluation is not available (no single active rule, a bound, a read failure) is UNKNOWN with
// null counts, never zero. No identifiers, names, prices, intent or revenue; nothing is formed, contacted or changed.
public static class MarketSupplyDemand
{
    public const string Basis = "RETAINED_VERIFIED_DEMAND_VS_PLACEABLE_VERIFIED_CREATOR_SUPPLY_ACTIVE_RULE_DECLARED_GEOGRAPHY";
    public const string Other = "OTHER", Unattributed = "UNATTRIBUTED";
    public static readonly string[] Buckets = ["CO", "DO", "ID", "MY", "PA", "PH", "RO", Other, Unattributed];

    public static string Bucket(string? declared) =>
        DeclaredLocale.CanonicalCountry(declared) is not { } c ? Unattributed : Array.IndexOf(Buckets, c) is >= 0 and < 7 ? c : Other;

    static Dictionary<string, object?> Row(string market, int? d, int? c, int? p, int? w, int? s) => new()
    {
        ["market"] = market, ["demand_unmatched"] = d, ["with_compatible_supply"] = c, ["paired_pending_review"] = p,
        ["without_compatible_supply"] = w, ["supply_creators"] = s
    };

    public static Dictionary<string, object?> Unknown(string reason, string? ruleVersion = null) => new()
    {
        ["status"] = "UNKNOWN", ["reason"] = reason, ["rule_version"] = ruleVersion,
        ["algorithm_version"] = MatchEvaluationSnapshots.AlgorithmVersion, ["basis"] = Basis,
        ["markets"] = Buckets.Select(b => Row(b, null, null, null, null, null)).ToArray()
    };

    public static Dictionary<string, object?> Project(CommercialReconsideration.Inputs inputs)
    {
        var document = DeterministicRuleEvaluator.ParseDocument(inputs.Rule.DocumentJson);
        var counts = Buckets.ToDictionary(b => b, _ => new int[5], StringComparer.Ordinal);
        foreach (var o in inputs.Demand)
        {
            bool compatible = false, pending = false;
            foreach (var c in inputs.Supply)
            {
                if (inputs.ExistingPairs.TryGetValue((o.Id, c.Id), out var status)) { pending |= status == EntityStatuses.ReviewRequired; continue; }
                if (DeterministicRuleEvaluator.Evaluate(c, o, document).MatchStatus != EntityStatuses.Ineligible) { compatible = true; break; }
            }
            var row = counts[Bucket(o.MarketCountryCode)];
            row[0]++; row[compatible ? 1 : pending ? 2 : 3]++;
        }
        foreach (var c in inputs.Supply) counts[Bucket(c.CountryCode)][4]++;
        return new()
        {
            ["status"] = "COMPLETE", ["reason"] = null, ["rule_version"] = inputs.Rule.Version,
            ["algorithm_version"] = MatchEvaluationSnapshots.AlgorithmVersion, ["basis"] = Basis,
            ["markets"] = Buckets.Select(b => { var x = counts[b]; return Row(b, x[0], x[1], x[2], x[3], x[4]); }).ToArray()
        };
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

    // Canonical lines appended in v2 (after the F lines): D|status|reason|rule_version|algorithm_version, then one
    // M|market|demand_unmatched|with_compatible_supply|paired_pending_review|without_compatible_supply|supply_creators per bucket.
    public static IEnumerable<string> CanonicalLines(Dictionary<string, object?> block)
    {
        static string D(object? x) => x?.ToString() ?? "-";
        yield return string.Join('|', "D", block["status"], D(block["reason"]), D(block["rule_version"]), block["algorithm_version"]);
        foreach (var m in (Dictionary<string, object?>[])block["markets"]!)
            yield return string.Join('|', "M", m["market"], D(m["demand_unmatched"]), D(m["with_compatible_supply"]), D(m["paired_pending_review"]),
                D(m["without_compatible_supply"]), D(m["supply_creators"]));
    }
}
