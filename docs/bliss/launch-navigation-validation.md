# Launch navigation validation

Branch: `factory/agm571-functional-launch-navigation`, based on main `88352f2`. Changes require independent review and owner-controlled release. No deployment or production configuration change was performed.

## Local results

- Final incremental release build of changed API/test dependencies: **succeeded, 0 errors, 9 warnings**. Earlier dependency build had 25 warnings and full solution build had 27. Warnings include existing package-pruning, obsolete API, analyzer and member-hiding diagnostics outside this change.
- Focused compiled .NET tests: **183 passed, 0 failed, 0 skipped**, including advertiser-only and advertiser-plus-creator fixtures (`PublicAdvertiserRegistrationGateTests`, `RestrictedPreviewGateContractTests`, `AppDomainRouteTests`, `LaunchRouteInventoryTests`).
- Node release navigation/status and existing login/setup tests: **44 passed, 0 failed**. Existing `ask-alpha-task8.test.mjs` passed with the actual launch-navigation helper installed for catalog retrieval.
- Generated Vercel portal build ran its existing safety/UI validators successfully with `ALPHA_ADVERTISER_REGISTRATION_PUBLIC_ENABLED=true` and `false`. Generated public-portal tests: **12 passed** in each setting, including every generated advertiser registration entry. Creator release remains independent.
- MVC inventory export: **384 actions, 384 method/route rows**. HTML inventory: **57 documents, 54 existing and three access/readback pages**.
- `git diff --check`: passed.

## Browser observations

Real Chrome, agent-owned isolated session; no credentials or business forms submitted, no paid AI/payment call or outreach.

- Local app homepage: no obsolete preview banner, **0 disabled links**, no horizontal overflow. Advertiser/creator login and registration links retain their real app-local destinations.
- Mobile app at 390×844: menu opens, account links remain usable, no horizontal overflow.
- Generated corporate homepage: account/workspace links resolve to `https://app.alphacreativecontent.com`; public inquiries remain corporate. Clicking advertiser login reached the **official app login page**.
- Generated false-flag advertiser login: **Check advertiser registration availability** points to the official application login instead of a disabled placeholder.
- Local workspace access page: real `/preview-status` and `/api/auth/session` reads reported both registration lanes open and an anonymous session. Refresh returned the same truthful result and explicitly did not grant workspace/payment access.
- Final advertiser-only app: creator registration link visibly says **creator release required**, clicking it reaches the concrete requirements, and the direct creator registration route stays 503. Shared brand CSS returns 200 from the rebuilt server. The local catalog has no configured data source and returns honest 503; no business records were fabricated. No browser errors on the access page.
- Real corporate browser catalog lookup (no stubbing): the generated page requested `https://app.alphacreativecontent.com/api/public/advertising-real-estate/catalog` and displayed the four real products ARE-P01, ARE-P02, ARE-S01 and ARE-E01, verified geometry and **not yet open for sale**. It retained individually quoted/no public price and no booking/reservation disclaimers. No AI provider call or business write was made.
- Existing saved browser evidence includes both desktop/mobile app and corporate views, account dashboards in anonymous state, access pages and the corporate-inquiry notice. Evidence is local under `/home/factory-user/agm571-evidence/`, not committed.

## Live baseline and unresolved acceptance

Before release, the official app still shows **INTERFACE PREVIEW** and **16 disabled links**. The official corporate homepage has no preview banner or disabled links. This confirms the branch fix is **not deployed**.

Clicking **Sign in securely** from the official app advertiser login continued to the existing `https://bliss-bot-production-5eb8.up.railway.app/oauth-consent.html` page. No authorization query values, cookies or credentials were collected. This is an observed custom-consent continuation, **not** proof of completed official-host login/logout; independent acceptance must verify the full IdP/callback/session journey. Authentication code and IdP configuration were not changed.

Approved-account browser→API→DB writes, reload persistence, tenant boundaries and staff readiness require owner test identities. Real payment proof requires owner-approved paid terms and a supervised live/refund path or separate nonproduction Payment Link. None is claimed as passed.

The broader dynamic marketplace is **not complete**. Existing backend paths and concrete release/data/identity dependencies are recorded in [the service matrix](launch-route-service-matrix.md). The new Source Media, Acquisition and Workspace pages do not implement those private workflows.

The full test suite was not rerun for this navigation-only change. Known local loopback transport flakiness remains unchanged; no test or security gate was weakened.

## CI follow-up

The initial published head passed the main restore/build/test, both container builds, PostgreSQL HTTP/privacy and migration checks. Three jobs failed on old navigation assertions:

- COM public forms expected relative corporate login URLs; now it requires the configured HTTPS application origin for login/dashboard/registration and still refuses copied private clients, passwords, secrets and unapproved policies.
- Hosted browser consent expected app-host inquiry links; now it requires the exact corporate inquiry destination on the app and the existing relative corporate-page link. Consent, price/disclosure, no-checkout and no-secret checks remain.
- Fictional Brand Intake looked for a removed public workspace shortcut. The local-only Brand Intake, Academy and AI fixture journeys now click and assert the public requirements destination, then open the private workflow directly in their separately enabled Development fixtures. Original persistence, stale-tab, review, consent and provider assertions remain.

Local public portal safety, in-flight retry and hosted consent validators pass. Browser script syntax checks pass. The PostgreSQL/Playwright fixture journeys require exact-head CI and are not claimed as locally run: this checkout has no Playwright dependency or supplied local database credentials. No production source, auth or gate changes are part of this follow-up.
