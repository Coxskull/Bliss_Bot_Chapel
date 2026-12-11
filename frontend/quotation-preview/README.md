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

The acceptance body matches reviewed #899 at `2f5bc3e`: `{offerId, offerDigest, termsSha256, idempotencyKey, acceptedExactTerms}`. Money, identity, currency and time are never supplied. Customer items carry `terms` (schema `alpha.custom-quote-terms/v1`) and `termsSha256`; all document fields are displayed without inventing service promises. `syntheticTermsVerified` and the fixed fixture digests are **test-only**, not real API fields or integrity proofs. The server hashes its exact stored document text and binds that digest into its HMAC. Do not reserialize the returned object to infer that stored-byte digest, reconstruct terms from mutable source quotes, or interpret a client boolean as server verification. Missing/malformed terms, digest or inconsistent offer fields fail closed.

Any later live adapter must use existing authenticated same-origin/CSRF flows and authoritative server preview/acceptance results, preserve an unknown outcome's same request key, and fail closed when terms or server integrity are missing. It requires a separate reviewed change. No enabled issuance, payment or end-to-end purchase claim follows from this rehearsal.
