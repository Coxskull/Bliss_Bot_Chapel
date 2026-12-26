# Staging-only functionality versus production: inventory and release plan (P0)

Answers relay #575 comment 8081514308. Bliss production must not depend on the staging runtime. Staging stays the test
environment. Production gets distinct data and credentials. Staging admin routes are not exposed, and authentication,
STOP and the financial controls stay as they are. Sources: the Bliss `main` code at `e6bc686c` and the shipyard
`railway-factory-staging/` code at PR #670 head `13790f0e`. No host, database or variable value was read.

## 1. Production code that called the staging runtime (fixed in this PR)

All eight server-side Factory clients in `Bliss.Api` hard-coded `https://alpha-hf-factory-engine-staging.up.railway.app/`:

| Client | Factory route | Production feature |
|---|---|---|
| `StaffFactoryArtworkController` | `/owner/ad-jobs/*` (read channel) | Private Factory artwork library, quality, previews, geometry parity |
| `StaffFactoryAcademyImportController` (through `ReadChannel`) | `/owner/ad-jobs/*` | Factory-to-Academy candidate import |
| `CreatorFactorySubmission` | `/internal/bliss/held-creative-jobs[/readback, /render-status]` | Creator operator review: held creative jobs |
| `CreatorFactoryArtworkTransfer` | `/internal/bliss/held-creative-artwork` | Held artwork transfer |
| `CreatorFactoryVideoTransfer` | `/internal/bliss/held-creative-jobs/private-video` | Private video transfer |
| `StarterFactoryVideoTransfer` | `/internal/bliss/starter-video/*` | Starter video render |
| `FactoryRepositoryWriter` (+ `GeminiRelayPreflight`) | `/owner/engineering-execution/*` | Engineering relay |
| `GeminiFactoryInspectionReads` | `/owner/engineering-inspection/*` | Engineering inspection reads |

These clients now resolve their origin from one place, `FactoryOrigin`:
- The origin comes from `Factory__BaseAddress`, an https origin with no path, port, query or credentials.
- **Unset means no behaviour change:** the clients keep the current host until the owner switches.
- A malformed value fails closed and never falls back to staging.
- Routes, tokens, signatures and size limits are unchanged.
- A test asserts that no other `Bliss.Api` file mentions the staging host.

## 2. Functionality that exists only on staging

| Capability | Code | Production status | What production needs |
|---|---|---|---|
| Henry Ford Industrial Sailor Factory engine and owner channel (`/owner/*`, `/internal/bliss/*`) | `railway-factory-staging/server.mjs` | Production Bliss uses the staging instance | A production Factory service (decision B1) |
| Industrial Factory admin console (`/console`, `/internal/admin/*`) | `admin-console/`, `admin-access.mjs` | Staging only; single pinned MFA subject | Served by the production Factory under its own operator IdP; staff visibility in Bliss through the read-only view in #983 |
| Fishing Fleet (discovery, assignments, Sailor registry, receipts) | `acquisition-pipeline.mjs`, `assignment-worker.mjs`, migrations | Staging only, STOP | A production Factory database plus a STOP-safe release; no recurring dispatch without owner admission |
| Factory PostgreSQL schema (`alpha_factory`, 1-row STOP, registry, runs, receipts) | `migrations/*.sql` | Unapplied in production | An isolated production PostgreSQL. Never the Bliss database, and never copied from staging |

## 3. Release prerequisites (owner decisions, with exact configuration)

- **B1. Production Factory service.** A new Railway service, `alpha-hf-factory-engine`, in the Factory's own project. It
  deploys the same `railway-factory-staging/` source at a pinned commit (#670 or #674 once reconciled).
  - This is not a duplicate: production cannot depend on the staging runtime, and no production Factory exists today.
  - It needs a production domain, such as `factory.alphacreativecontent.com` or its `*.up.railway.app` host.
- **B2. Isolated production database.** A new PostgreSQL for the Factory only. Apply the Factory migrations under the
  README's migration acceptance steps, with backup and restore verified first. STOP row present and set to STOP. No staging rows copied.
- **B3. Distinct production credentials.** Issue these freshly on the production Factory; never copy them from staging:
  - the owner channel tokens and scopes (`FACTORY_CHANNEL_TOKEN_BLISS` with `FACTORY_CHANNEL_SCOPE_BLISS=read`, and the owner channel);
  - the `/internal/bliss/*` HMAC secrets;
  - the engineering relay token;
  - the operator IdP settings (issuer, audience, allowed subject, pinned JWK).

  The matching Bliss production variables are replaced to match (owner-set; Claude never reads or writes them).
- **B4. Switch Bliss.** Set `Factory__BaseAddress=https://<production factory origin>` on `bliss-bot`, then redeploy.
- **B5. Paid providers, outreach and payment** stay disabled in the production Factory: STOP stays on, and no provider keys are set unless separately authorized.

## 4. Deployable commits

- **Bliss:** this PR's head once CI is green. With `Factory__BaseAddress` unset, it is behaviour-neutral, so it can deploy before B1 to B4.
- **Factory:** the reconciled #670/#674 head, after #670 is retargeted onto #674 (an existing shipyard dependency). The
  Factory service code is the same for staging and production; only the configuration and database differ.

## 5. Rollback

- Bliss: unset `Factory__BaseAddress` (back to the current origin) or redeploy the previous image. No database migration is involved.
- Production Factory: set STOP, or scale the service to zero. Bliss clients then fail closed (503) on Factory features; nothing else in Bliss depends on them.

## 6. Live verification (owner or relay, signed in; Claude makes no hosted calls)

1. Production Factory `GET /health` returns 200 and shows registration and dispatch DISABLED. `GET /ready` behaves as documented.
2. Bliss staff session: the Factory preparation page lists the production library, which may be empty and must not show staging assets. The
   geometry parity check returns a stated result.
3. The creator operator review readback (`held-creative-jobs/readback`) answers from the production Factory.
4. Confirm the staging Factory receives no request from production Bliss, using the staging service's own request
   metrics, read by the owner.
5. Run the departments checklist (`docs/bliss/departments-authenticated-acceptance.md`).
