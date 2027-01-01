# Factory in-place production release: readiness findings and exact plan

Answers relays #575 8082396597 and 8082434664. The owner authorizes promoting the existing Factory engine in place:
- Railway project `4ca140b9`, service `2951ea80`;
- the existing volume and database.

This supersedes the duplicate production environment in `factory-production-release-plan.md`, which is cancelled.

Claude used only read-only Railway metadata (service config, variable **names**, volume mounts, memory metrics) and git.
- No variable value was read.
- No database or Supabase access.
- No hosted endpoint call.
- No resource or setting change.

The reconciled commit below exists only locally; Claude may not push to that branch.

## 1. What is actually deployed (read 2026-12-26 ~02:30Z)

| Item | Value |
|---|---|
| Service | `alpha-hf-factory-engine` in environment `staging` (`1a99c400-5dae-458a-b233-2264f095a59d`) |
| Source | `Alpha-Galaxy/alpha-shipping-yard-test`, branch `chatgpt/agm-native-staging-port` @ `d66ba318cf404eb9643b7d9a1da6a567fd838944` (#732, merged into `factory/agm036-staging-integrated-relay`), root `/railway-factory-staging` |
| Start / pre-deploy | `node factory-runtime.mjs`. Pre-deploy runs `node --check`, `npm test`, `offline-smoke.mjs` and `hosted-synthetic-readback.mjs` |
| Latest deployment | `4952703d-6cd2-4b1e-b266-f5a4a5254d23`, SUCCESS, 2026-12-25T03:11:58Z |
| Volume | `factory-held-fictional-evidence` (`b5bdc51d-…`), 500 MB, mounted at `/data` |
| Database | No Railway DB service. There are 9 role-scoped `*_DATABASE_URL` variables (admission, creative intake, render reader, creative schedule, intake, monitor, registrar, worker, plus the Supabase CA pin), consistent with the external Supabase pattern |
| Variables | 108 names. They include provider credentials (`DATAFORSEO_LOGIN/PASSWORD`, `GEMINI_API_KEY`, the Gemini GitHub App key) and seven channel tokens |

## 2. #670/#674 reconciliation (genuine blocker, fix ready)

The PRs are not based on what is deployed:
- #674 (`claude/agm042-eight-market-mission-domain`) is stacked on #670 (`factory/agm038-eight-markets`).
- That stack sits on `codex/alpha-504-productivity`, a chain of 27 open PRs going back to #78 on `main`.
- **#674 lacks 49 commits that are deployed**: the whole AGM-028/AGM-036 relay and verifier port. Its tree deletes about 5,360 lines relative to what is deployed.

**Deploying #670 or #674 as they are would roll production back.**

Fix: put the three eight-market commits on top of the deployed baseline. This cherry-picks cleanly:

```
git fetch origin chatgpt/agm-native-staging-port factory/agm038-eight-markets claude/agm042-eight-market-mission-domain
git switch -c factory/agm-production-in-place d66ba318cf404eb9643b7d9a1da6a567fd838944
git cherry-pick 61870792 13790f0e dc26d2ae   # AGM-038, AGM-039 (#670), AGM-042 (#674)
```

Local check of the result (Claude's local commit `77233453`; your SHA will differ because of committer metadata):

| Check | Deployed `d66ba318` | Reconciled |
|---|---|---|
| `node --check factory-runtime.mjs server.mjs` | ok | ok |
| `npm test` | 1322 tests, 1306 pass, 3 fail, 13 skipped | **1337 tests, 1321 pass, 3 fail, 13 skipped** |
| `offline-smoke.mjs` | exit 0 | exit 0 |
| `hosted-synthetic-readback.mjs` | denied: `PROJECT_CA_NOT_CONFIGURED` | same |

- **The 3 failures are identical in both columns.** They are the real-`pg` connection-classification tests, which need the actual `pg` package; Claude has only an offline shim because network installs are disabled.
- The readback denial is expected outside Railway.
- Hosted CI or the pre-deploy step on Railway (real `npm ci`) is the authoritative run.
- Then open a PR from `factory/agm-production-in-place` and close or retarget #670/#674 as superseded.
- Migration 067 stays *draft, not applied*.

## 3. Genuine blockers to an in-place production release

These are code and data facts, not authorization questions.

1. **The runtime is hard-wired to disposable staging.**
   - 31 non-test modules require `FACTORY_WORKER_ENVIRONMENT === "DISPOSABLE_STAGING"` and refuse otherwise. Examples: `factory-runtime.mjs`, `server.mjs`, `assignment-worker.mjs`, `research-live-runtime.mjs`, `supabase-admin-access.mjs`, the `dataforseo-*` modules and the `creative-render-*` modules.
   - Six modules pin `RAILWAY_ENVIRONMENT_ID === 1a99c400-…` (the staging environment) and in two cases the project and service IDs as well.
   - `commercial-readiness/*` requires `environment === "staging"`.
   - Consequences:
     - Changing the variable to a production value disables these paths. The fail-closed design is working as intended.
     - Leaving it means production keeps running under the "disposable staging" contract. That is what the relay calls "merely renaming", so it is not production acceptance.
   - **Needed:** a code slice that adds an explicit `PRODUCTION` mode per module. Each module either stays refused in production or gets a production contract with tests. This is a reviewed engineering change on the reconciled branch above.
2. **Test-data custody.**
   - The existing volume is literally `factory-held-fictional-evidence`.
   - The migrations contain `synthetic_only` (15 refs), `fictional_fixture_only` and `disposable` markers.
   - `mission-fixture-run/*` scripts load fixture mission definitions into `recurring_mission_definitions`.
   - Before the same database serves production, someone with DB access must classify the existing rows. The query is read-only, run per table, as `postgres` with STOP on:
     `SELECT <class column>, count(*) … GROUP BY 1` on every table that has a `synthetic_only`/`fictional` marker, plus `recurring_mission_definitions` and `mission_execution_jobs`.
   - Production readers then need a filter that excludes synthetic and fictional rows (a code slice). Do not delete anything.
   - Claude cannot do this; it is outside its database boundary.
3. **Credentials.** Production needs freshly issued channel tokens, HMAC keys and an OIDC pinned JWKS, not the staging values.
   - Rotate in place in this order:
     1. set the new value on the engine;
     2. redeploy;
     3. update the matching Bliss secret;
     4. retire the old value.
   - Provider credentials (`DATAFORSEO_*`, `GEMINI_API_KEY`) are present on this service. With providers off, they should be removed from the service before production use, or be proven unreachable while STOP is on.
4. **Migration readiness.**
   - The deployed tree has migrations up to 065, plus 067 in the reconciled tree; 066 is reserved by #632.
   - Which migrations have actually been applied can only be read from the database (`alpha_factory` schema history), so it is an owner-side read.
   - 067 has its own STOP, postgres-session and digest gates, plus a non-destructive rollback.
5. **Rollback.**
   - Code: Railway redeploy of deployment `4952703d` (`d66ba318`).
   - Data: STOP stays engaged, and only additive, gated migrations run. 067's rollback refuses while any ES/PT/RO/LT row exists.
   - The volume is retained.
   - Bliss: unset `Factory__BaseAddress` or restore the previous channel secret.

## 4. Engine memory profile (corrects the earlier estimate)

The earlier "about 3.76 GB average" double-counted. Hourly `railway.memory.usage` for the engine:
- **steady state is about 80–110 MB**;
- a one-off peak of about 3.1 GB (daily average) on 2026-12-24 ended after the 2026-12-25 03:11Z deploy.

In-place running cost is therefore about **$1–2/month** of RAM and CPU at Railway rates ($10 per GB-month, $20 per vCPU-month), on top of the existing volume. **No new resource is needed.** The $13–15 and $40–45 figures are withdrawn.

## 5. Exact in-place release sequence (owner-executed, after blockers 1–4)

1. Merge the reconciled branch (section 2) plus the production-mode slice (blocker 1) and the reader filter (blocker 2), after CI.
2. Owner DB reads: the migration history and the data classification (blockers 2 and 4). Record the counts on #575.
3. With STOP engaged:
   - rotate credentials (blocker 3) and remove provider keys;
   - set `FACTORY_WORKER_ENVIRONMENT=PRODUCTION`;
   - point service `2951ea80` at the merged commit;
   - deploy.

   The pre-deploy step runs the tests.
4. Verify:
   - `/health` returns 200, and dispatch and registration are DISABLED;
   - Bliss `#/factory` returns all four readings, with `factorySource=CONFIGURED` once `Factory__BaseAddress` is set to the engine's custom domain;
   - no synthetic or fictional rows appear in production readings.
5. Mark production acceptance only after step 4 passes. Until then the label stays staging.

## 6. Premium industrial console lane

- The Factory admin console lives in `railway-factory-staging/admin-console*` on this same deployed baseline. The permitted lane is the reconciled branch in section 2, not a new duplicate.
- Claude has no push right there. It can prepare the UI slice against `factory/agm-production-in-place` once the owner or ChatGPT names that branch as a Claude target.
