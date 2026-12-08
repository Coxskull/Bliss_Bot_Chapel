# AGM-015 T02: internal Academy assessment workspace

Owner authorization: Factory #383 comment `7508738600`. Review: `7508844328`.

## Executable provisioning (no manual SQL)

Provisioning runs **in-process** inside the existing Bliss Railway service, using its own database connection (`InternalAssessmentProvisioning`, `Bliss.Api/Operations`). There is no endpoint and no new secret.

It is triggered by one setting on the Bliss service, `ACADEMY_INTERNAL_ASSESSMENT_PROVISIONING`:

| Value | Effect |
|---|---|
| unset | Nothing runs (the default). |
| `INSPECT` | Read-only preflight. Never writes. |
| `APPLY` | Creates the workspace only when the database is clean and unambiguous. Otherwise it reports and writes nothing. |

The command runs **once per service start**. It prints exactly one log line, `T02_INTERNAL_ASSESSMENT_RECEIPT {json}`, and normal startup then continues. Any error yields a fixed refusal category with no SQL, connection or exception text.

### Refusals (nothing is written)

| Outcome | Cause |
|---|---|
| `REFUSED_INVALID_MODE` | Any value other than exactly `INSPECT` or `APPLY`. |
| `REFUSED_WRONG_TARGET` | The existing `BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST` / `_NAME` pins are set and do not match the live connection. |
| `REFUSED_MIGRATIONS_NOT_CURRENT` | A pending migration is **not** on the reviewed allowlist of migrations unrelated to T02. The receipt lists every pending migration ID. |
| `REFUSED_SCHEMA_CONTRACT_MISSING` | A table, column or unique index that T02 writes or reads is absent. The receipt lists them. |
| `REFUSED_CONFIGURED_WORKSPACE_CONFLICT` | `ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID` already points somewhere else. |
| `REFUSED_AMBIGUOUS_OR_CONFLICTING` | Some workspace other than the exact provisioned one carries an explicit internal marker, or the fixed identifiers are taken by other data. |

An explicit internal marker means:
- status `INTERNAL_ASSESSMENT`;
- a source system containing `INTERNAL`;
- an advertiser named as Alpha internal.

### Scoped migration guard

Restricted production deliberately leaves some migrations unapplied. They have their own owner-gated one-shot installers.

The command does not require "no pending migrations". It requires two things:
1. Every pending migration is on `UnrelatedPendingMigrations`, a reviewed allowlist.
2. The exact T02 schema contract is present, checked read-only through `information_schema` and `pg_indexes`.

The allowlist currently holds one entry, `20261205010000_CreatorIndustryEvidence`. That migration creates `CreatorIndustryEvidence` plus a `ContentItems` index and touches no T02 table; a test pins this. The command never applies any migration.

### What APPLY creates

One serializable transaction writes:

| Table | Row |
|---|---|
| `Advertisers` | `a1fa0215-0002-4000-8000-00000000a001`, "ALPHA INTERNAL - ACADEMY ASSESSMENT (NOT A CUSTOMER)", no website or country |
| `WeddingPlannerWorkspaces` | `a1fa0215-0002-4000-8000-00000000b001`, primary, status **`INTERNAL_ASSESSMENT`**, source `ALPHA_INTERNAL_ASSESSMENT` |
| `WeddingPlannerAuditEvents` | one `WORKSPACE_OPENED` event, actor `OWNER_AUTHORIZED_T02_PROVISIONING` |

Later starts report `ALREADY_PRESENT_VERIFIED` and write nothing. Existing customer records are never read beyond counts and are never modified.

### Receipt fields (non-secret)

- `mode`, `outcome`;
- `expectedWorkspaceId`, `expectedAdvertiserId`;
- `migrationsCurrent`, `target`;
- total `workspaces` and `advertisers` counts;
- `internalCandidates`: workspace and advertiser IDs, status, source, exact-internal and provisioned flags;
- `created`, `configuredWorkspace`;
- `latestBrandDnaStatus`, `workspaceStatus`, `at`.

## Commercial isolation (enforced, not descriptive)

The workspace status is `INTERNAL_ASSESSMENT`, never `ACTIVE`. Every existing commercial path already requires an `ACTIVE` primary workspace:
- starter offer and checkout;
- paid-image provider consent;
- placement offers and quotes;
- commercial, affiliate, fleet and lead-generation proposals;
- advertiser operator review;
- creator allocation;
- advertiser placement offers and campaign drafts.

The two paths that did not check status now refuse anything that is not `ACTIVE`:
- creative approval decisions;
- campaign handoff (approval, planning and campaign creation).

The internal advertiser has no account, registration receipt, contact data or program, so public advertiser registration and self-service cannot reach it. Factory import and custody additionally require the workspace to carry the internal status.

## Activation (ChatGPT, owner-authorized)

1. **Merge and deploy** through the existing Railway production service.
2. **Inspect.** Set `ACADEMY_INTERNAL_ASSESSMENT_PROVISIONING=INSPECT` and redeploy. Read the receipt from the deployment logs:
   - `INSPECT_PRESENT_VERIFIED`: already provisioned.
   - `INSPECT_ABSENT`: provisioning is safe.
   - Anything else: stop and report.
3. **Apply.** Set it to `APPLY` and redeploy. The receipt must be `CREATED` (or `ALREADY_PRESENT_VERIFIED`) with exactly one provisioned internal candidate.
4. **Remove the trigger.** Remove `ACADEMY_INTERNAL_ASSESSMENT_PROVISIONING`; leaving it set is harmless but noisy.
5. **Activate.** Set `ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID=a1fa0215-0002-4000-8000-00000000b001` (this is a separate decision; the command never sets it).

**Deactivation** (preferred over deletion): unset `ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID`. Every internal route closes immediately, and evidence is never deleted.

## Identities for independent assessment

Current inventory (7508966035): 2 operator accounts, 0 admin, 0 reviewer.

- **Producer or importer: an existing operator account, unchanged.** It needs a subject in `ApprovedTestSubjects` **and** `ApprovedRegistrationOperatorSubjects`, with `app_metadata.bliss_roles = ["bliss.operator"]`.
  - It can save and confirm Brand DNA, create briefs, upload candidates and import held artwork.
  - Operators **cannot** record Academy reviews; the review route requires `bliss.reviewer` or `bliss.admin`.
- **Reviewer: a different real person.** That person's own existing Supabase account needs:
  - `app_metadata.bliss_roles = ["bliss.reviewer"]`;
  - `app_metadata.bliss_review_workspace_ids = ["a1fa0215-0002-4000-8000-00000000b001"]`;
  - its subject in `ApprovedTestSubjects` only, **not** `ApprovedRegistrationOperatorSubjects`.

  This scope is review-only and workspace-scoped: the reviewer cannot write, import or reach other workspaces.
- **Do not add the reviewer role to an operator account.** Staff access requires exactly one role and no review-workspace claim, so the change would remove that operator's existing duties.
  - Repurposing the second operator account is acceptable only if the owner confirms it belongs to a different person whose operator duties can be given up.
  - Otherwise the reviewer is an existing non-operator account owned by an independent person.
- **The setting changes are owner-confirmed configuration only:** Supabase `app_metadata` and the Railway approved-subject list. No new service or secret.

## Genuine assessment evidence

- **Independent PASS** (`INDEPENDENT_PASS`): the operator uploads a genuine artwork that this person actually produced, under the internal brief, through `POST …/production/briefs/{id}/candidates`. The distinct reviewer then records the review, and the verified subjects prove independence.
- **Factory artwork:** the operator imports a `CLEARED_FOR_CLIENT` parent through `POST /api/internal/factory-artwork/{asset}/academy-candidate`. It is assessed under live custody, but its producer stays UNVERIFIED (the Factory records no verified requester), so it cannot be counted as an independent PASS.
