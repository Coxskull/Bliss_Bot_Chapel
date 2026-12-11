# Ask Alpha app chat integration

Status: corrected implementation awaiting independent review, **live AI NOT READY / NOT VERIFIED**.
The artwork dependency [PR #874](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/874) is merged and owner-deployed. [PR #876](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/876) implements owner policy AGM-ASK-ALPHA-PUBLIC-001 and the app chat integration. No production configuration, SQL or provider request was changed here. Do not self-merge or deploy.

## Default-off release control

The Railway app reads `ALPHA_ASK_ALPHA_FRONTEND_ENABLED` from ASP.NET configuration. Only the exact value `true` enables the optional chat UI. Missing, false, uppercase, or numeric values remain off. No deployment configuration was changed.

Both `/` and `/index.html` render the same homepage with `Cache-Control: no-store`. Enabled rendering verifies consent and disclosure controls before changing the AI marker and local-only disclosure text. Missing controls return the unmodified guided page, log one `ASK_ALPHA_FRONTEND_CONTROLS_MISSING` error, and do not authorize the gateway in CSP. The source remains default-off, and consent and marketing checkboxes start unchecked. Consent withdrawal clears AI history and suppresses late replies without claiming to cancel provider processing.

Only enabled homepage responses add the exact existing Supabase gateway origin to CSP `connect-src`. Authentication settings and restricted preview gates are unchanged. The app does not proxy provider requests or receive provider credentials.

The existing `alpha-public-intake` function allows the exact `https://app.alphacreativecontent.com` origin for `ask_alpha` chat only. Other app-origin actions, including corporate intake and image generation, fail before client creation. Existing corporate origins, method restrictions, content limits, consent, ingress attestation and receipt validation remain in place.

## Public text-chat policy

`supabase/migrations/20261211012000_alpha_ask_alpha_public_policy.sql` removes the manual current-month/24-hour meter hold, retired November exception, $1/day and $9/month application caps, fixed 6/IP/hour, 12/session/day and 100/day quotas, and global five-in-flight ceiling. It removes only the text ledger's shared $9 insert trigger, not the shared function or any image function/trigger. It does not change the provider project's budget or separately approved image controls, and introduces no replacement visitor quota.

Emergency enable/disable, private credentials, strict inputs, consent, request-key idempotency, single-in-flight/session and transaction-safe reserve/settle remain. Locks are scoped to the request and session, not all visitors. The existing $0.01 bounded-turn reservation and 400 output-token limit remain. Fresh overlapping requests get temporary backpressure, not quota errors. An abandoned same-session reservation becomes conservatively counted UNKNOWN after two minutes, well beyond the 15-second provider/body deadline. UNKNOWN never globally blocks text chat and is never treated as free.

The private `alpha_ask_alpha_usage_status` view reports actual historical evidence timestamps, conservative day/month expenses, and unresolved/in-flight counts. It does not reset or refresh billing evidence. Reserve/settle execution and monitoring reads remain service-role-only; public/anon/authenticated grants and ledger RLS remain closed.

## Routing contract

Ordinary consented Starter, creator, placement and services questions reach the existing model handler with canonical server-owned facts, including published Starter scope, proposed $149 price, 2/4/6 placement facts and manual creator review. The model is explanatory, not authoritative. Unpublished USD amounts and other currency symbols are rejected. Published prices, own-account/order actions, availability/exact geometry, payment/refund questions, privacy and human escalation stay local or use the existing read-only catalog. No consent or a disabled frontend keeps explanatory questions local.

Browser testing exposed that the existing “Can I talk to a human?” suggestion could reach AI after consent. Explicit human-help requests now receive local Contact-page guidance, after refund/dispute handling and before AI. EN/ES/RO regression cases cover this handoff. No support ticket, outreach, account write, payment, or campaign action is created.

Busy responses use bounded retry advice (1–60 seconds), preserve UNKNOWN receipts after uncertain dispatch, and never automatically redispatch.

## Observed validation

- Actual gateway, offline provider handler and full-widget VM routing tests: **36/36 pass**. Synthetic providers only. Canonical amount parity, grounded EN/ES/RO explanations, authoritative paths, 101 successive questions, bounded history, overlap and withdrawal are covered.
- Real private PostgreSQL 16: **13 acceptance groups pass**, `provider_calls=0`. Independently reproduces old 6/12/100 denials, then exercises the actual migration with 101 same-IP/session turns, $20 settled plus UNKNOWN cost, stale/null evidence, eight simultaneous sessions, single-session races, immutable idempotency, abandonment, disable/input/grants/RLS, above-reservation reviewed reconciliation, alerts, rollback and reapply. Image functions, shared guard, settle RPC and billing settings remain byte-identical.
- Task8, creator, order-status, browser-consent contract and notice/catalog checks pass.
- Reviewed app renderer, app routes, restricted-preview and public-advertiser tests: **243/243 pass**, including missing-controls guided fallback and exactly one error log. Earlier broader 247-test run predates the final renderer correction and is not a final-change result.
- Generated portal builds with flag unset and exact `true` pass static contracts and **12/12 tests each**.
- Real local app composer with synthetic gateway responses: unchecked consent sends zero AI requests; ordinary Starter/creator/placement questions produce three explanatory requests; price/human/order paths add zero; thirteen more questions leave the input enabled (16 total, history at most four, marketing false); withdrawing consent adds zero requests. Real generated portal: checked consent reaches the synthetic explanatory handler, price stays out of AI. Zero uncaught browser errors in both pages. The portal consent control requires scrolling the widget body at a 1280×633 viewport. Local fixtures do not establish hosted catalog availability.
- Earlier browser axe report: zero violations and two incomplete checks (existing suggestions ARIA and gradient contrast). It was not rerun on these corrections and is not a complete accessibility certification.
- The original-head financial CI failure was an unrelated PostgreSQL 40P01 reconciliation deadlock; its existing retry passed. No payment code was changed. New-head CI must pass separately.

## Monitoring, reconciliation and rollback

Use the existing operations monitor to run `scripts/ask-alpha-public-usage-status.sql` read-only, supplying `provider_budget_usd` from independently observed provider configuration. The previously displayed $20 budget is not changed by this work and must not be assumed to be a verified hard cutoff. The report exposes spending/evidence/reconciliation alerts and `application_spend_cutoff:false`; stale evidence is reported honestly, not used as a chat availability attestation. Wiring and operation of the existing monitor require owner verification.

For a genuinely verified UNKNOWN receipt, an authorized postgres operator may run `scripts/ask-alpha-reconcile-unknown.sql` with `confirm=VERIFIED_PROVIDER_RECEIPT`, `receipt_id`, `provider_request_id`, `output_hash`, `input_tokens`, `output_tokens`, `actual_usd` and `evidence_sha256`. Independently verify the exact provider receipt first; never guess a cost or copy conversation text into evidence. The script locks an UNKNOWN row, permits the actual reviewed amount to exceed the reservation, records an evidence hash/time and rejects replay. It performs no provider request and does not alter billing-attestation timestamps. It is not a public RPC or automatic job.

Owner-controlled rollback: disable the frontend and text handler first, restore the reviewed previous Edge text files if necessary, then apply `supabase/review/ask-alpha-public-policy-rollback.sql`. This restores the observed legacy text policy/shared text trigger while preserving receipts, reconciliation evidence and image controls. The migration can be reapplied after rollback. Do not discard UNKNOWN charges.

## Coordinated deployment, owner only

Independent review is required before merging, deployment or activation.

1. Review the migration, rollback, grants, reconciliation and routing together. Merge/deploy frontend corrections with the flag off.
2. **Do not deploy the repository's entire Edge directory.** [Claude's review](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/876#issuecomment-7606081347) found that deployed v60 has different image code and lacks the repository's unreleased image Batch file. This PR does not authorize those capabilities. Build the bundle with `node scripts/ask-alpha-chat-edge-bundle.mjs <empty-dir>`. It assembles the ten deployed v60 files (ezbr `e02ec030f9482d99109d59c5226851b6fdb5b36284ecd8cb2cfca8ac58669023`), using the read-back v60 image module in `supabase/review/edge-v60/agent-illustration.mjs` (4,770 bytes) instead of the repository's newer version, excludes `illustration-batch-results.mjs`, and fails unless exactly `index.ts` and `ask-alpha.mjs` differ from the recorded v60 hashes. The v60 baseline was recovered read-only: eight `.mjs` files match the deployed bundle byte-for-byte and `index.ts` matches its embedded original source. If the deployed version has advanced past v60, stop and rebuild the baseline rather than deploy repository image code.
3. Owner deploys that exact reviewed Edge bundle. Expected candidate hashes: `index.ts` `f20679761401d6fc853507b2de6eb799e200f3d72b152cf3c9484d0d3ae5d274`, `ask-alpha.mjs` `17d4b77bc12d04c1ded96174d5d24a55b46fcd7bca6a72a097aba40ef9680373`; all other files keep their v60 hashes listed in the builder. Post the new version and file-by-file hashes/readback. Only the two named text files may differ from the approved baseline; image files must remain identical and no Batch file may be added. Separate image authorization is the only alternative.
4. Owner applies the reviewed SQL migration and verifies grants, unchanged image controls, usage reporting and rollback readiness.
5. Only after coordinated backend readiness is confirmed may the owner enable the frontend and existing text service. No flag was changed here.
6. Perform the already authorized bounded acceptance: one consented question from each official origin, with independent ANSWERED/receipt_id and matching SETTLED cost readback, no raw PII in receipts, unchecked-consent guided fallback and local human help. No load test, image dispatch, payment or outreach. The withdrawn readiness probe must not be reused as a supposedly free check.

## Owner/admin prerequisites, names only

Independent review and deployment of the app and existing Edge function are required before activation. Verify the existing gateway configuration by name, never by disclosing values:

- `ALPHA_ASK_ALPHA_ENABLED`
- `OPENAI_API_KEY`
- `ALPHA_ASK_ALPHA_HASH_SECRET`
- `ALPHA_ASK_ALPHA_OPENAI_PROJECT_ID`
- `ALPHA_ASK_ALPHA_OPENAI_ORGANIZATION_ID`
- `ALPHA_ASK_ALPHA_INGRESS_VERIFIED`, backed by actual ingress/Cloudflare provenance
- Reviewed public text reserve/settle policy, conservative UNKNOWN accounting and actual spend monitoring
- The privacy notice's retention controls, including the 90-day cleanup job
- `ALPHA_ASK_ALPHA_FRONTEND_ENABLED`, separately reviewed on Railway and Vercel

Their current presence/readiness is not established by this change. Do not flip the frontend flag as evidence that the provider is ready. A genuine owner-authorized, consented provider turn and independently verified technical receipt are still required before claiming live Ask Alpha AI. No such turn was made here. STOP, authentication, credentials, production hosting and image controls remain unchanged.
