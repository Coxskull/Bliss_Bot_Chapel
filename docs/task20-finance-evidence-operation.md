# Task20 — Ask Alpha finance evidence operation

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

## Reconciliation gate

Before any meter refresh, verify actual provider reporting freshness, project/organization identity, complete month coverage, current authoritative ledger, and zero unresolved UNKNOWN or RESERVED turns. Account for reporting lag and overlapping usage conservatively. Maintain the existing $1 daily and $9 monthly application limits, consent, request rate limits, and fail-closed behavior. Do not reduce an existing same-month external cost value solely from a lower observed report. Do not automatically roll over the month or backdate verification.

A separate reviewed implementation must bind fresh evidence to an atomic guarded database update, exact UTC month, correct project, no unresolved reservations and an independently approved freshness/lag policy. A later scheduler must not treat a successful HTTP call or a recent timestamp as verified billing. Until then, owner-supplied current billing evidence and an authorized manual reconciliation remain the operational path.

## Acceptance

- Dedicated offline CI self-test passes.
- Exact project identity and actual provider Costs API behavior read-only verified, without exposing credentials.
- Secure runner and separate least-privilege database reconciliation path reviewed.
- Freshness and month rollover policy approved and enforced.
- Failure, stale, or missing evidence never enables paid calls.

References: https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/usage/methods/costs and https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/projects/methods/retrieve
