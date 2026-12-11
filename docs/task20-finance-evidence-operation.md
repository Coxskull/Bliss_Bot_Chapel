# Task20 — Ask Alpha finance evidence operation

**Policy scope update, December 11, 2026:** The availability limits below describe the legacy text policy, not current public chat. AGM-ASK-ALPHA-PUBLIC-001 removed text-chat $1/day and $9/month application caps, fixed visitor quotas, stale-meter and UNKNOWN availability holds. Do not restore them through monitoring or month-close operations. The existing image lane retains its separately approved controls. Current text monitoring, retention, reconciliation and known-usage handling are documented in [the app integration runbook](bliss/agm-ask-alpha-app-ai.md). The provider budget remains owner-controlled and is not established as a hard cutoff by these scripts.

This is an internal operating contract, not approval to create an organization admin key, change limits or mark provider usage current. The existing public Ask Alpha gateway remains separate from finance administration.

## Execution environment

Use a trusted finance workstation or an expressly approved isolated finance runner. Do not place an organization admin API key in the Vercel frontend, public Edge Function, Factory worker, GitHub repository, or shared logs. Provision the existing approved admin credential into the isolated runtime using its secret manager; set the exact Ask Alpha Production project ID from the owner account. Do not use a project inference key as an admin credential. No credentials in chat, command-line arguments, exports, or CI artifacts.

Required environment names:
- ALPHA_OPENAI_FINANCE_ADMIN_KEY
- ALPHA_ASK_ALPHA_OPENAI_PROJECT_ID

## Read-only collection

Run the existing collector using Node 22:

    node scripts/task20-collect-openai-cost-evidence.mjs --self-test
    node scripts/task20-collect-openai-cost-evidence.mjs

The first command uses only local fixtures. The second reads the active exact project and UTC month costs using the documented project retrieval and Costs API. It does not call a model or update the database. A nonzero exit or incomplete coverage is a hold, never proof of zero spend. The collector currently requires at least one attributed cost row, so an empty new-month report requires human verification. The evidence's queriedThroughUtc is the query endpoint, not proof of the provider's reporting freshness.

For the next UTC month close, collect both periods in one private evidence packet:

    node scripts/task20-collect-openai-cost-evidence.mjs --month-close-pair

Run only after the UTC boundary. The packet includes both period records, distinct SHA-256 digests of their exact compact UTF-8 JSON evidence bytes, and explicit review-required status. The collector does not attest provider reporting freshness, approve the close, or execute the rollover SQL. Empty or incomplete cost attribution still fails closed; do not manufacture a zero-spend report. Retain the exact compact JSON evidence bytes privately and verify the two hashes independently before using them as evidence references.

## Reconciliation gate

Before any meter refresh, verify actual provider reporting freshness, project/organization identity, complete month coverage, current authoritative ledger, and zero unresolved UNKNOWN or RESERVED turns. Account for reporting lag and overlapping usage conservatively. Maintain the existing $1 daily and $9 monthly application limits, consent, request rate limits, and fail-closed behavior. Do not reduce an existing same-month external cost value solely from a lower observed report. Do not automatically roll over the month or backdate verification.

A separate reviewed implementation must bind fresh evidence to an atomic guarded database update, exact UTC month, correct project, no unresolved reservations and an independently approved freshness/lag policy. A later scheduler must not treat a successful HTTP call or a recent timestamp as verified billing. Until then, owner-supplied current billing evidence and an authorized manual reconciliation remain the operational path.

## Reviewed month transition (not automatic)

At the UTC month boundary the current gateway refuses a mismatched month. Never set a new month simply because the calendar changed. Before an operator uses `scripts/task20-rollover-reviewed-month.sql`, the finance owner must approve the month-close method and separately review the previous month's final cost evidence and current month's fresh evidence, including reporting lag and unresolved reservations. Retain both private evidence documents and their exact SHA-256 references, the previous meter snapshot, and the committed readback. Do not proceed with incomplete prior-month reporting. New-month input includes at least $0.01 conservative headroom, even if verified provider cost is zero. The script requires the exact adjacent UTC months, previous verified timestamp, distinct evidence hashes, nondecreasing prior final amount, new evidence within one hour, and zero UNKNOWN/RESERVED turns. It does not create or verify evidence, approve policy, schedule execution, or alter the gateway's daily/monthly limits. It does not change prior turn history. A missed month requires separately reviewed recovery, not a skipped-month reset.

## Acceptance

- Dedicated offline CI self-test passes.
- Exact project identity and actual provider Costs API behavior read-only verified, without exposing credentials.
- Secure runner and separate least-privilege database reconciliation path reviewed.
- Freshness and month rollover policy approved and enforced.
- Failure, stale, or missing evidence never enables paid calls.

References: https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/usage/methods/costs and https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/projects/methods/retrieve
