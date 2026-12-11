# Ask Alpha app chat integration

Status: code integration ready for independent review, **live AI NOT READY / NOT VERIFIED**.
This branch includes the homepage artwork work from [PR #874](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/874). Merge that PR first; do not merge or deploy this branch without independent owner review.

## Default-off release control

The Railway app reads `ALPHA_ASK_ALPHA_FRONTEND_ENABLED` from ASP.NET configuration. Only the exact value `true` enables the optional chat UI. Missing, false, uppercase, or numeric values remain off. No deployment configuration was changed.

Both `/` and `/index.html` render the same homepage with `Cache-Control: no-store`. Enabled rendering verifies that consent and disclosure controls exist before changing the AI marker and local-only disclosure text. The source remains default-off, and consent and marketing checkboxes start unchecked. Consent withdrawal clears AI history and suppresses late replies without claiming to cancel provider processing.

Only enabled homepage responses add the exact existing Supabase gateway origin to CSP `connect-src`. Authentication settings and restricted preview gates are unchanged. The app does not proxy provider requests or receive provider credentials.

The existing `alpha-public-intake` function allows the exact `https://app.alphacreativecontent.com` origin for `ask_alpha` chat only. Other app-origin actions, including corporate intake and image generation, fail before client creation. Existing corporate origins, method restrictions, content limits, consent, ingress attestation, receipt validation, and SQL budget controls remain in place.

## Routing contract

Consented general informational questions can reach the existing AI handler. Published prices, Starter scope, creator/account help, order status, refunds, and real-estate/placement facts remain local or use the existing read-only catalog. This preserves established routing tests and avoids replacing authoritative facts with model output.

Browser testing exposed that the existing “Can I talk to a human?” suggestion could reach AI after consent. Explicit human-help requests now receive local Contact-page guidance, after refund/dispute handling and before AI. EN/ES/RO regression cases cover this handoff. No support ticket, outreach, account write, payment, or campaign action is created.

## Observed validation

- `node --test scripts/ask-alpha-app-gateway.test.mjs scripts/task20-ask-alpha-offline-acceptance.test.mjs scripts/agm-ui360-artwork.test.mjs`: **31/31 pass**. Gateway tests execute the actual TypeScript handler with synthetic dependencies; provider receipt tests are offline fixtures, not genuine provider evidence.
- `ask-alpha-task8.test.mjs`, `ask-alpha-creator.test.mjs`, `task20-hosted-browser-consent-smoke.mjs`, `task20-main-public-ai-notice-release.test.mjs`: pass.
- `task20-ask-alpha-history-negative.mjs`: nine denials plus valid/default-off cases pass, zero provider/database calls.
- Real ASP.NET `AskAlphaFrontendTests` and `AppDomainRouteTests`: **11/11 pass**. Initial fixture setup failed because public registration isolation requires matching issuer/registration settings; corrected fixture tests both Supabase and non-Supabase preview modes without relaxing production gates.
- Focused `FrontendTests`, restricted-preview, and public-advertiser gate tests: **247/247 pass** (includes frontend tests above; counts overlap).
- Local browser, real ASP.NET app, provider traffic blocked by browser domain allowlist, synthetic `fetch` responses only: flag absent keeps panel hidden, zero AI requests; enabled but unchecked consent makes zero requests; checked consent sends the existing chat payload with marketing false; human-help, creator and Starter questions make zero AI requests; withdrawal during a pending reply suppresses that reply; renewed consent sends empty AI history; known unavailability falls back locally without retry. Zero uncaught browser errors.
- Browser axe WCAG 2A/2AA: zero violations; two incomplete checks (existing suggestions ARIA and gradient/pseudo-element contrast) require manual review. This is not a complete accessibility certification.
- Local strict-preview banner covered suggested buttons; equivalent questions were exercised through the real composer. The strict preview correctly blocked its existing catalog route, and the widget kept its fail-closed catalog response. Hosted production behavior was not tested.
- Both local servers and the task-owned browser were stopped. No paid provider, production database, secrets, STOP, identity-provider, or hosting settings were changed.

## Owner/admin prerequisites, names only

Independent review and deployment of the app and existing Edge function are required before activation. Verify the existing gateway configuration by name, never by disclosing values:

- `ALPHA_ASK_ALPHA_ENABLED`
- `OPENAI_API_KEY`
- `ALPHA_ASK_ALPHA_HASH_SECRET`
- `ALPHA_ASK_ALPHA_OPENAI_PROJECT_ID`
- `ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID`
- `ALPHA_ASK_ALPHA_INGRESS_VERIFIED`, backed by actual ingress/Cloudflare provenance
- SQL governor readiness and reconciled provider billing, including the existing per-turn/day/month bounds
- The privacy notice's retention controls, including the 90-day cleanup job
- `ALPHA_ASK_ALPHA_FRONTEND_ENABLED`, separately reviewed on Railway and Vercel

Their current presence/readiness is unknown in this change. Do not flip the frontend flag as evidence that the provider is ready. A genuine owner-authorized, consented provider turn and independently verified technical receipt are still required before claiming live Ask Alpha AI. No such turn was made here.
