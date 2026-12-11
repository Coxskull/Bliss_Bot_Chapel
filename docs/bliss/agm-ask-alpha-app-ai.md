# Ask Alpha app chat integration

Status: public policy and [hardening PR #879](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/879) are merged and owner-deployed as Edge v62. [Claude's bounded live acceptance](https://github.com/Alpha-Galaxy/alpha-shipping-yard-test/issues/571#issuecomment-7607139995) passed on both official origins with two provider requests and matching SETTLED receipts. This follow-up changes only reply presentation and documentation; automated monitor wiring is still blocked on the actual existing configuration path.
The artwork dependency [PR #874](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/874) and public-policy [PR #876](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/876) are merged. The owner deployed the reviewed ten-file chat-only Edge bundle and applied migrations `20261211012000` and `20261211020000`. Read-only metadata confirms v62 ACTIVE; aggregate usage has zero UNKNOWN, RESERVED or stale receipts at this check. No production configuration, SQL or provider request is changed by this follow-up. Do not self-merge or deploy.

## Plain-text presentation and operational readback, December 11, 2026

The widget removes paired `**` emphasis markers only from displayed AI replies, including multiline emphasis. It still renders via `textContent`, never HTML. Visitor and guided text, unmatched markers, original AI history and the server's receipt/hash remain unchanged. This addresses the literal Markdown seen during Claude's live acceptance without changing model instructions or making another provider request.

The existing `alpha_ask_alpha_receipts_retention_90d` cron job is active on `45 3 * * *` (03:45 UTC). Its exact command deletes only SETTLED receipts with `created_at < now() - interval '90 days'`, preserving UNKNOWN and RESERVED. The last three observed runs, December 8–10, succeeded. The live ledger has five SETTLED receipts and zero receipts older than 90 days. This confirms the configured deletion predicate, recent execution and empty backlog; it does not demonstrate deletion of an aged live receipt or provider-controlled retention.

The private usage view is accessible and reports conservative current-month spend of $0.000214, zero UNKNOWN/in-flight/stale receipts, and current historical external evidence at this readback. The recorded external amount is $0.93; it is not reset or refreshed here. The existing read-only report is `scripts/ask-alpha-public-usage-status.sql`. No configured alert consumer was found in this checkout, local monitor candidates, deployed Edge function names, or database cron job names. The owner selected use of an existing local monitor but has not supplied its actual path. Automated wiring and alert delivery therefore remain unverified; no substitute service, scheduler or outbound alert was created.

Follow-up validation: 40/40 gateway/handler/widget-routing tests and adjacent creator, creator-placement, Task8, consent and notice checks pass. The literal-emphasis regression failed before the one-line presentation fix and passes after it. Real local browser checks at 1440px and 390px show plain-text emphasis, inert HTML text, original AI history, usable input, zero requests with unchecked/withdrawn consent and zero uncaught errors, using synthetic gateway responses only.
The private PostgreSQL suite passes 18 acceptance groups, including the exact observed cleanup predicate applied to synthetic aged SETTLED/UNKNOWN/RESERVED and recent SETTLED receipts. Only the aged SETTLED receipt is removed; the transaction rolls back after checking. No live deletion, job change or billing-evidence update was performed.

## Default-off release control

The Railway app reads `ALPHA_ASK_ALPHA_FRONTEND_ENABLED` from ASP.NET configuration. Only the exact value `true` enables the optional chat UI. Missing, false, uppercase, or numeric values remain off. No deployment configuration was changed.

Both `/` and `/index.html` render the same homepage with `Cache-Control: no-store`. Enabled rendering verifies consent and disclosure controls before changing the AI marker and local-only disclosure text. Missing controls return the unmodified guided page, log one `ASK_ALPHA_FRONTEND_CONTROLS_MISSING` error, and do not authorize the gateway in CSP. The source remains default-off, and consent and marketing checkboxes start unchecked. Consent withdrawal clears AI history and suppresses late replies without claiming to cancel provider processing.

Only enabled homepage responses add the exact existing Supabase gateway origin to CSP `connect-src`. Authentication settings and restricted preview gates are unchanged. The app does not proxy provider requests or receive provider credentials.

The existing `alpha-public-intake` function allows the exact `https://app.alphacreativecontent.com` origin for `ask_alpha` chat only. Other app-origin actions, including corporate intake and image generation, fail before client creation. Existing corporate origins, method restrictions, content limits, consent, ingress attestation and receipt validation remain in place.

## Public text-chat policy

`supabase/migrations/20261211012000_alpha_ask_alpha_public_policy.sql` removes the manual current-month/24-hour meter hold, retired November exception, $1/day and $9/month application caps, fixed 6/IP/hour, 12/session/day and 100/day quotas, and global five-in-flight ceiling. It removes only the text ledger's shared $9 insert trigger, not the shared function or any image function/trigger. It does not change the provider project's budget or separately approved image controls, and introduces no replacement visitor quota.

Emergency enable/disable, private credentials, strict inputs, consent, request-key idempotency, single-in-flight/session and transaction-safe reserve/settle remain. Locks are scoped to the request and session, not all visitors. The existing $0.01 bounded-turn reservation and 400 output-token limit remain. Fresh overlapping requests get temporary backpressure, not quota errors. An abandoned same-session reservation becomes conservatively counted UNKNOWN after two minutes, well beyond the 15-second provider/body deadline. UNKNOWN never globally blocks text chat and is never treated as free.

The private `alpha_ask_alpha_usage_status` view reports actual historical evidence timestamps, conservative day/month expenses, and unresolved/in-flight counts. It does not reset or refresh billing evidence. Reserve/settle execution and monitoring reads remain service-role-only; public/anon/authenticated grants and ledger RLS remain closed.

### In-flight and receipt hardening

`20261211020000_alpha_ask_alpha_inflight_hardening.sql` sweeps abandoned RESERVED receipts from any session to conservatively counted UNKNOWN when a fresh reservation succeeds. It uses `FOR UPDATE SKIP LOCKED` to avoid waiting on concurrent settlement. The private view also reports `stale_in_flight_receipts` directly, even when no new traffic arrives. A rejected reservation rolls back its sweep; this is not an automatic cleanup job.

Per-network advisory locking permits at most three simultaneous RESERVED dispatches per hashed ingress identity. A global count supplies a soft breaker at 50 in-flight dispatches, not a strictly serialized global ceiling; independent concurrent transactions can briefly overshoot it. Neither control is a daily/monthly quota or spending cutoff. Per-network backpressure returns 429 with a two-second suggestion; capacity backpressure returns 503 with five seconds and `provider_request_sent:false`. No provider call occurs on either denial.

Completed responses with verified model, tier, usage and provider ID now settle the known cost even if output validation withholds their text. The browser receives `AI_ANSWER_WITHHELD` and guided fallback, never the unsafe answer. A provider HTTP 429 with a valid `x-request-id` settles at zero cost and zero tokens, with `AI_PROVIDER_BUSY` and bounded retry advice. Missing/invalid request IDs, HTTP 503, unverified usage/model/tier and transport failures remain UNKNOWN. Receipt-commit failures still suppress any answer. No automatic redispatch is added.

## Routing contract

Ordinary consented Starter, creator, placement and services questions reach the existing model handler with canonical server-owned facts, including published Starter scope, proposed $149 price, 2/4/6 placement facts and manual creator review. The model is explanatory, not authoritative. Unpublished USD amounts and other currency symbols are rejected. Published prices, own-account/order actions, availability/exact geometry, payment/refund questions, privacy and human escalation stay local or use the existing read-only catalog. No consent or a disabled frontend keeps explanatory questions local.

Browser testing exposed that the existing “Can I talk to a human?” suggestion could reach AI after consent. Explicit human-help requests now receive local Contact-page guidance, after refund/dispute handling and before AI. EN/ES/RO regression cases cover this handoff. No support ticket, outreach, account write, payment, or campaign action is created.

Busy responses use bounded retry advice (1–60 seconds), preserve UNKNOWN receipts after uncertain dispatch, and never automatically redispatch.

## Hardening validation

- Actual gateway, offline handler and full-widget routing: **38/38 pass**, synthetic providers only.
- Private PostgreSQL 16: **17 acceptance groups pass**, `provider_calls=0`, including global abandonment, stale reporting, three-per-network backpressure, the 50-dispatch soft breaker, unchanged image/settle functions and finance evidence, data-preserving hardening rollback and reapply.
- Task8, creator, creator-placement, order-status, consent-contract and notice/catalog checks pass.
- The v61-based builder produces ten files, only `ask-alpha.mjs` changed; no image Batch import is included.
- Real local browser composer with synthetic gateway failures passes: unchecked/withdrawn consent adds zero requests; repeated withheld replies leave input usable and failed replies out of AI history; capacity and provider-busy messages distinguish whether a provider request was sent. No uncaught browser errors. No live provider call was made.

## Previous public-policy validation

The following results belong to the previously merged public-policy change, not new full-suite runs for this hardening:

- Actual gateway, offline provider handler and full-widget VM routing tests: **36/36 pass**. Synthetic providers only. Canonical amount parity, grounded EN/ES/RO explanations, authoritative paths, 101 successive questions, bounded history, overlap and withdrawal are covered.
- Real private PostgreSQL 16: **13 acceptance groups pass**, `provider_calls=0`. Independently reproduces old 6/12/100 denials, then exercises the actual migration with 101 same-IP/session turns, $20 settled plus UNKNOWN cost, stale/null evidence, eight simultaneous sessions, single-session races, immutable idempotency, abandonment, disable/input/grants/RLS, above-reservation reviewed reconciliation, alerts, rollback and reapply. Image functions, shared guard, settle RPC and billing settings remain byte-identical.
- Task8, creator, order-status, browser-consent contract and notice/catalog checks pass.
- Reviewed app renderer, app routes, restricted-preview and public-advertiser tests: **243/243 pass**, including missing-controls guided fallback and exactly one error log. Earlier broader 247-test run predates the final renderer correction and is not a final-change result.
- Generated portal builds with flag unset and exact `true` pass static contracts and **12/12 tests each**.
- Real local app composer with synthetic gateway responses: unchecked consent sends zero AI requests; ordinary Starter/creator/placement questions produce three explanatory requests; price/human/order paths add zero; thirteen more questions leave the input enabled (16 total, history at most four, marketing false); withdrawing consent adds zero requests. Real generated portal: checked consent reaches the synthetic explanatory handler, price stays out of AI. Zero uncaught browser errors in both pages. The portal consent control requires scrolling the widget body at a 1280×633 viewport. Local fixtures do not establish hosted catalog availability.
- Earlier browser axe report: zero violations and two incomplete checks (existing suggestions ARIA and gradient contrast). It was not rerun on these corrections and is not a complete accessibility certification.
- The original-head financial CI failure was an unrelated PostgreSQL 40P01 reconciliation deadlock; its existing retry passed. No payment code was changed. New-head CI must pass separately.

## Monitoring, reconciliation and rollback

After applying the hardening migration, use the existing operations monitor to run `scripts/ask-alpha-public-usage-status.sql` read-only, supplying `provider_budget_usd` from independently observed provider configuration. The previously displayed $20 budget is not changed by this work and must not be assumed to be a verified hard cutoff. The report exposes spending/evidence/reconciliation/stale-in-flight alerts and `application_spend_cutoff:false`; stale evidence is reported honestly, not used as a chat availability attestation. Wiring and operation of the existing monitor require owner verification. If rolling back hardening, restore the pre-hardening monitoring query as well because the old view lacks the stale column.

For a genuinely verified UNKNOWN receipt, an authorized postgres operator may run `scripts/ask-alpha-reconcile-unknown.sql` with `confirm=VERIFIED_PROVIDER_RECEIPT`, `receipt_id`, `provider_request_id`, `output_hash`, `input_tokens`, `output_tokens`, `actual_usd` and `evidence_sha256`. Independently verify the exact provider receipt first; never guess a cost or copy conversation text into evidence. The script locks an UNKNOWN row, permits the actual reviewed amount to exceed the reservation, records an evidence hash/time and rejects replay. It performs no provider request and does not alter billing-attestation timestamps. It is not a public RPC or automatic job.

Owner-controlled rollback: disable the frontend and text handler first, restore the reviewed previous Edge text files if necessary, then apply `supabase/review/ask-alpha-public-policy-rollback.sql`. This restores the observed legacy text policy/shared text trigger while preserving receipts, reconciliation evidence and image controls. The migration can be reapplied after rollback. Do not discard UNKNOWN charges.

For hardening-only rollback, use `supabase/review/ask-alpha-inflight-hardening-rollback.sql` to restore the `20261211012000` reserve and view without touching the ledger. Restore the v61 text handler/widget and pre-hardening monitoring query together. Swept UNKNOWN receipts remain UNKNOWN and counted.

## Coordinated deployment, owner only

Independent review is required before merging, deployment or activation.

1. Review the hardening migration, rollback, grants, receipt handling and widget together. Preserve existing flags; no activation is authorized by this follow-up.
2. **Do not deploy the repository's entire Edge directory.** [Claude's review](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/876#issuecomment-7606081347) identified unreleased image Batch code. Build with `node scripts/ask-alpha-chat-edge-bundle.mjs <empty-dir>`. The builder now uses the verified owner-deployed v61 baseline, preserves its ten-file set and read-back image module in `supabase/review/edge-v60/agent-illustration.mjs`, excludes `illustration-batch-results.mjs`, and fails unless only `ask-alpha.mjs` differs. If production has advanced beyond v61, stop and re-verify that baseline.
3. Owner deploys that exact reviewed Edge bundle **before the hardening migration**, so the handler recognizes the new backpressure errors. Candidate `ask-alpha.mjs` SHA-256: `5ebca7608d67b083c77333cb26c5cc72a4084487673c8b720215bd8e12b22dfc`. Unchanged `index.ts`: `f20679761401d6fc853507b2de6eb799e200f3d72b152cf3c9484d0d3ae5d274`. All other files keep their v61 hashes listed in the builder. Post file-by-file readback.
4. Owner applies `20261211020000`, updates the monitoring query and widget, and verifies private grants, unchanged image controls, stale reporting and rollback readiness. This is independent of flag state.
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
