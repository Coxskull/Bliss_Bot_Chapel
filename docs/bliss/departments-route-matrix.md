# Departments: canonical URLs and access (P0 milestone 1)

Corporate site: `https://alphacreativecontent.com` (Vercel). Application: `https://app.alphacreativecontent.com` (Railway, bliss-bot).
The corporate index is `https://alphacreativecontent.com/departments.html`.

## Address bar: why departments end on `app.alphacreativecontent.com`

The apex paths below are **temporary (307) redirects**. After the redirect, the browser's address bar shows the
application host. That is deliberate: session cookies are host-only on the application origin, every unsafe request
carries an antiforgery token bound to that origin, and the OIDC callback (`/signin-oidc`) is registered for that host.
Keeping every department on one origin avoids split sessions, CSRF failures and callback mismatches.

Options for a same-origin apex address bar, and why none is in this change:

| Option | Effect | Assessment |
|---|---|---|
| Vercel `rewrites` of apex paths to the app | The apex shows the department, but Vercel proxies every request | A reverse proxy. Cookies move to the apex host, the OIDC callback and antiforgery origin change, the app sees Vercel's IP for rate limits, and two platforms must agree on every route. Not adopted without a reviewed security design. |
| Serve the application on the apex (DNS to Railway) | One origin, no proxy | A domain/DNS change, which is an owner decision. The corporate Vercel site would have to move under the app or onto a subdomain. |
| Current: 307 redirects | Short apex links; the app host is shown | No proxy and no DNS change; sessions, CSRF and OIDC stay intact. |

## Route matrix (verified locally: every app destination renders with 0 page errors at 1312×900)

| Apex path | Opens | Interface | Who | Production gate entry |
|---|---|---|---|---|
| `/ask-alpha` | `/#ask-alpha` (apex itself) | Ask Alpha consultation on the corporate home | anyone | Vercel; AI answers only with the existing consent and release switches |
| `/chapel` | app `/` | Alpha Bliss Chapel home (matchmaking entry) | anyone | public allowlist |
| `/operations` | `/operations` | Mission Control console (29 views) | staff | Executive switch: console static files, sign-in redirect, access-denied page |
| `/mission-control` | `/operations#/overview` | Mission Control overview (activity, commands) | staff | plus console reads and writes (#968, #970) |
| `/executive` | `/operations#/executive` | Executive overview | staff | Executive switch |
| `/fleet` | `/operations#/tempo` | Independent fleets, lane tempo, spend ceilings | staff | console reads; record lane with the write switch |
| `/factory` | `/staff-creative-preparation.html` | Staff campaign preparation and Factory artwork | staff | `StaffCreativePreparationRequested` (existing) |
| `/academy` | `/production.html` | Creative Academy production (briefs, candidates, reviews) | staff | #978 pages; #979 writes |
| `/academy-assessment` | `/internal-academy-assessment.html` | Internal Academy assessment | staff or assigned reviewer | internal assessment workspace (existing) |
| `/planner` | `/brand-intake.html` | The Wedding Planner (brand intake) | staff | #978 pages; #979 writes |
| `/handoff` | `/campaign-handoff.html` | Creative handoff | staff | #978 pages; #979 writes |
| `/measurement` | `/campaign-measurement.html` | Campaign evidence | staff | #978 pages; #979 writes |
| `/commercial-desk` | `/commercial-desk.html` | Commercial Desk | staff | #978 pages; APIs via CommercialReview and staff preparation |
| `/financial-review` | `/operations/financial-review/` | Financial review (built SPA) | staff | #978 SPA and reads; #979 notes |
| `/ai-workspace` | `/ai-workspace.html` | AI planning | staff | #977; spend governed by ControlledAi |
| `/advertiser` | `/advertiser-dashboard.html` | Advertiser dashboard | advertiser account | public allowlist; controllers enforce identity |
| `/creator` | `/creator-dashboard.html` | Creator dashboard | creator account | creator registration switch (existing) |
| `/sign-in` | `/login.html` | Sign in | anyone | public |

Anonymous visitors to staff pages get 401 (the console entry pages redirect to sign-in instead). Signed-in non-staff
accounts get 403 (the console shows the access-denied page with subject and reason). With a switch off, the
registration-only 503 is unchanged.

## Honest gaps

- **Factory:** the full Factory console runs only on the Railway **staging** service (`alpha-hf-factory-engine-staging`).
  Production Bliss has the staff preparation and Factory-artwork interface listed above. A production Factory console
  needs its own deployment decision.
- **Fleet:** there is no standalone Fleet application. The Fleet interface is the console's fleets and tempo view.
- **Financial review:** the SPA is built into the container image (`bliss-frontend`), so it is verified by the image build, not in this checkout.
