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
| Money | `long` **minor units** only. ISO 4217 exponents are taken from an explicit table: JPY 0, USD/PHP/COP/DOP 2, KWD 3. Unknown or lower-case codes are refused. |
| Current markets | The seven current markets are PH (PHP), RO (RON), ID (IDR), MY (MYR), CO (COP), PA (USD) and DO (DOP), plus EUR for ES/PT/LT. |
| Provider rules | `StripeCurrencyRules` is kept **separate from ISO**. Only reviewed currencies are configured. The provider exponent and maximum digits come from Stripe's docs (COP 10, IDR 12, others 8). ISK and UGX, which are zero-decimal in ISO but sent to Stripe as two-decimal multiples of 100, are deliberately not configured. |
| Composition | `CustomQuoteCalculator.Compute`. The total is cost lines + staff margin (basis points, 0–100%, **no floor**) + verified tax (a verified 0 bp exemption is allowed). Rounding is half-up per basis-point share. |
| No invention | Missing or unverified market evidence, foreign-currency costs, a missing tax basis or invalid validity returns **`InformationRequired`** with machine-readable codes (for example `MARKET_EVIDENCE_REQUIRED`, `LOCAL_CURRENCY_COST_REQUIRED:1`). **No amount is produced, defaulted, converted or floored.** |
| Country-native | The quote currency must equal the market's local currency, and every cost line must already be in that currency. There is no FX restatement. |
| Customer budget | Optional. It is reported as `WithinBudget` or `ExceedsBudget` for staff; it never caps or alters the computed amount. |
| Binding | `QuoteOffer` binds quote ID, version, advertiser, order reference, amount, currency, issued and expires. `QuoteBinding.Issue(request)` computes from that same request and normalizes timestamps to whole UTC seconds. `QuoteBinding.Digest` is a **server-keyed HMAC-SHA256** (key ≥ 32 bytes) that refuses sub-second timestamps, is compared in constant time and is always recomputed from the stored offer. **The client never supplies a price.** |
| Acceptance | `QuoteAcceptance.Evaluate` checks the idempotency key, the digest and the customer **first on every request, including replays**, so a foreign or tampered request never learns that an acceptance exists. A legitimate same-key retry replays even after expiry; a different key gives `AlreadyAccepted`. Otherwise it accepts only the current version, before expiry. |
| Receipt matching | `QuoteReceiptMatcher.Match` settles only on: accepted, `paid`, live mode (when required), same quote and version, the **provider payment reference** issued for this accepted offer, valid digest, same currency (provider lower-case normalized), **exact** minor amount, and an **authoritative provider settlement time** within [accepted, expiry). A missing settlement time is a hold; checkout creation time is never used. The receipt and the quote must not already be processed. Every other outcome is a distinct hold (`AmountMismatch`, `CurrencyMismatch`, `DigestMismatch`, `QuoteMismatch`, `PaidAfterExpiry`, `Duplicate`, `TestMode`, `NotPaid`, `NotAccepted`). **Nothing is auto-corrected, charged or refunded.** |
| Reporting | `CommercialReporting.GroupByCurrency` gives per-currency totals and counts. **There is deliberately no cross-currency grand total.** |

Tests (`Bliss.Tests/Domain/CustomQuoteContractTests.cs`) use three **fictional** markets with distinct economic
assumptions and minor units:
- PH/PHP (2 decimals, 12% tax, within budget);
- JP/JPY (0 decimals, 10% tax, budget exceeded and flagged);
- KW/KWD (3 decimals, verified 0% tax).

They also cover the missing-evidence, foreign-currency, unknown-currency, margin-range, binding, acceptance, receipt and
reporting rules.

## Later stages (each a separate reviewed PR; none enabled before its own acceptance)

1. **Persistence (delivered: `20261211060000_CustomQuotePersistence`, schema `commercial`, append-only).**
   - `custom_quote_offers`: one row per quote version, with the minor-unit breakdown, an `amount = subtotal + margin + tax` CHECK, an uppercase ISO currency, whole-second validity of at most 30 days, a unique binding digest, the approving decision, and idempotency. An insert trigger requires sequential versions, keeps the advertiser across versions, and refuses a new version once any version is accepted (`QUOTE_VERSION_NOT_SEQUENTIAL`, `QUOTE_ADVERTISER_CHANGED`, `QUOTE_ALREADY_ACCEPTED`).
   - `custom_quote_acceptances`: one per offer. A trigger enforces the same advertiser, the exact digest, the validity window and the current version only.
   - **Issue and acceptance are serialized in the database.** Both triggers take one transaction-scoped advisory lock per quote (`commercial.lock_quote`) before their checks, so a new version cannot race past an acceptance, or the reverse. Callers must use READ COMMITTED (the default), so each check reads committed state after the lock.
   - `custom_quote_receipt_outcomes`: append-only provider observations, each with its own id, provider, provider event id (unique per provider), receipt id, provider payment reference and observation time. An asynchronous payment is recorded as a `NOT_PAID` hold and later as a new `MATCHED` observation; nothing is rewritten. **At most one `MATCHED` per offer, per provider payment reference and per provider receipt.** A trigger re-checks the exact amount, currency and settlement window, and `MATCHED` requires live mode, a payment reference and a paid time.
   - `custom_quote_settled_by_currency`: a per-currency view, with no cross-currency total.
   - **Rollback is scoped.** `CREATE SCHEMA commercial` (no `IF NOT EXISTS`) fails if the schema already exists. `Down` refuses while any evidence exists. Otherwise it drops exactly the objects it created, by name, children before parents and without CASCADE; an unrelated dependent object fails the whole rollback. The schema is dropped only if it is then empty.
   - Behaviour is tested on real PostgreSQL in `Bliss.Tests/Persistence/CustomQuotePersistencePostgresTests.cs`, using a throwaway database on the loopback CI fixture.

   The existing `decimal` `QuoteVersion` history is not rewritten. The binding key is server configuration, never in code or the database. Production application is a separate reviewed step, because RestrictedPreview production does not auto-migrate.

   **Required of the wiring stages:** issue and accept inside one transaction each, at READ COMMITTED. Record every provider event as its own observation, keyed by `(provider, provider_event_id)`, with the provider payment reference. Never infer settlement from a missing or held observation.
2. **Staff Commercial Desk (delivered, default-off: `StaffCustomQuoteDeskController`, `CustomQuoteDesk`).**
   - The source is one **approved single-placement quote** from the existing placement desk: an evidence-backed rate, an author, and a different reviewer's `APPROVED` decision on the current version. The cost line is that version's line amount, converted to minor units **exactly** (a fractional result is refused, never rounded). It counts as evidence only while the rate recommendation is from the placement desk, has a known confidence and is within the desk's freshness policy.
   - Server-owned: the advertiser (opportunity, then program, then advertiser), the market (the recommendation's active market, which must be in the opportunity's country), the latest effective non-superseded `MarketEconomicProfile` (must be `VERIFIED`), the currency (the quote version's, which must be the market's local currency), the approval decision, the order reference (`AQ-<quote>-V<n>`), the issue time and the next offer version.
   - Staff supply only the margin in basis points, the tax jurisdiction, rate and source reference with their own verification, and the validity period in days (at most 30). The request types have no amount, currency, identity, budget or timestamp field, and a test pins this.
   - `POST /api/internal/custom-quote-desk/preview` returns the computation, the `InformationRequired` codes, any issuance blockers and a `previewSha256` over the reviewed terms. It writes nothing.
   - `POST /api/internal/custom-quote-desk/issue` additionally requires all of the following:
     - `Runtime:CustomQuoteDesk:IssuanceEnabled`;
     - the server binding key `CustomQuotes:BindingKey` (base64, at least 32 bytes);
     - the stage 2 schema;
     - `TermsReviewed`, an idempotency key, and the exact `previewSha256`, recomputed at issuance;
     - an issuer other than the plan author.
     **One READ COMMITTED transaction** runs, in this order:
     1. Take `commercial.lock_quote`.
     2. Check for a replay under that lock. The same issuer and key return the stored offer **only if both the stored reviewed `previewSha256` and the stored issuer-input digest (`inputSha256`: margin, tax fields, validity) equal the request's**. Changed inputs presented with an old preview digest, or any other mismatch, are refused with `IDEMPOTENCY_KEY_REUSED`.
     3. Take a `FOR SHARE` lock on the source `Quotes` row. Every `QuoteService` revision, approval decision and outcome updates that row, so none can commit during the issuance.
     4. **Re-read** the approved version, the approval decision, the market, the market profile and the rate evidence, then recompose for the next version. **Current placement eligibility** is re-checked with the placement desk's own rules:
        - exactly one line, at the recommended target, in the recommendation's currency;
        - a current approved match (`StaffPlacementQuoteController.CurrentApprovedMatchAsync`) for the same creator and opportunity;
        - the reviewed plan digest still equal to `PlanSha256` of the current recommendation;
        - the market in the opportunity's country;
        - effectively available inventory.

        Any failure is reported as `CURRENT_PLACEMENT_ELIGIBILITY_REQUIRED:<code>`. The preview digest also binds each line's `PlanSha256` and the market profile's id, version, verification and effective time, so a change to any of that evidence refuses with `PREVIEW_CHANGED`.
     5. Refuse if the issuer is the plan author, if information is missing, or if the recomputed preview differs (`PREVIEW_CHANGED`).
     6. Insert the offer. Database refusals such as `QUOTE_ALREADY_ACCEPTED` are returned as conflicts.

     The customer sees nothing and no payment exists until stages 3–4 below.
   - **Scope: `SINGLE_PLACEMENT_ONLY`.** Every response says so. This is one approved creator placement, not a complete creative production quote. Responses also report `customerBudget: NOT_EVALUATED`; a currency-matched budget from a server-owned record comes in the follow-up.
   - The new paths are not on the restricted-preview edge allowlist (`PublicAdvertiserRegistrationGate`), so production does not expose them even before the switches are checked. Adding them is part of a reviewed enablement. HTTP tests confirm that a request without the CSRF token is refused (400), and that with it neither a customer nor an operator reaches preview or issue while the desk is off (403).
   - Both switches are off by default: `Runtime:CustomQuoteDesk:Enabled` and `Runtime:CustomQuoteDesk:IssuanceEnabled`.
   - Additional cost kinds (production, coordination, media, third party) need their own server-owned evidence records before they can be composed. They are not typed in by hand.
3. **Customer acceptance (delivered, default-off: `AdvertiserCustomQuotesController`, `CustomQuoteAcceptance`).**
   - The advertiser is resolved from the active business membership, as for the existing placement offers.
   - `GET /api/advertisers/my-custom-quotes` lists only the advertiser's own offers whose stored digest verifies under the server key, newest first and at most 20. Each shows the amount in its own currency, the validity and the state: `AWAITING_ACCEPTANCE`, `SUPERSEDED`, `EXPIRED` or `ACCEPTED`.
   - `POST /api/advertisers/my-custom-quotes/accept` takes `{ offerId, offerDigest, idempotencyKey, acceptedExactTerms }`, with no amount, currency, identity or time. It runs in one READ COMMITTED transaction:
     1. Read the offer within the advertiser's own scope. A foreign offer is `NOT_FOUND` and is never disclosed.
     2. Take `commercial.lock_quote`, shared with issuance.
     3. Verify the stored digest under the server key.
     4. Refuse if the accepting person is the issuing staff member.
     5. Apply `QuoteAcceptance.Evaluate`: integrity and identity first on every request, then replay, current version and expiry.
     6. Insert, with the database clock as the acceptance time; the stage 2 trigger re-checks everything.

     A retry by the same person with the same key and digest replays. Anything else against an accepted offer is `ALREADY_ACCEPTED`.
   - **Immutable customer terms, bound to the offer and the acceptance.**
     - At issuance the composer builds `alpha.custom-quote-terms/v1` from server records only: the scope (`SINGLE_PLACEMENT_ONLY`), each line's kind and description, the services amount (subtotal plus margin; the margin is never shown separately), the tax jurisdiction, rate and amount, the total in the offer's currency, the validity, `agreementOnly: true` and `paymentInstructionsIncluded: false`. No legal service terms are invented.
     - Its exact text is stored, as a JSON string, with its SHA-256 in the offer's append-only evidence.
     - The HMAC binding becomes **v2**, which includes that terms digest (v1 is unchanged for offers without terms). Acceptance presents the binding digest, so the trigger-checked acceptance is cryptographically bound to exactly these terms.
     - The customer view shows the terms document exactly as stored. The accept request must also present the `termsSha256` it was shown.
     - Stored terms that don't hash to their digest, or a binding that doesn't verify, are hidden from the list and refused as `STORED_OFFER_INTEGRITY_FAILED`.
     - This limited API is not an end-to-end purchase: no payment, delivery or legal terms are represented.
   - Switches: `Runtime:CustomQuoteAcceptance:Enabled` (default off), plus `CustomQuotes:BindingKey` and the schema. The paths are not on the restricted-preview edge allowlist. Responses state `paymentInitiated: false` and `paymentInstructions: NOT_AVAILABLE`.
4. **Payment instructions (implemented offline; schema NOT applied; default-off; inert without the provider key).**
   - **Plan** (`Bliss.Domain/Commercial/CustomQuotePayment.cs`):
     - only an accepted, current, unexpired offer, with acceptance inside `[issuedAt, now]`;
     - the exact provider amount via `StripeCurrencyRules`; unconfigured currencies such as THB are refused;
     - a session expiry that never outlives the offer, checked against the 30-minute minimum on the actual whole-second value and **re-checked immediately before the request**, with a 2-minute margin;
     - metadata carrying the server binding digest.
   - **The complete provider request is a canonical snapshot**, including the success and cancel URLs, which only display state. It is persisted with its SHA-256 **before** any request and re-sent byte-for-byte with its deterministic idempotency key (`alpha-cq-<offer>-a<n>`).
   - **Attempt rule (`NextAttempt`):** a new attempt is allocated only after terminal unpaid evidence: a confirmed non-creation or a session that expired unpaid.
     - An unknown creation retries the **same** attempt within the provider's 24-hour key retention, and is held for reconciliation after that.
     - An open session is reused.
     - Pending, linked, settled or held payments refuse.
     - At most 5 attempts.
   - **Schema `20261211120000_CustomQuotePayments`** (additive, append-only; **not applied in production**):
     - `custom_quote_payment_instructions`: bound by trigger, under `commercial.lock_quote`, to the current accepted unexpired offer. Currency and expiry are derived from it. The snapshot must hash and must name the offer and binding digest; the key must be deterministic; attempts must be sequential with the previous one terminal; no payment may be in progress and the offer must not be settled.
     - `custom_quote_payment_bindings`: the Checkout Session identity, unique per provider, recorded **before** any link.
     - `custom_quote_payment_events`: the lifecycle. `PAYMENT_LINKED` carries the **PaymentIntent**, distinct from the session and unique per provider and per instruction. Session and payment events need a binding, and an expiry can't follow a payment.
     - A scoped `check_settlement`: `MATCHED` additionally requires a pre-recorded session **and** a linked PaymentIntent of the same offer and instruction.
     - Down is one statement: it locks first, refuses while evidence exists, and restores the stage 2 check verbatim.
   - **Service (`CustomQuoteCheckoutService`):** in one locked transaction, check ownership, then binding integrity (v2 terms), then the attempt decision, then persist the instruction. Then, before sending: the window re-check and **live merchant identity** (the existing restricted readback). An instruction created in this request but never sent is closed as `CREATION_FAILED_CONFIRMED`. Then the provider request with the persisted snapshot, then the binding (a link is returned only after it), then the URL. A rejection closes the attempt; an unknown outcome leaves it for an identical retry.
   - **Endpoints, default-off** via `Runtime:CustomQuotePayments:Enabled` (plus acceptance, binding key and provider key):
     - `POST /api/advertisers/my-custom-quotes/checkout {offerId}` returns `{checkoutUrl, attempt, reused}`, or 403, 404, 409 `{error}` or 503 `{error}`.
     - `POST /api/internal/custom-quote-desk/reconcile {offerId}` (staff) returns `{recorded: [...]}`.
   - **Stripe adapter (`StripeCustomQuoteCheckoutProvider`):** **inert** until the owner provisions `ALPHA_STRIPE_CUSTOM_QUOTE_CHECKOUT_KEY`, a restricted `rk_` key, never `sk_`. It converts the snapshot field for field (`price_data`, never a fixed Price) and sends the `Idempotency-Key`.
     - 400, 402, 403 and 404 mean rejected (nothing created); 409, 429, 5xx and transport failures mean unknown.
     - Session reads expand `payment_intent.latest_charge`; the paid time comes from the succeeded charge.
     - **Independent money readback:** a paid session is linked or matched only when the session `amount_subtotal` and the expanded PaymentIntent's `amount_received` and `currency` are all present and equal the session `amount_total` and `currency`. Anything missing or contradictory is `HELD_FOR_RECONCILIATION` (no link, no receipt outcome, no new attempt). The eight pilot markets are exercised end to end on a throwaway database with a fake provider in `CommercialBridgeEightMarketCheckoutPostgresTests`.
     - **Line-item readback:** the session read also expands `line_items`. A paid session is linked or matched only when that complete list (`has_more: false`) holds exactly the one line the persisted request asked for: the same quantity, unit amount and currency, with line and session totals equal to quantity x unit amount. The quantity is compared first, so a different quantity (or a split, discount or extra line) is held even when the aggregate total, subtotal and received money all agree. The hold is recorded as `alpha:held:<session>:line:<code>`.
     - **Recovery:** for each pilot market, `CommercialBridgeEightMarketRecoveryPostgresTests` replays the acceptance, loses a provider request, loses a provider response (session created, caller never told), repeats checkout and runs concurrent and repeated reconciliation. The frozen terms and the byte-identical request survive, and there is exactly one instruction, binding, PaymentIntent link and MATCHED outcome per offer.
     - **HTTP end to end:** `CustomQuoteCheckoutHttpTests` drives the real ASP.NET pipeline (fictional identities, CSRF, rate limits, DI with a fake provider and an in-process merchant read) through list, accept, checkout and staff reconcile for each pilot market, plus the refusals. The test found that both advertiser identities the controller accepts were refused by the advertiser API boundaries. `GET /api/advertisers/my-custom-quotes` and `POST .../accept` and `.../checkout` are now opened there by exact method and path, under the same drafts switch the membership lookup already needs. The restricted-preview edge gate is unchanged and still does not expose them.
     - **Stage 7 on this branch (selective #910 port):** production orders and their append-only lifecycle, the staff orders readback (`GET /api/internal/custom-quote-desk/orders`), staff production routes, and the customer's own `POST /api/advertisers/my-custom-quotes/accept-delivery`. All of them are default-off (`Runtime:CustomQuoteProductionLifecycle:Enabled`). The migration is offline and is not applied anywhere.
     - **One payment predicate:** opening an order, every forward step and every `RESUMED` require exactly one MATCHED settlement (the order's own), no observation needing a staff decision (`NOT_PAID` and a same-payment `DUPLICATE` are informational), and no held payment attempt. The precedence is `PRODUCTION_SETTLEMENT_NOT_UNIQUE`, then `PRODUCTION_PAYMENT_REVIEW_REQUIRED`, then `PRODUCTION_PAYMENT_HELD`, after the lifecycle-order checks. `ON_HOLD` stays allowed, and payment holds are never cleared. `CustomQuoteProductionLifecycle.PaymentBlock` mirrors this in the domain, and the fulfillment projection shows `PAYMENT_REVIEW`.
     - **Serialization:** `check_settlement` now takes the per-quote lock for every observation, before the non-MATCHED early return. Settlement observations, payment events and production events therefore all serialize on one lock. `CustomQuoteProductionPaymentReviewPostgresTests` covers both commit orders for a late contradictory observation and for a late hold.
   - **Currencies:** the merchant account is US-domiciled with a USD default. Presentment currencies beyond the configured list, and THB, stay refused until verified against provider capability.
5. **Reconciliation (implemented offline).** Staff-triggered provider **reads** only, never webhook payloads or return URLs.
   - A paid, succeeded session is linked only if the provider's own records name this offer: the client reference, plus the offer id and binding digest in both the session and PaymentIntent metadata. Otherwise it is `HELD_FOR_RECONCILIATION`.
   - `QuoteReceiptMatcher` then records exactly one event-keyed observation. Only an exact match is `MATCHED`, and it settles once; mismatched amounts are recorded as observations and never settle.
   - An expired unpaid session gives `SESSION_EXPIRED_UNPAID`. A completed but unpaid session gives `PAYMENT_PENDING`.
   - Refunds, disputes and partial payments are held for staff, never auto-corrected. Fulfillment integration is the next stage: Creative Factory, Wedding Planner and Mission Control react only to `MATCHED`.
## Legacy Starter path (kept, not extended)

`StarterLivePaymentReadback`, `StarterArtworkDelivery`, `StarterCustomerLifecycle` and the Stripe receipt journal keep
their exact `14900 usd` checks, so genuine prior orders, refunds, support and audit records stay verifiable. **New
fixed-price issuance is removed by the public-removal work (Factory).** No Stripe object is deleted or deactivated;
retiring old links is a separate reviewed step.
