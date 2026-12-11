# Isolated quotation UI rehearsal

Bridge #571 authorizes staff/customer UI development using explicitly synthetic mocks, disabled by default. This standalone page is **outside** the .NET application's public and operations static roots. No production route or navigation is added. No API adapter, authentication override, provider, checkout or persistence is implemented.

From this directory, use an existing local static server bound to loopback, for example:

```sh
python3 -m http.server 18771 --bind 127.0.0.1 --directory /tmp/agm571-quotation-ui/frontend/quotation-preview
```

Normal `/` is disabled. Explicitly open `http://127.0.0.1:18771/?synthetic=1` for the rehearsal. Only exact loopback hostnames and that explicit flag enable fixtures. CSP blocks all connections and form submissions. No mock is a server integrity proof or actual offer. Currency, scope and terms are labeled synthetic. The clock is frozen for repeatable expiry scenarios.

Staff preview uses fixed fixture responses for 500 margin basis points, 1000 tax basis points and two validity days. Changed inputs refuse instead of calculating an amount in the browser. Issuance is permanently disabled. Customer review supports awaiting, superseded, expired, accepted, missing/unverified terms, empty and unavailable states. Consent starts unchecked. A simulated lost response keeps the same immutable request/key until replay; switching fixtures is blocked while its outcome is unknown. Memory-only state is intentionally lost on reload, with no automatic request.

Run `node --test scripts/custom-quote-ui-contract.test.mjs` from the repository root. Browser checks must also exercise the page. No existing source files, production settings or backend migrations are changed.

## API coordination, not an API contract extension

The acceptance body matches #899's current `{offerId, offerDigest, idempotencyKey, acceptedExactTerms}` shape. Money, identity, currency and time are never supplied. `syntheticTerms` and `syntheticTermsVerified` are **test-only**, not fields asserted to exist in the real API. Live wiring awaits Claude's reviewed immutable customer-safe scope/terms snapshot and canonical server integrity binding. Current #899 exposes only generic scope. Do not reconstruct terms from mutable source quotes or interpret a client boolean as server verification. The existing staff approval-source/independent-reviewer correction also remains required.

Any later live adapter must use existing authenticated same-origin/CSRF flows and authoritative server preview/acceptance results, preserve an unknown outcome's same request key, and fail closed when terms or server integrity are missing. It requires a separate reviewed change. No enabled issuance, payment or end-to-end purchase claim follows from this rehearsal.
