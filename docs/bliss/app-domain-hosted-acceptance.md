# app.alphacreativecontent.com hosted acceptance (Task 13, #571)

This acceptance runs after production is restored and **after** the owner has done three things: #861 is merged and deployed, `https://app.alphacreativecontent.com/signin-oidc` and `/signout-callback-oidc` are added to the Supabase OAuth client, and `Runtime__LoopbackIngress__AdditionalPublicHosts__0=app.alphacreativecontent.com` is set. Read-only unless a step says otherwise. Do not use real customer credentials, and never paste cookies, tokens or passwords into issues, logs or chat.

## Part 1: anonymous sweep (automated)

Two phases, chosen at dispatch (`--phase`):
- **`pre-alias`** (now: after the 2026-12-10 incident recovery, deployment `bd2356ca`, `main` `4d74b78`): the full suite below runs against the **Railway host**. The app domain must be contained: `/health/live` 200, and `/`, the login shell, session, login, an advertiser API and `/operations` each return an empty 400 with no redirect and no cookie. A pass here is recovery evidence, **not** app-domain launch acceptance.
- **`post-alias`** (only after the owner adds the Supabase callbacks and sets `Runtime__LoopbackIngress__AdditionalPublicHosts__0`): the full suite runs against the app domain, and the Railway-host section still proves pages, feeds and MCP there. Expect the startup marker `LOOPBACK_INGRESS_PLATFORM_DOMAIN APPROVED`.

`/favicon.ico` may be served, absent (401/404), or redirected to sign-in (302, observed on `bd2356ca`); it must never leak content or redirect to a foreign host.

Run `App domain hosted acceptance` from `main` with workflow_dispatch, or locally: `node scripts/app-domain-hosted-acceptance.mjs --out report.json`. The run passes only when `fail=0`. Each `WARN` names a route that is closed by a feature flag, or a staff shell that is served; review each one.

| Area | Checks |
|---|---|
| Public pages and assets | 13 shells return 200 `text/html` with `Cache-Control: no-store` and CSP `frame-ancestors 'none'`, and none redirects to Railway. 7 static assets return the correct content type. `/favicon.ico` has no source file (401/404 is fine). `/preview-status` reports restricted and non-operational. HEAD works. |
| Public catalog CORS | `/api/public/advertising-real-estate/catalog` is the one deliberate CORS exception: a wildcard `*` with no `Access-Control-Allow-Credentials`. |
| Health | GET/HEAD `/health/live` return 200; POST is refused. |
| Anonymous session and config | `/api/auth/session` reports not authenticated, no access and no CSRF token. `/api/auth/supabase-config` exposes only the `sb_publishable_` key and no secret-looking fields. |
| OIDC challenge | `/api/auth/login` returns a 302 to the IdP over https. `redirect_uri` is exactly `https://app.alphacreativecontent.com/signin-oidc`. The code flow uses PKCE S256, `state` and `nonce`. Correlation and nonce cookies are Secure, HttpOnly and host-only. The same holds when `X-Forwarded-Host`, `Forwarded` and `X-Original-Host` are spoofed. An off-site `returnUrl` never produces an off-site redirect. |
| Anonymous APIs | 17 advertiser, creator, staff and workload APIs return 401, 403 or 503 even with spoofed `X-Forwarded-User`, `Authorization` and forwarding headers. Responses contain no private markers and no CORS grant. |
| Unsafe methods | Anonymous `POST /api/auth/logout` and `POST /api/advertisers/register` are refused before any write. Preflight `OPTIONS` from a foreign Origin gets no CORS grant. |
| Internal surfaces | `/operations`, Swagger, `/production.html`, `/brand-intake.html`, `/ai-workspace.html`, wedding-planner, campaigns, `/health/ready`, `/health/posture` all return 401, 403, 404 or 503. Staff shells, including the internal Academy console, return 503, or a data-free 200 when their flags are on (observed 200 and data-free on `68bf16d6`). |
| Canonical Railway host | `/`, both login shells and health return 200 there; an empty 400 is the host-gate regression behind the 2026-12-10 outage. The Factory feed endpoints `/api/internal/operations/inspection` and `/api/internal/commercial-orders/readback` are reachable and refused by auth (401/403), never 400 or 5xx. Gemini MCP metadata, if enabled, names only the Railway origin, and `GET /mcp` is refused. OIDC login there keeps `redirect_uri` on the Railway host. Cookies are host-only. |
| Apex | `alphacreativecontent.com` still serves and does not redirect to Railway. |

## Part 2: signed-in acceptance (manual, owner-authorized test accounts only)

Use only test identities the owner provides privately: one advertiser, one creator if creator registration is released, and one staff identity. Use a fresh browser profile. Record only PASS/FAIL, the HTTP status and the time, never cookie values or tokens.

| # | Step | Expected |
|---|---|---|
| A1 | Open `https://app.alphacreativecontent.com/advertiser-login.html` and choose sign in | Redirect to Supabase, then back to `https://app.alphacreativecontent.com/signin-oidc` (never the Railway host), then land on `/advertiser-dashboard.html`. |
| A2 | DevTools → Application → Cookies for `app.alphacreativecontent.com` | `__Host-Bliss-Session`: Secure, HttpOnly, SameSite=Lax, Path=/, no Domain. `__Host-Bliss-Csrf` (after the session call): Secure, HttpOnly, SameSite=Strict, Path=/. No cookie is scoped to `.alphacreativecontent.com`. |
| A3 | `GET /api/auth/session` | `isAuthenticated=true` with the advertiser role only. A CSRF token is present. `canReview=false`. |
| A4 | `GET /api/advertisers/me` | 200 with only this test account's own record. |
| A5 | `GET /api/internal/creative-readiness`, `/api/creators/registration`, `/api/advertisers/operator-review` | 403 (or 503 if the flag is off). Never 200. |
| A6 | DevTools console: `fetch('/api/auth/logout',{method:'POST'})` without the `X-CSRF-TOKEN` header | 400 "CSRF validation failed". The session remains active. |
| A7 | Same request sent from another origin (for example an `about:blank` tab with a cross-origin fetch) | Blocked by SameSite and no CORS grant. The session remains active. |
| A8 | Use the UI logout control (sends POST with the CSRF header) | Supabase end-session, then `https://app.alphacreativecontent.com/signout-callback-oidc`, then `/`. Both cookies are cleared, and `/api/auth/session` shows anonymous. |
| A9 | Back button / reload `/advertiser-dashboard.html` | Shell only. The data APIs return 401, and no cached data is shown (`no-store`). |
| A10 | Sign in on the Railway host as well, then visit the app host | The sessions are separate (host-only cookies). No session crosses hosts. |
| C1–C5 | Repeat A1, A3, A5, A6 and A8 with the creator test account via `/creator-login.html` | The creator role only. Advertiser and staff APIs are denied. |
| S1 | Staff account: `/staff-creative-preparation.html` and `/api/internal/creative-readiness` | 200 only for the issuer-bound staff identity. An advertiser or creator session gets 403. |
| S2 | Staff account: `/operations`, Swagger, `/production.html` | Still 503. Staff does not open owner or internal surfaces. |

## Rollback

Unset `Runtime__LoopbackIngress__AdditionalPublicHosts__0`, or redeploy the previous Railway deployment. The app domain then returns the empty 400 again. The Railway host and its Supabase callbacks keep working. There is no data or schema change. Removing the app-domain redirect URLs from Supabase is optional; do it only after the variable is unset.
