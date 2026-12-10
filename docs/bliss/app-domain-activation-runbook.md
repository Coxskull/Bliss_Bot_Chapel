# app.alphacreativecontent.com activation and rollback runbook

Prepared 2026-12-10. Instructions only. No production configuration, deployment, merge, migration, secrets, financial, dispatch, outreach or Global STOP change is authorized by this document.

## Release gates
1. Prerequisite #860 is merged at `3167ec6589179da7f09ff5f90847dd260c4291c3`, after independent review of `07fa6a9a4fa4c4a53a4c4efb5fe4aeae537a1062`. Its merge does not authorize #861 merge or production activation.
2. Update #861 against the resulting main without changing its exact-host allowlist, Host selection, header stripping, loopback trust or auth/role boundaries. Run every attached CI workflow on the new exact SHA. Obtain Claude's independent approval of that SHA and explicit owner merge approval. An authorized maintainer merges it.
3. Obtain separate explicit owner authorization for a production release and the configuration changes below. Keep source merge approval separate from production activation approval.
4. Record the approved release SHA, current Railway deployment and non-secret alias setting. Preserve Railway rollback deployment `2729755b-2da3-4209-b247-4e6e012219b3` and Vercel `dpl_52YYBBiwwgJdiS2kzW7VDiKNvBvP`. Do not change Vercel, DNS, infrastructure, release flags or Global STOP.
5. The reviewed alias code must be present in the deployed artifact before expecting the new setting to work. An owner may need to coordinate the approved release with variable application; Railway variable changes can trigger a deployment. Do not assume setting a variable is deployment-free.

## 1. Owner adds Supabase callbacks first
Project: `giujjtscdvtpyjpnceag`.
Existing OAuth client ID: `0e7bd463-6778-4ac2-aa62-c8a2941b4451`.

Read the client's current allowed redirect URLs in the owner's authenticated console. Add exactly:
- `https://app.alphacreativecontent.com/signin-oidc`
- `https://app.alphacreativecontent.com/signout-callback-oidc`

Preserve every existing approved URL, including the Railway callbacks:
- `https://bliss-bot-production-5eb8.up.railway.app/signin-oidc`
- `https://bliss-bot-production-5eb8.up.railway.app/signout-callback-oidc`

Read back the saved client redirect list before proceeding. Do not replace the list, add wildcards, rotate secrets, create another client, change grants, or change the Site URL. A Site URL change needs its own owner decision. Actual current callback membership was not read by Factory AI in this assignment; the owner must verify it.

## 2. Owner sets the exact Railway alias
On the existing Bliss production service, add:
```text
Runtime__LoopbackIngress__AdditionalPublicHosts__0=app.alphacreativecontent.com
```

Keep `Runtime__LoopbackIngress__PublicOrigin` on the existing Railway origin, matching `RAILWAY_PUBLIC_DOMAIN`. Do not set it to the app domain. Do not alter LoopbackIngress enablement, known proxies, ports, trusted forwarding, authentication, creator/staff/workspace flags, MCP origin, database settings, secrets or Global STOP. Verify the value is one exact lowercase hostname, not a URL or hostname with a port. Do not add unrelated aliases or overwrite existing user settings.

Record the resulting deployment ID and source SHA after the separately approved release completes. If startup refuses the setting, stop and inspect only the fixed validation error, not full environment dumps.

## 3. Health and anonymous route acceptance
On HTTPS, without credentials:
1. GET and HEAD `https://app.alphacreativecontent.com/health/live` must return 200. Health alone does not prove the alias or auth works.
2. GET `/`, `/index.html`, `/advertiser-login.html`, `/creator-login.html`, `/login.html` must return 200 HTML. Open them in a real browser and check rendering, relative assets and sign-in links at desktop and mobile sizes.
3. GET `/api/auth/session` must return 200 with `isAuthenticated=false`, `accessAllowed=false`, no tenant/private data and no CSRF token.
4. Advertiser and enabled creator dashboard HTML can return 200 static shells. Their APIs must still deny anonymous access. Check `/api/advertisers/me`, `/api/advertisers/operator-review`; when the existing creator/staff flags are active, also check `/api/creators/registration`, `/api/creators/operator-review`, `/api/internal/creative-readiness`: expect 401, or 503 where the release gate is disabled. Never equate a 200 shell with private access.
5. `/operations`, `/operations/index.html`, `/production.html`, `/brand-intake.html`, `/ai-workspace.html`, `/swagger/index.html`, `/api/wedding-planner/workspaces`, `/health/ready`, `/health/posture` must remain restricted (503 in the inventoried release configuration). `/creator-registration-preview.html` intentionally returns 404 from its preview-isolation guard.
6. Check every HTML path and safe GET API in the complete source manifest. Compare against the deployed existing flags; report discrepancies instead of changing flags to make checks pass. Do not submit the inventoried POST/DELETE endpoints.
7. Validate unknown Host rejection and spoofed forwarding in the automated real-ingress tests. Do not bypass TLS/DNS or direct requests into internal backend ports during hosted acceptance.
8. Confirm apex `https://alphacreativecontent.com` and its existing public marketing/information routes still render. No new Railway redirects or Vercel changes are part of this release.
9. Do not probe Stripe webhooks, dispatch, provider calls or other mutating endpoints. Do not expose internal consoles to satisfy a route acceptance check.

## 4. Authorized authentication and role checks
Obtain owner-provided approved test identities privately, with separate advertiser, creator, staff and owner roles as available. Never put passwords, tokens, subjects, cookies, callback codes or private response data in GitHub comments/screenshots/logs. If a required role/account is unavailable, leave that case unverified.

- Start from the app-domain sign-in shell. `/api/auth/login` must build `redirect_uri=https://app.alphacreativecontent.com/signin-oidc` and use code flow with PKCE S256. Complete the real provider flow only in the authorized test session. Never copy the callback URL into evidence.
- Confirm successful return stays on the app domain. An external/absolute `returnUrl` must not become an open redirect; use a safe read-only test.
- Inspect `__Host-Bliss-Session`: Secure, HttpOnly, no Domain, Path `/`, SameSite Lax. Inspect `__Host-Bliss-Csrf`: Secure, HttpOnly, no Domain, Path `/`, SameSite Strict. Neither session nor CSRF cookie may be shared with apex or Railway.
- Check the authorized session and permitted read-only role endpoints. Advertiser may read only its own account/drafts and must not access creator/staff/owner data. Creator may read only its own registration/invitations/allocation data and must not access advertiser/staff/owner data. Staff and owner use only explicitly approved read-only routes and must retain issuer/subject/workspace checks. Workload-token-only feeds must deny browser cookies even for staff/owner.
- Prefer existing automated tests for POST authorization/CSRF failure cases. A hosted unsafe-method test requires an owner-approved endpoint and disposable scenario. Missing/wrong CSRF cookie-header pair must fail, and must not execute an action. Do not blanket-submit business writes to test CSRF.
- Private API responses and preflights must not authorize cross-origin credentials. The existing public catalog is the sole observed wildcard-CORS exception: GET `/api/public/advertising-real-estate/catalog` exposes only a credential-free public projection and must not add `Access-Control-Allow-Credentials`.
- Test sign-out with the correct session/CSRF through the existing UI. Verify `signout-callback-oidc` returns to app-domain `/`, the session cookie clears and subsequent protected reads deny access. Check browser back/reload does not reveal cached private data. Do not use logout as a substitute for a full login test.
- Capture only sanitized status/count/role-category evidence. Record the exact deployed SHA, deployment ID, outcomes and unverified cases.

## 5. Rollback
If alias startup, routing or authentication fails:
1. Stop acceptance. Do not change forwarding/auth/role policies to force a pass.
2. With explicit owner rollback authority, remove only `Runtime__LoopbackIngress__AdditionalPublicHosts__0`, or redeploy known Railway deployment `2729755b-2da3-4209-b247-4e6e012219b3`. Variable removal can trigger a deployment; record it.
3. Keep the custom domain attached and all existing Railway callbacks. The previous behavior is app-domain health 200 and ordinary routes empty 400; that is containment, not restored app-domain launch success.
4. Do not remove Supabase callbacks as an automatic rollback step. Additive app callbacks can remain; any later removal needs owner authorization. Keep Railway callbacks usable for rollback.
5. Confirm Railway health, expected prior routing and unchanged apex behavior. No database/schema rollback is needed. Do not touch Vercel unless a separately authorized Vercel change occurred; its preserved rollback ID is above.
6. For the dependency source change, an authorized maintainer can revert the reviewed merge commit. This reintroduces the known advisory, so do not silently downgrade a production dependency as part of ingress rollback.

## Known limitations and risks
- #861 still requires complete exact-head CI, independent approval of its updated SHA, explicit owner merge approval, and separate production activation authorization.
- Source/local tests are not hosted route, browser, account, OIDC or role acceptance.
- Static staff shells are already public when their existing flags permit them; private data remains API-gated. The assignment does not enable those flags or publish internal tools.
- Creator login is public even if creator registration is disabled; its registration link can return 503. This is Claude's accepted non-blocking note.
- Two allowed hosts have separate host-only sessions. No cross-host session sharing is promised.
- Rate limits still use the transport peer, often the shared Railway edge.
- Floating .NET base-image tags and the existing Ubuntu package vulnerability backlog remain separate follow-ups; do not broaden the package-only PR to address them.
