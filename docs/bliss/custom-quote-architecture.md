# Individualized country-native quotes: contract and staged architecture (issue #891)

Owner policy (2026-12-11): ALPHA services have **no universal fixed price**, minimum, fixed tier or exchange-rate-only
conversion. Each customer receives an individualized quote in their market's own currency, built from evidence. The
fixed $149 Starter package is retired as a *current* offer; historical Starter receipts and their exact legacy
reconciliation remain readable and auditable.

## Stage 1: domain contract (this PR, no runtime wiring)

`Bliss.Domain/Commercial/CustomQuoteContract.cs`. It is pure and deterministic: no persistence, HTTP, provider call or
clock read.

| Concern | Rule |
|---|---|
| Money | `long` **minor units** only. ISO 4217 exponents are taken from an explicit table: JPY 0, USD/PHP/COP 2, KWD 3. Unknown or lower-case codes are refused. |
| Composition | `CustomQuoteCalculator.Compute`. The total is cost lines + staff margin (basis points, 0–100%, **no floor**) + verified tax (a verified 0 bp exemption is allowed). Rounding is half-up per basis-point share. |
| No invention | Missing or unverified market evidence, foreign-currency costs, a missing tax basis or invalid validity returns **`InformationRequired`** with machine-readable codes (for example `MARKET_EVIDENCE_REQUIRED`, `LOCAL_CURRENCY_COST_REQUIRED:1`). **No amount is produced, defaulted, converted or floored.** |
| Country-native | The quote currency must equal the market's local currency, and every cost line must already be in that currency. There is no FX restatement. |
| Customer budget | Optional. It is reported as `WithinBudget` or `ExceedsBudget` for staff; it never caps or alters the computed amount. |
| Binding | `QuoteOffer` binds quote ID, version, advertiser, order reference, amount, currency, issued and expires. `QuoteBinding.Digest` is a **server-keyed HMAC-SHA256** (key ≥ 32 bytes), compared in constant time and always recomputed from the stored offer. **The client never supplies a price.** |
| Acceptance | `QuoteAcceptance.Evaluate`: Accepted only for the current version, before expiry, with an untampered digest and the offer's own advertiser. The same idempotency key replays; a different key after acceptance gives `AlreadyAccepted`. |
| Receipt matching | `QuoteReceiptMatcher.Match` settles only on: accepted, `paid`, live mode (when required), same quote and version, valid digest, same currency (provider lower-case normalized), **exact** minor amount, created before expiry, and a receipt and quote not already processed. Every other outcome is a distinct hold (`AmountMismatch`, `CurrencyMismatch`, `DigestMismatch`, `QuoteMismatch`, `PaidAfterExpiry`, `Duplicate`, `TestMode`, `NotPaid`, `NotAccepted`). **Nothing is auto-corrected, charged or refunded.** |
| Reporting | `CommercialReporting.GroupByCurrency` gives per-currency totals and counts. **There is deliberately no cross-currency grand total.** |

Tests (`Bliss.Tests/Domain/CustomQuoteContractTests.cs`) use three **fictional** markets with distinct economic
assumptions and minor units:
- PH/PHP (2 decimals, 12% tax, within budget);
- JP/JPY (0 decimals, 10% tax, budget exceeded and flagged);
- KW/KWD (3 decimals, verified 0% tax).

They also cover the missing-evidence, foreign-currency, unknown-currency, margin-range, binding, acceptance, receipt and
reporting rules.

## Later stages (each a separate reviewed PR; none enabled before its own acceptance)

1. **Persistence.** Add minor-unit amount columns to `QuoteVersion` (alongside the existing `decimal` columns, without
   rewriting history), plus `QuoteOffer` (binding fields, digest, expiry) and `QuoteAcceptance` (idempotency key unique
   per quote). The binding key is server configuration, never in code or the database.
2. **Staff Commercial Desk.** Compose a quote from the existing `MarketEconomicProfile`, `InventoryRateBenchmark` and
   creator-placement evidence. Staff see `InformationRequired` codes, enter margin and tax basis, and issue an offer
   that is human-approved through the existing `QuoteApprovalDecision`.
3. **Customer acceptance.** The advertiser dashboard shows the issued offer (amount formatted in its own currency) and
   accepts with CSRF and an idempotency key. The tenant is bound to the ACTIVE membership.
4. **Payment instructions.** These are generated per accepted offer, carrying the quote ID, version and digest in
   provider metadata. **They stay disabled until stage 5 is verified.** No automatic charging and no amount supplied
   by the client.
5. **Reconciliation.** Generalize the read-only provider readback from the fixed `14900`/`usd` checks to
   `QuoteReceiptMatcher`. Settlement, artwork delivery and closure require `Matched`. Mission Control and the Factory
   readback report per currency.

## Legacy Starter path (kept, not extended)

`StarterLivePaymentReadback`, `StarterArtworkDelivery`, `StarterCustomerLifecycle` and the Stripe receipt journal keep
their exact `14900 usd` checks, so genuine prior orders, refunds, support and audit records stay verifiable. **New
fixed-price issuance is removed by the public-removal work (Factory).** No Stripe object is deleted or deactivated;
retiring old links is a separate reviewed step.
