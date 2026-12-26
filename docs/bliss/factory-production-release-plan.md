# Factory production release plan (P0): existing Railway, isolated production environment

Answers relays #575 comments 8081975131 and 8082021165. The owner chose a production Factory of record and directed reuse
of the existing Railway workspace and Factory project. This document is a plan: Claude creates no resource, sets no
variable, applies no migration and deploys nothing. Read-only Railway metadata and metrics were used; no variable value
was read.

## 1. Current inventory (read 2026-12-26 ~02:10Z)

| Railway project | Environments | Services |
|---|---|---|
| `alpha-henry-ford-factory-staging` (`4ca140b9-cda8-4606-b353-490f3e105d63`) | `staging` (`1a99c400-…`) only | `alpha-hf-factory-engine` (`2951ea80-…`), `alpha-hf-staging-health` (`8cf7295d-…`) |
| Bliss (`fb33c1b7-03fb-42c8-89b1-081951a738fd`) | production | `bliss-bot`, Postgres (Bliss data, **not** to be shared) |

The Factory project has **no database service**. The staging engine's data store is external to this project; the
operator IdP in its code is a Supabase issuer. A production Factory therefore needs its own database. That database is
the only new data component.

Measured staging usage over the last 7 days (Railway metrics, average):

| Service | Memory | CPU |
|---|---|---|
| `alpha-hf-factory-engine` | about 3.76 GB | about 0.006 vCPU |
| `alpha-hf-staging-health` | about 5 MB | about 0.0001 vCPU |

## 2. Smallest production footprint

In the **existing** Factory project, add one environment, `production`. This is not a new project, account or provider.
It contains two services:
1. **`alpha-hf-factory-engine`** (production instance of the same service), deployed from the reconciled shipyard
   commit with the same root directory (`/railway-factory-staging`, `node server.mjs`, health check `/health`) and no cron schedule.
2. **PostgreSQL** (Railway template) with a small volume. It is private networking only and has no public TCP proxy.

Not added: the separate health service. The engine's own `/health` is enough for production, so one service is saved.

Isolation:
- environment-scoped variables, so no staging value is inherited;
- the database is reachable only from the production engine;
- staging remains untouched and is not repurposed.

## 3. Incremental cost estimate (requires concrete owner approval before creation)

Railway usage rates: RAM $10 per GB-month, CPU $20 per vCPU-month, volume $0.15 per GB-month, egress $0.05 per GB
(https://docs.railway.com/reference/pricing).

| Item | Basis | Estimate per month |
|---|---|---|
| Engine, mirroring staging | 3.76 GB × $10 plus 0.006 vCPU × $20 | about $38 |
| Engine, capped at 1 GB (if the Factory runs within it; verify first) | 1 GB × $10 plus about $0.15 CPU | about $10 |
| PostgreSQL, idle to light | about 0.2 to 0.4 GB RAM, negligible CPU, 1 GB volume | about $2 to $5 |
| Egress | Bliss to Factory readings, small JSON | under $1 |
| **Total** | | **about $13 to $15 (with the 1 GB cap) or about $40 to $45 (mirroring staging)** |

The 3.76 GB staging average is high for an idle, STOP-gated service. Profile it before production, because it sets most
of the cost. All figures are estimates from public rates and measured staging usage, not a quote.

## 4. Exact steps (owner-executed, in order)

1. **Reconcile the code.** Retarget shipyard #670 onto #674 (an existing dependency) and merge after CI. The production
   deploy pins that merge commit.
2. **Create the environment.** In the Factory project, create the `production` environment. Choose an empty environment, not
   a duplicate of staging, so variables are not copied.
3. **Create PostgreSQL** in `production`. Then:
   - apply the Factory migrations only under the README's migration acceptance steps: isolated target confirmed, off-database
     backup, scratch restore, schema created, independent readback;
   - seed only the 1-row STOP control, set to STOP. No staging rows are copied.
4. **Freshly issue production credentials** on the production engine (never copied from staging):
   - `DATABASE_URL`, as a reference to the production PostgreSQL;
   - the owner channel tokens and scopes: `FACTORY_CHANNEL_TOKEN_BLISS` with `FACTORY_CHANNEL_SCOPE_BLISS=read`, plus the owner channel;
   - the `/internal/bliss/*` HMAC secrets;
   - the engineering relay token;
   - the operator IdP settings: issuer, audience, allowed subject, pinned JWK.

   No provider keys are set, and STOP stays on.
5. **Deploy the engine** in `production`. Then:
   - confirm `GET /health` returns 200 with registration and dispatch DISABLED;
   - confirm `GET /ready` behaves as documented;
   - keep the public domain limited to the engine; no staging admin route is exposed by anything new.
6. **Point Bliss at production.** On `bliss-bot`:
   - set `Factory__BaseAddress` to the production engine origin (from #985);
   - replace the matching Bliss Factory secrets with the production-issued values;
   - redeploy.
7. **Verify live.** Mission Control `#/factory` (this PR) must show `factorySource=CONFIGURED`. The artwork library shows
   production assets only (it may be empty). The owner confirms that staging request metrics show no production Bliss traffic.

## 5. Rollback

- **Bliss:** unset `Factory__BaseAddress` and restore the previous Bliss Factory secrets. It then reads staging again, or the
  Factory features fail closed (503) if staging is unreachable.
- **Production Factory:** set STOP, or scale the engine to zero. The database volume is retained. No Bliss data is affected.

## 6. Final acceptance: no staging dependency

1. `factorySource=CONFIGURED` on every Factory reading.
2. No Bliss code references the staging host (enforced by the #985 test).
3. No request from production Bliss reaches staging during the acceptance window.
4. The STOP row is STOP; providers, outreach and payment are off.
