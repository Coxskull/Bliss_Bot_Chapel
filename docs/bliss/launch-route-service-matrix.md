# Launch navigation and dynamic-service release matrix

Scope: first navigation/login release from main `88352f2`. This is not full-platform completion. No production flags, secrets, identity approvals, payment authority, workers or STOP controls change. The three new pages are access/dependency explanations with real account-status reads, **not** a media library, acquisition tracker or workspace implementation.

## Inventory and reproduction

- [HTML inventory](launch-html-inventory.md): 54 existing HTML pages, three new access/readback pages.
- [Controller inventory](launch-controller-routes.csv): 384 registered MVC actions and method/route rows, with source, constructor services, controller-wide storage/switch references, authorization metadata and exact gate results.
- Export through the compiled `LaunchRouteInventoryTests` with `BLISS_LAUNCH_ROUTE_INVENTORY=/tmp/launch-routes.json`, then run `node scripts/launch-surface-inventory.mjs /tmp/launch-routes.json`.
- Gate results are not permissions. GET/HEAD shells contain no account records. Controllers retain issuer, approved-subject, role, tenant, consent and feature checks; unsafe session requests retain CSRF. MVC inventory excludes static files, middleware callbacks and non-MVC endpoints. Constructor/source references do not prove runtime connection or per-action use.

## Navigation and CTA matrix

Official application origin: `https://app.alphacreativecontent.com`. Corporate origin: `https://alphacreativecontent.com` (www remains its existing redirect). Vercel builds use the existing `BLISS_APPLICATION_ORIGIN` setting; no setting changes are part of this release.

| Entry/CTA | Destination host and path | Access class / actual behavior |
|---|---|---|
| App Home | app `/` | Public page; links and guided-help controls stay usable in onboarding |
| Corporate Home | apex `/` | Corporate entry; no application cookies |
| Advertiser Login | app `/advertiser-login.html` → `/api/auth/login?returnUrl=…` | Public login shell; OIDC session challenge, not a grant of business access |
| Creator Login | app `/creator-login.html` → `/api/auth/login?returnUrl=…` | Public login shell; creator APIs require separate release and verified identity |
| Advertiser Registration | app `/advertiser-registration.html` | Public shell; registration POST requires verified identity, consent and enabled registration |
| Creator Registration | app `/creator-registration.html` | Separate creator release; identity and consent checks |
| Dashboards / order status | app `/advertiser-dashboard.html`, `/creator-dashboard.html` | Shells public in their released lanes; records are tenant-bound and authenticated |
| Services / Contact | current host `/services.html`, `/contact.html` | Public scope/contact copy, not a quote issuance or order |
| Advertising / creator inquiries | apex `/join-advertiser.html`, `/join-creator.html` | Real existing consented Supabase intake; not account creation |
| Privacy request / Support | apex `/privacy-request.html`, `/support.html` | Existing corporate workflow; no transfer of application cookies or entered data |
| Source Media / Acquisition access | app `/source-media.html`, `/acquisition.html` | Real release/session GET readback plus missing workflow dependencies; no media/research writes |
| Workspace requirements | app `/workspace-access.html#…` | Access explanation and actual dashboard/login links; no fabricated workspace |
| Operator review | Assigned app console entry, including `/advertiser-operator-review.html`, `/creator-operator-review.html` | Shells in respective lanes; APIs require verified operator/staff permission; public access page does not promise a console is released |
| Staff preparation | Assigned app `/staff-creative-preparation.html` | Separate staff release; staff APIs remain protected; administrator supplies entry after confirming readiness |
| Internal Academy | Assigned app `/internal-academy-assessment.html` | Closed unless both staff flags and an exact internal workspace are configured; staff/assigned reviewer checks; no public shortcut |
| Legacy production / brand / AI / handoff / measurement | No new public shortcut to closed routes | Requirements link replaces a dead public CTA; real workspace release still required |

Direct app-host public intake is hidden with a corporate-form link because the existing intake gateway permits corporate origins, not app. Only allowlisted service/market suggestions follow the link; no entered personal information follows it.

### Release fixtures

| Fixture | `/preview-status` | Browser behavior | Backend access |
|---|---|---|---|
| True locked preview | restricted true, operational false, no registration true | Honest preview banner; non-home business links and controls disabled | `RestrictedPreviewGate`; account/business routes closed |
| Advertiser-only | advertiser true, creator false | No obsolete blanket banner; advertiser links/forms retained; closed creator destinations point to visible creator-release requirements | Exact advertiser gate; creator registration/dashboard remain separately closed |
| Advertiser + creator | both registration flags true | No obsolete banner; both account journeys usable | Exact advertiser and creator gates; no public records |
| Fully operational | restricted false / operational true | No preview mutation | Existing operational posture and controller checks, **not enabled by this PR** |
| Failed/unmarked status | no verified locked response | Existing page unchanged; status readback reports unavailable on failed reads | Server remains the authority |

The navigation helper never alters form controls or fetches a session. On the app it performs one bounded credential-free `/preview-status` GET to route known closed creator destinations to their concrete release requirements. Corporate pages make no such read. The separate status reader performs only bounded same-origin GET `/preview-status` (no credentials) and `/api/auth/session` (same-origin). On corporate/configured previews it does not read an app session. In a fully operational app, `/preview-status` is absent; the reader still reports the real session but does not invent registration availability. Sign-in does not imply membership, workspace or payment eligibility.

The existing Vercel advertiser registration switch applies to every generated advertiser registration link, including homepage/access pages. With it off they route to official-app availability/login. Creator registration remains independently released, preserving its existing build contract.

## Prioritized workflow → service/data source matrix

These are existing implementations and observed source boundaries, not a claim of hosted end-to-end acceptance. Exact individual methods/routes are in the CSV.

| Priority / feature | Existing entry and backend | Real service/data source | Release dependency / required acceptance |
|---|---|---|---|
| P0 Navigation/login | Login pages, `/api/auth/{supabase-config,login,session,logout}`, OIDC callbacks | Supabase Auth, ASP.NET OIDC/host-only session | Live login/logout needs owner-provided test identity; do not change IdP configuration. No credentials submitted in anonymous browser checks |
| P0 Advertiser registration/dashboard | `/api/advertisers/register`, `registration-status`, `me`, `my-campaign-drafts` GET/POST | Existing registration/profile/draft controllers and `BlissDbContext`; approved advertiser membership | Registration/campaign feature switches, verified subject, consent, operator ACTIVE approval. Owner fixtures needed for persisted writes/reload and second-tenant denial |
| P0 Creator account/dashboard | `/api/creators/register`, `registration`, `inventory/draft`, campaign invitation/compensation responses | Existing creator registration/inventory services and Postgres records | Separate creator release, manual approval/channel verification and enabled inventory features; no payouts activated |
| P1 First $149 order | Advertiser saved draft → staff `starter-offer` → advertiser `my-campaign-drafts/starter-offer` → signed `/webhooks/stripe/starter` | `StarterServiceOffer`, `StarterStripeReceipt`, existing audit/order evidence and Stripe reconciliation | Staff-issued exact offer, accepted terms, Starter/campaign switches and eligible checkout. Owner must finalize paid terms and choose supervised live/refund proof or a separate nonproduction link. Agent must not charge |
| P1 Commercial Desk/readback/fulfillment | Existing commercial-order feed, staff draft/proposal/placement controllers; dashboard offer progress | `CommercialOrdersReadbackController`, `WeddingPlannerAuditEvents`, signed live payment receipts, package/receipt/final-approval evidence | Engineering-feed verification or issuer-bound staff, exact enabled routes, proven provenance; unknown aggregates remain null, not invented zero. No new ledger or refunds claimed |
| P1 Public catalog/availability | Ask Alpha → GET `/api/public/advertising-real-estate/catalog` | `BlueprintPhaseService.PublicCatalogAsync` → `PublicRealEstateCatalog.Project` | Existing anonymous projection deliberately excludes identity, assets, public prices and reservation authority. Failure is 503/unavailable; product geometry is not creator availability |
| P1 Ask Alpha consent/budget | Existing guided help and optional corporate Supabase intake AI/image lanes | `wedding-planner.js`; existing Supabase Edge intake, consent/usage receipts and SQL budget governor | Guided mode is local, not live AI. Paid mode requires existing frontend/backend/provider release, explicit consent and budget; no flags changed or provider call made. App `/api/ask-alpha/visitor-consent` is a non-writing boundary returning `REAL_VISITOR_CONSENT_BACKEND_NOT_CONFIGURED`, not a consent ledger |
| P2 Creative Academy generation/review | `production.html`, internal assessment; workspace Academy and `/api/operations/academy` routes | `AcademyProductionController`, `CreativeAcademyService`, `CreativeGenerationService`, existing Factory custody/import and review evidence | Customer workspace routes remain closed; internal assessment needs exact configured workspace plus staff/reviewer policy. Generation/import needs approved artifacts, consent/budget where applicable and independent acceptance, not demo output |
| P2 Wedding Planner matchmaking/brand/handoff | `/api/wedding-planner/workspaces…`, Brand DNA and sessions | `WeddingPlannerService`, `WeddingPlannerAccess`, economics handshake and Postgres workspace/audit records | Closed in onboarding except existing exact internal assessment routes. Needs reviewed route/method expansion, bound advertiser/staff identity and real matching inputs; no public workspace creation |
| P2 Fishing Fleet intelligence | Existing `/api/operations` fleet/source routes, staff fleet proposal/quote controllers | Existing operations services, `BlissDbContext`, `QuoteService` and sourced observations | Owner operations routes closed; staff feature gates and issuer-bound roles must be verified. Research/contact permission and acceptance required; no dispatch/outreach |
| P2 Advertising Real Estate inventory | Creator inventory and staff placement offers; public geometry catalog | Existing creator inventory/verification, `StaffCommercialPlacementOfferController`, Blueprint catalog | Verified channel rights and eligible capacity/consent; public catalog is not live inventory. Protected placement workflow switches and tenant acceptance required |
| P2 Economics quotations | `/api/economics/…`, staff fleet/illustration economics | `BlissDbContext`, `RateRecommendationService`, `QuoteService`, research/history services | Legacy Economics routes are closed and some have no declared authorization metadata. Never open the prefix. Exact role-protected release, sourced observations, currency/terms and owner quote acceptance required |
| P2 Mission Control/staff/admin | `/operations`, `/api/operations/…`, existing internal staff endpoints | Existing operations frontend/services and Postgres; verified engineering aggregate feeds | Operations/static generated media remain closed. Requires exact authorized console release, approved staff/owner identity, real evidence and worker/payment side-effect review. No global flag switch |
| P2 Source Media | Existing `/source-media/index.html`, `/api/demonstrations/library` and coverage endpoints | `ProspectDemonstrationService`, existing private media/custody workflow | Internal library and API stay closed. Need role-protected exact release, rights-cleared files and private storage/custody evidence. New access page is not a library |
| P2 Acquisition | Existing `/acquisition/*.html`, `/api/demonstrations` trackers/research | Existing demonstration/acquisition services and evidence records | Internal tracker/API stay closed; several routes have anonymous metadata, so prefix publication is unsafe. Needs exact operator gate, permitted research/contact provenance and real persistence acceptance |

## This release's exact gate delta

GET/HEAD only: three new access/readback pages, `creator-account.html`, `launch-navigation.js`, `launch-status.js`, and shared `alpha-brand-system.css` on the advertiser lane. True-locked preview gets presentation assets only (navigation script, shared CSS and logo), **not** the new pages/session reader. CSS is safe presentation and is imported by the public UI; it must not depend on staff release.

No new business API/method is opened. Existing creator/staff/workspace checks, public catalog projection, signed webhook and engineering-feed verification stay unchanged. Internal `/source-media/`, `/acquisition/`, `/operations` and generated media stay denied.

## Acceptance boundaries and next coherent release

Advertiser draft-save fixtures now exercise the actual browser script during delayed confirmation: edits made while the request is pending remain in the form, with an explicit unsaved-edits message. An unchanged confirmed draft clears the form; a later save of newer edits uses a new request key. The runtime checks also cover unchanged transport retries, overlapping-submit refusal, account-clear invalidation and failed-readback write suspension. Run `node --test scripts/advertiser-campaign-save-runtime.test.mjs scripts/advertiser-campaign-workspace-contract.test.mjs`. Local desktop/mobile browser checks use fictional API responses, not hosted authentication, persisted tenant acceptance or paid actions.

Local checks cover release-mode JS fixtures, generated corporate portal in both registration flag states, exact GET/HEAD/wrong-method gates, anonymous session, denied internal/private APIs and CORS. Browser checks cover visible navigation and anonymous login entry. These do not prove approved-account persistence, payment or full service integration.

Next: independent navigation/role review, owner test identities for browser→API→DB reload and tenant acceptance, staff readiness readback of Starter eligibility, then a reviewed first-order release. Wider modules follow as separate exact-route changes after their dependencies are satisfied. Do not delay navigation release for unrelated modules or claim a static access page fulfills them.
