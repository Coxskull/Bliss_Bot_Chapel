namespace Bliss.Domain.Commercial;

// Exact split of a distributable placement amount between ALPHA's commission and the creator, in integer minor units of
// one currency. The commission bounds are not hard-coded: they come from a CommissionPolicy supplied by configuration.
// Not wired into any quote, offer or payment path; it is the server-side recomputation primitive those paths call.
//
// Settle(P, b, F, policy):
//   A_min = ceil(min*P/10000), A_max = floor(max*P/10000); infeasible when A_min > A_max (tiny P).
//   alpha = clamp(floor(b*P/10000), A_min, A_max); creator = P - alpha; refused when creator < F.
//   Invariants: alpha + creator = P; 10000*alpha in [min*P, max*P]; creator >= F. Requested bps and the realized
//   ratio alpha/P are reported separately (they differ by rounding and clamping).
//
// MinimumPlacement(F, b, policy) returns the smallest P that Settle accepts, found by search and verified, not by the
// closed form ceil(10000F/(10000-b)) (which never under-pays the creator but is not always minimal, and can land on a
// P whose commission is infeasible in minor units). Correctness:
//   * Lower bound: any accepted P has creator = P - alpha <= P - min*P/10000, so P >= ceil(10000F/(10000-min)).
//   * Upper bound: P_b = ceil(10000F/(10000-b)) gives creator >= F whenever its commission is feasible (clamping up to
//     A_min yields floor((10000-min)P/10000) >= floor((10000-b)P/10000) >= F; clamping down only raises creator).
//   * creator(P+1) - creator(P) is 0 or 1 (alpha grows by at most 1 per unit of P since every bound has slope < 1),
//     so creator >= F is monotone in P; commission feasibility is monotone from T = ceil(10000/(max-min)) on.
//   Hence: exhaustive scan below T, binary search at and above T. With min == max (a fixed rate) feasibility needs
//   exact divisibility, so the scan steps through at most 10000 consecutive values.
public sealed record CommissionPolicy(int MinimumBasisPoints, int MaximumBasisPoints)
{
    public const int Denominator = 10_000;
    public bool Valid => MinimumBasisPoints > 0 && MinimumBasisPoints <= MaximumBasisPoints && MaximumBasisPoints < Denominator;
    public bool Allows(int basisPoints) => Valid && basisPoints >= MinimumBasisPoints && basisPoints <= MaximumBasisPoints;
}

public sealed record PlacementSplit(bool Feasible, string? Refusal, long PlacementMinor, long AlphaMinor, long CreatorMinor,
    int RequestedBasisPoints)
{
    /// <summary>The realized commission ratio alpha/P as an exact fraction (numerator, denominator).</summary>
    public (long Numerator, long Denominator) RealizedRatio => (AlphaMinor, PlacementMinor);
}

public static class PlacementSettlement
{
    public const string PolicyInvalid = "COMMISSION_POLICY_INVALID";
    public const string CommissionOutsidePolicy = "COMMISSION_OUTSIDE_POLICY";
    public const string InvalidAmount = "INVALID_MONETARY_INPUT";
    public const string CommissionInfeasible = "MINOR_UNIT_COMMISSION_INFEASIBLE";
    public const string CreatorBelowFloor = "CREATOR_COMPENSATION_BELOW_FLOOR";
    public const string NoPlacementWithinLimit = "NO_FEASIBLE_PLACEMENT_WITHIN_LIMIT";

    private const long D = CommissionPolicy.Denominator;

    private static long CeilDiv(Int128 a, long b) => (long)((a + b - 1) / b);   // a >= 0, b > 0
    private static long FloorDiv(Int128 a, long b) => (long)(a / b);

    private static PlacementSplit Refuse(string reason, long p, int bps) => new(false, reason, p, 0, 0, bps);

    public static PlacementSplit Settle(long placementMinor, int requestedBasisPoints, long creatorFloorMinor, CommissionPolicy policy)
    {
        if (!policy.Valid) return Refuse(PolicyInvalid, placementMinor, requestedBasisPoints);
        if (!policy.Allows(requestedBasisPoints)) return Refuse(CommissionOutsidePolicy, placementMinor, requestedBasisPoints);
        if (placementMinor <= 0 || creatorFloorMinor < 0) return Refuse(InvalidAmount, placementMinor, requestedBasisPoints);
        var lo = CeilDiv((Int128)policy.MinimumBasisPoints * placementMinor, D);
        var hi = FloorDiv((Int128)policy.MaximumBasisPoints * placementMinor, D);
        if (lo > hi) return Refuse(CommissionInfeasible, placementMinor, requestedBasisPoints);
        var alpha = Math.Clamp(FloorDiv((Int128)requestedBasisPoints * placementMinor, D), lo, hi);
        var creator = placementMinor - alpha;
        if (creator < creatorFloorMinor) return Refuse(CreatorBelowFloor, placementMinor, requestedBasisPoints);
        return new(true, null, placementMinor, alpha, creator, requestedBasisPoints);
    }

    /// <summary>The smallest placement amount whose exact split is accepted for this creator floor, or a refusal.</summary>
    public static PlacementSplit MinimumPlacement(long creatorFloorMinor, int requestedBasisPoints, CommissionPolicy policy,
        long maximumPlacementMinor = long.MaxValue / D)
    {
        if (!policy.Valid) return Refuse(PolicyInvalid, 0, requestedBasisPoints);
        if (!policy.Allows(requestedBasisPoints)) return Refuse(CommissionOutsidePolicy, 0, requestedBasisPoints);
        if (creatorFloorMinor < 0 || maximumPlacementMinor < 1 || maximumPlacementMinor > long.MaxValue / D)
            return Refuse(InvalidAmount, 0, requestedBasisPoints);
        // The creator never receives more than the placement, so a floor above the limit can never be met (and this keeps
        // every bound below within 64 bits).
        if (creatorFloorMinor > maximumPlacementMinor) return Refuse(NoPlacementWithinLimit, 0, requestedBasisPoints);
        bool Ok(long p) => Settle(p, requestedBasisPoints, creatorFloorMinor, policy).Feasible;

        var lower = Math.Max(1, CeilDiv((Int128)D * creatorFloorMinor, D - policy.MinimumBasisPoints));
        if (lower > maximumPlacementMinor) return Refuse(NoPlacementWithinLimit, 0, requestedBasisPoints);

        if (policy.MinimumBasisPoints == policy.MaximumBasisPoints)
        {
            for (long p = lower, end = Math.Min(maximumPlacementMinor, lower + D); p <= end; p++)
                if (Ok(p)) return Settle(p, requestedBasisPoints, creatorFloorMinor, policy);
            return Refuse(NoPlacementWithinLimit, 0, requestedBasisPoints);
        }

        var threshold = CeilDiv(D, policy.MaximumBasisPoints - policy.MinimumBasisPoints);   // feasible for all P >= threshold
        for (var p = lower; p < threshold && p <= maximumPlacementMinor; p++)
            if (Ok(p)) return Settle(p, requestedBasisPoints, creatorFloorMinor, policy);

        var low = Math.Max(lower, threshold);
        var high = Math.Max(low, CeilDiv((Int128)D * creatorFloorMinor, D - requestedBasisPoints));
        if (low > maximumPlacementMinor) return Refuse(NoPlacementWithinLimit, 0, requestedBasisPoints);
        high = Math.Min(high, maximumPlacementMinor);
        if (!Ok(high)) return Refuse(NoPlacementWithinLimit, 0, requestedBasisPoints);
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (Ok(mid)) high = mid; else low = mid + 1;
        }
        return Settle(low, requestedBasisPoints, creatorFloorMinor, policy);
    }
}
