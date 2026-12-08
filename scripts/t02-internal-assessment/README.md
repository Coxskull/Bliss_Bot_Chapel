# AGM-015 T02: internal Academy assessment workspace (one-off provisioning)

Source only. **Do not execute** without explicit owner authorization. ChatGPT owns preflight and apply, as for migrations.

## When to use this

Use it only if the owner's authorized read finds **no** existing, demonstrably internal (Alpha-owned, non-customer) workspace. Never repurpose, rename or designate a customer advertiser or workspace.

## What it writes

The script writes exactly the canonical rows that `WeddingPlannerService.OpenPrimaryWorkspaceAsync` writes for a staff-opened workspace:

| Table | Row |
|---|---|
| `Advertisers` | `a1fa0215-0002-4000-8000-00000000a001`, name `ALPHA INTERNAL - ACADEMY ASSESSMENT (NOT A CUSTOMER)`, no website or country, description stating it is never billed, contacted, registered or delivered to |
| `WeddingPlannerWorkspaces` | `a1fa0215-0002-4000-8000-00000000b001`, primary, `ACTIVE`, source `ALPHA_INTERNAL_ASSESSMENT`, key `agm-015-t02-internal-academy-assessment-v1` |
| `WeddingPlannerAuditEvents` | one `WORKSPACE_OPENED` event, actor `OWNER_AUTHORIZED_T02_PROVISIONING` |

It does **not** create:
- Brand DNA, briefs, candidates or reviews;
- accounts, roles or credentials;
- configuration, provider calls or payments.

## Safety

- **Single transaction**, with `lock_timeout 5s` and `statement_timeout 30s`.
- **Idempotent:** a re-run is a no-op that re-verifies the postconditions.
- **Aborts with nothing written** if any of these exist:
  - an advertiser with the internal name but another ID;
  - the fixed advertiser ID with different data;
  - the workspace ID with a different advertiser or key;
  - the key used by another workspace;
  - the advertiser holding another workspace.
- **Rehearsed in CI** (`InternalAssessmentProvisioningRehearsalTests`, PostgreSQL 16 and 18) on a separate disposable database built from the exact exported idempotent migration SQL. The rehearsal covers:
  - the name conflict;
  - running twice;
  - canonical model read-back;
  - the verification query;
  - the tamper check;
  - rollback;
  - rollback refusal once dependents exist.

## Operator execution (owner-authorized only)

1. **Preflight.** Confirm the target is the Bliss production Postgres:
   - Railway project `fb33c1b7-03fb-42c8-89b1-081951a738fd`;
   - Postgres service `6aa78407-1632-48c9-8ea4-0289a7d36a5b`;
   - every migration applied (the application's `/health/ready` migration check, or `__EFMigrationsHistory` matching the deployed head).

   Take or confirm a current backup.
2. **Read first.** Run `verify.sql`. Zero rows means not provisioned; one row means it is already provisioned.
3. **Apply.** Use the existing authorized database path, with the connection string from Railway's own variable and never printed:

   ```
   psql "$DATABASE_URL" -X -v ON_ERROR_STOP=1 -f scripts/t02-internal-assessment/provision.sql
   ```

   Expect `NOTICE: T02_PROVISION_OK`. Any `T02_PROVISION_*` exception means nothing was written; report it and stop.
4. **Verify.** Run `verify.sql` again. It must return exactly one row with:
   - `workspace_status=ACTIVE`;
   - `internal_name=true`;
   - `no_contact_data=true`;
   - `opened_events=1`.

   Report only these identifiers and statuses.
5. **Designate (separate owner decision).** Set `ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID=a1fa0215-0002-4000-8000-00000000b001` on the Bliss Railway service. Restricted mode then opens that workspace's Academy routes, and only to verified staff and assigned reviewers.
6. **Identities (owner, configuration only, no new service):**
   - **Staff:** subject in `ApprovedTestSubjects` and `ApprovedRegistrationOperatorSubjects`, with the server-issued `bliss.operator` or `bliss.admin` role.
   - **Reviewer (a different account):** `bliss.reviewer` plus `bliss_review_workspace_id=a1fa0215-0002-4000-8000-00000000b001` in Supabase `app_metadata`.
7. **Brand DNA.** Staff save and confirm a genuine Alpha internal Brand DNA through `POST …/workspaces/{id}/brand-dna` and `…/confirm`. That is the prerequisite for briefs and imports.

## Rollback

- **Primary rollback:** unset `ACADEMY_INTERNAL_ASSESSMENT_WORKSPACE_ID`. Every internal route closes immediately.
- **`rollback.sql`:** deletes the three provisioned rows **only** while nothing else references them. It refuses once any Brand DNA, brief or other audit record exists, because evidence is never deleted; any other referencing row fails the foreign keys and aborts the transaction.
