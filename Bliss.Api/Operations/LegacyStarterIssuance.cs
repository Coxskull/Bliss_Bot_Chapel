namespace Bliss.Api.Operations;

// Issue #891: ALPHA no longer issues the fixed-price Starter package. Only NEW legacy offers, NEW customer
// acceptances and NEW checkout instructions are refused. Existing offers, idempotent replays, recovery of an already
// issued instruction for a historical accepted contract, status, receipts, refunds, reconciliation, fulfillment and
// closure are unchanged, so genuine prior orders stay serviceable and auditable.
// Rollback: Authentication:LegacyStarterIssuanceRetired=false restores the previous behaviour without a deploy of code.
public static class LegacyStarterIssuance
{
    public const string Error = "LEGACY_FIXED_PRICE_RETIRED";

    public static object Refusal => new
    {
        error = Error,
        detail = "The fixed-price Starter package is retired. ALPHA now prepares an individualized proposal in your market's currency. Existing accepted orders are unaffected.",
        policy = "issue-891",
        paymentInitiated = false,
    };
}
