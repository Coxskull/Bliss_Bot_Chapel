# Commercial dashboard integration

This is production-compatible frontend source. It is not deployed and does not activate any commercial feature. It starts from main `f2b19e5` (custom quotation terms v2) and consumes the backend contracts in #901/#903 exactly as their controllers define them. It is separate from synthetic prototype PR #900.

## Entry points and authority

- Advertiser: `/advertiser-dashboard.html#custom-quotes`. Loads only after the protected `/api/advertisers/me` confirms the user's own business. Every request is same-origin, no-store, timeout-bounded and refuses redirects. The card shows the exact issued terms, line descriptions, services, tax jurisdiction/basis/amount, total in the original currency (0/2/3 minor units, no conversion), validity, version and server state. ALPHA's internal margin is never shown to customers.
- Staff: `/commercial-desk.html`. Requires one staff role (`bliss.operator` or `bliss.admin`), no advertiser lane, and the protected readiness endpoint. Preview, issue and reconcile each recheck the same staff session email and send a fresh CSRF token. No amount, currency, customer identity or timestamp comes from the client.
- Wedding Planner, Economics, Creative Academy and Mission Control (`/operations#/status`) link to the desk and to the existing preparation/fulfillment workspaces. Navigation grants no access; each destination enforces its own role checks.
- Creator: keeps only its own invitations, inventory and historical compensation readback. No advertiser quotations, budgets or margins are requested.
- Ask Alpha: answers all 12 journey stages (discovery, creator/inventory, economics, costing, quotation, customer dashboard, acceptance, checkout, settlement, manufacture, fulfillment, delivery/Mission Control) locally in EN/ES/RO. It never reads private quotations, sends them to a model, or treats a return URL or pasted "paid"/"MATCHED" text as proof.

## Authority for commercial actions

There is no browser enable switch. `TRANSACTIONS_ENABLED` stays `false`; an adapter is authorized for customer writes only after a successful protected own-quotation list, because that endpoint is itself gated server-side by the acceptance switch, binding key and active business membership. A failed list revokes that authority. Server gates (default-off acceptance, payment and issuance switches, binding key, restricted provider key, merchant verification, return-origin allow-list) remain authoritative.

- Acceptance: body exactly `{offerId, offerDigest, termsSha256, idempotencyKey, acceptedExactTerms}`, only for an offer from the latest own list, with explicit consent. The body is frozen and saved in `sessionStorage` per business and offer before sending. An unknown outcome keeps the same body across reload; a later authoritative ACCEPTED read with matching digests clears it without another POST. No automatic retry or key rotation.
- Checkout: explicit button only, for an accepted, current, unexpired own offer. `POST /api/advertisers/my-custom-quotes/checkout` sends only `{offerId}`. The response must be exactly `{checkoutUrl, attempt 1..5, reused}` with an `https://checkout.stripe.com/c/pay/...` URL; it is shown as a link opened in a new tab, never followed automatically. Recovery storage holds only `{offerId, offerDigest, termsSha256}`. An unknown outcome allows an explicit retry of the same offer only; the server's per-offer lease and attempt key decide reuse. Server error codes map to fixed messages; response text is never rendered.
- Return links: one exact `custom_quote_checkout=returned|cancelled` value shows a fixed warning. It never establishes payment, cancellation or fulfillment.
- Staff issuance: requires the server preview to be `issuable:true` with no blockers **and** to include `termsJson` (the original server document) plus `termsSha256`. The desk hashes the original bytes and checks scope, amounts, tax and validity before enabling review. The issue body is exactly the ten original server fields, plus `extraCosts` only when reviewed references exist; it is saved before sending and frozen for explicit same-key retry after an unknown outcome.
- Commission review: the staff form requires an explicit rate of 2,000–2,500 basis points (20–25%) and zero legacy margin. For every positive placement, the desk independently checks the owner-policy integer split using the server's floor-and-clamp rule; extra services are excluded from commission. A missing, infeasible or mismatched allocation blocks issuance. This is a defensive client check, not a replacement for the server's configured policy, creator-floor verification or authorization. Verify the server policy is the same owner-approved interval before activation. A historical saved request outside the new interval remains untouched and blocks new issuance until explicitly reconciled; eligible same-key recovery and legacy saved requests without a commission field remain unchanged.
- Staff reconciliation: explicit `{offerId}` request; only recorded uppercase observation codes are displayed. No payment or fulfillment state is inferred. Protected `/api/internal/custom-quote-desk/orders` readback shows recorded attempts, holds, fulfillment, and action capabilities. Reading or selecting an order never reconciles it. Refreshing staff access clears the list. Production authorization is a gate only; no production-order action is implemented.
- Optional extra costs: up to ten `{kind, description, benchmarkObservationId, quantity}` references in the staff JSON editor, no amount or budget. Kinds are `PRODUCTION`, `COORDINATION`, `MEDIA`, `THIRD_PARTY`; quantity is 1–1000. The server owns benchmark eligibility and price. Exact issuance recovery freezes the nested references. `PLACEMENT_AND_SERVICES` terms must contain the reviewed extra kinds/descriptions; ordinary offers remain `SINGLE_PLACEMENT_ONLY`. Staff sees sourced cost lines and server-reported budget fit, never a guessed budget or conversion.
- Customer fulfillment: the additive #904 `fulfillment` and `capabilities` fields render recorded stage/next step/actor and govern action availability. Payment-started list envelopes are valid; they do not by themselves prove payment. Held or production-ready quotations cannot request checkout when the server denies it.

## Backend dependencies (not frontend work)

- #905 `b482ce57b10c7872318d7cf8420ddc08bfae30d3` now supplies original `termsJson` alongside parsed `terms` and `termsSha256`. The source-level byte contract is resolved. Compiled composer receipts, including Unicode and escaped text, verify through the existing frontend review logic; parsed-object reserialization is correctly refused. Issuance still requires all server gates, evidence, independent issuer and deployed contracts. This is not enabled HTTP or live issuance proof.
- Customer/staff fulfillment and payment evidence readback require #904; extra cost references require #905. Older deployments may refuse these routes or references. No fallback fabricates data.
- Customer budget entry and custom-quotation production-order/Factory-event creation are not implemented by the backend. Budget remains `NOT_EVALUATED` without a customer record. A production-ready gate is not manufacture, delivery or completion proof.
- Independent retest at #903 `e5f051b` (including #901 `84ae493`) now passes 55 scoped provided PG16/domain/provider tests. The independent actual-parser full-refund, partial-refund and dispute reproducer passes: all held, zero new MATCHED rows. The former 7f75b94 failure is historical, not the current finding. No real provider or payment was used.
- The deployed restricted ingress does not admit the new APIs or desk assets; this frontend does not modify authentication, STOP, runtime gates, migrations or edge allowlists.

## Validation

Run from the repository root:

```sh
node --test scripts/commercial-dashboard-integration.test.cjs scripts/commercial-checkout-workflow.test.cjs \
  scripts/commercial-desk-workflow.test.cjs scripts/commercial-journey-guidance.test.cjs \
  scripts/operator-console.test.cjs scripts/launch-navigation.test.cjs
node scripts/commercial-dashboard-screens.cjs /tmp/commercial-evidence   # needs playwright and Chrome, as in CI
```

`scripts/commercial-dashboard-fixture.cjs` is a loopback-only synthetic backend. It marks every page synthetic, keeps an in-memory record per lane, counts each synthetic action, and has no database or provider (`/__fixture/receipt` reports `provider: NONE`, `database: NONE`). Its Stripe-shaped URL is never opened. Scenarios cover lost acceptance/checkout/issuance responses, busy and payment-linked holds, expired/superseded offers, missing terms, bad digests, disabled and unavailable services, XSS text and tenant switches.

`node scripts/commercial-hosted-readback.mjs` performs bounded unauthenticated GETs on the official app origin and records only status, hashes and anonymous-session booleans. It is not evidence of an authenticated journey or of the running image.

`scripts/fixtures/commercial-desk-b482-terms.json` preserves synthetic original-byte receipts from the compiled #905 composer at the stated head. The desk workflow tests verify their backend-produced digests without regenerating expected bytes in JavaScript. The corresponding scoped backend run passed 34 tests (composer, HTTP default-off/CSRF gates and receipt export). No enabled staff HTTP preview/issuance or production data was exercised.
