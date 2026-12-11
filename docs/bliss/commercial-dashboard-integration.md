# Commercial dashboard integration

This implementation is production-compatible source, not an enabled or deployed commercial journey. It starts from main `f2b19e5`, the reviewed custom quotation terms-v2 contract. It is separate from synthetic prototype PR #900.

## Entry points and authority

- Advertiser: `/advertiser-dashboard.html#custom-quotes`. Loads only after the protected `/api/advertisers/me` confirms the user's business. The adapter rechecks authentication and that same business before reading `/api/advertisers/my-custom-quotes`. Every request is same-origin, no-store, bounded by a timeout and refuses redirects. It displays exact issued terms, line descriptions, services, tax jurisdiction/basis/amount, total, original currency, validity, version and server state. It never shows ALPHA's internal margin to customers.
- Staff: `/commercial-desk.html`. Checks an authenticated staff lane and the existing protected readiness endpoint before showing the form. `POST /api/internal/custom-quote-desk/preview` carries quote ID, margin basis points, tax evidence/verification and validity, with fresh CSRF. No amount, currency, customer identity or timestamp comes from the client. Inputs invalidate old previews. Issuance is disabled.
- Wedding Planner, Economics and Mission Control link to the same staff desk. Existing evidence, approvals and historical records remain in their original authorized workspaces. Mission Control is `/operations#/status`; navigation grants no access.
- Creator: retains only its existing own invitations, inventory and historical compensation readback. No advertiser quotations, budgets or company margins are requested or exposed.
- Ask Alpha: existing public widget links to the signed-in quotation panel and explains its boundaries locally. It does not read private quotations, send them to a model or act on them.
- Checkout return links: recognizes only one exact `custom_quote_checkout=returned|cancelled` value from the announced backend contract. After protected business confirmation, the dashboard displays a fixed warning and reads its own quotations normally. The URL never establishes payment, cancellation or fulfillment; duplicate/unknown values are ignored, and no checkout request is sent.

## Disabled transaction boundary

`TRANSACTIONS_ENABLED = false` is shipped in `commercial-quotes.js`; no HTML, query parameter or browser storage setting enables it. The production page disables consent and acceptance. The reusable acceptance adapter is tested with an explicitly enabled offline dependency, never enabled on the production page.

The exact acceptance body is `{offerId, offerDigest, termsSha256, idempotencyKey, acceptedExactTerms}`. A request is frozen and saved under its own business and offer before sending. Unknown outcomes retain the same body across reload. No automatic retry or new key is generated. Changed terms while a request is unresolved require review, not a new acceptance. Only request identity/digests are saved, not service terms, money or credentials. Backend ownership, integrity, same-subject replay, idempotency and transaction gates remain authoritative.

The browser displays the returned document, but cannot reproduce the SHA of the server's exact stored JSON text by reserializing an object. It forwards the supplied `termsSha256`; missing or inconsistent terms fail closed. Fixed digests and mocked authentication exist only in test scripts.

## Backend dependencies and release limits

The deployed restricted ingress does not admit the new custom-quotation APIs or new desk/assets. Claude/ChatGPT must review any narrow, default-off ingress changes. This frontend does not modify authentication, STOP, runtime gates, migrations or edge allowlists.

The staff preview currently lacks the exact customer terms and terms digest. Issuance stays unavailable until the staff review contract supplies them. There is no staff custom-quotation list/readback API yet. Production/coordination costs are not supported by the current single-placement terms. No costs or intelligence are invented.

Payment instructions, bindings and reconciliation are Claude's Stage 5 backend work. No payment UI or checkout is included. Future individualized instructions must come from an authorized, verified, enabled backend with immutable offer/terms binding and provider identity recorded before settlement. No payment, fulfillment or international operational readiness is claimed from a preview or local fixture. Historical accepted Starter records and their reconciliation are preserved.

## Validation

Run from the repository root:

```sh
node --test scripts/commercial-dashboard-integration.test.cjs
node --test scripts/operator-console.test.cjs scripts/launch-navigation.test.cjs
node scripts/ask-alpha-order-status.test.mjs
node scripts/placement-offers-ui.test.mjs
node scripts/placement-quote-desk-ui.test.mjs
node scripts/country-native-public-pricing.test.mjs
```

For real browser checks of the production entry points with a synthetic backend:

```sh
node scripts/commercial-dashboard-fixture.cjs
```

Open `http://127.0.0.1:18772/__fixture?lane=advertiser`, then `/advertiser-dashboard.html#custom-quotes`; use `lane=staff` for `/commercial-desk.html`. Other supported lanes are `anonymous`, `advertiser-b`, and `creator`. The fixture server is loopback-only, marks every HTML page synthetic and refuses commercial writes. It never connects to a database or provider. `/__fixture/receipt` reports only test counters.

`node scripts/commercial-hosted-readback.mjs` performs bounded unauthenticated GETs on the official app origin, compares existing public advertiser assets to `origin/main`, and records only status, hashes and anonymous-session booleans. It never claims an authenticated journey or running-image provenance. Exact GitHub deployment metadata is a separate receipt.
