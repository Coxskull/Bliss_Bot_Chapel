# app.alphacreativecontent.com route manifest (Task 13 P0)

Hosts:
- `alphacreativecontent.com` (apex): the Vercel marketing site. Unchanged by this fix.
- `app.alphacreativecontent.com`: the existing Railway Bliss service, reached through the loopback ingress alias `Runtime:LoopbackIngress:AdditionalPublicHosts`.
- `bliss-bot-production-5eb8.up.railway.app`: still accepted. It stays the deployment origin and the rollback path. There are no redirects to or from it.

Access on the app domain is decided by the existing `PublicAdvertiserRegistrationGate`, then cookie/OIDC authentication, then the controllers. Their checks are boundary checks, issuer-bound staff checks and per-record checks. Requests rejected by the gate return `503` JSON (non-operational); omission from a summary table does not imply rejection. Exact methods, feature flags and the additional routes/assets below decide admission. An unknown Host returns an empty `400` from the ingress.

## Public (anonymous, static, no data)
| Path | App domain | Notes |
|---|---|---|
| `/`, `/index.html` | 200 | Bliss landing page |
| `/advertiser-login.html` | 200 | links to `/api/auth/login` |
| `/creator-login.html` | 200 | **newly allow-listed**; previously 503 on Railway |
| `/login.html` | 200 | **newly allow-listed**; credentials go only to Supabase via `oauth-consent.bundle.js` |
| `/oauth-consent.html`, `.css`, `.bundle.js` | 200 | Supabase OAuth consent screen |
| `/account-setup.html`, `/invitation-entry.js` | 200 | invitation/password recovery; Supabase only |
| `/advertiser-account-privacy.html`, `/advertiser-account-terms.html`, `/contact.html`, `/services.html` | 200 | notices |
| `/alpha-privacy.html`, `/alpha-terms.html`, `/creator-account-*.html`, `/join-creator.html` | 200 | when creator registration is released |
| `/join-advertiser.html`, `/join-creator.html` (unless served), `/support.html`, `/privacy-request.html`, `/creator-account.html`, `/advertising-bucharest.html`, `/advertising-medellin.html` | 308 to `https://alphacreativecontent.com` + same path and query | GET/HEAD only; these public pages are published by the corporate site |
| `/health/live` | 200 | GET/HEAD only, any host |
| `/api/auth/session` | 200 | anonymous: `accessAllowed=false`, no CSRF token |
| `/api/auth/supabase-config` | 200 or 503 | publishable key only; 503 when not configured |
| `/api/public/advertising-real-estate/catalog` | 200 or 503 | public projection, no price/identity; existing credential-free wildcard CORS |
| `/api/auth/login` | 302 to Supabase | `redirect_uri=https://app.alphacreativecontent.com/signin-oidc` |
| `/signin-oidc`, `/signout-callback-oidc` | framework | state/nonce/PKCE protected |

## Advertiser (shell is public; data needs an advertiser session)
| Path | Anonymous |
|---|---|
| `/advertiser-registration.html`, `/advertiser-dashboard.html` | 200 page shell, no data |
| `/api/advertisers/me`, `/registration-status`, `/my-campaign-drafts`, `/my-placement-offers` | 401 |
| `POST /api/advertisers/register`, drafts, offers | 401 or 400 CSRF; `AdvertiserApiBoundary` |

## Creator (only when creator registration is released)
| Path | Anonymous |
|---|---|
| `/creator-registration.html`, `/creator-dashboard.html` | 200 page shell, no data |
| `/api/creators/registration`, `/api/creators/campaign-invitations`, `/api/creators/allocation-history` | 401 |
| `POST /api/creators/register`, inventory, compensation response | 401 or 400 CSRF; `CreatorApiBoundary` |

## Staff (issuer-bound staff role; never public data)
| Path | Anonymous |
|---|---|
| `/advertiser-operator-review.html`, `/creator-operator-review.html`, `/staff-creative-preparation.html` | static shell only (no data); APIs below deny |
| `/api/advertisers/operator-review`, `/api/creators/operator-review/*` | 401 |
| Exact enabled `/api/internal/creative-readiness`, creative-preparation, commercial and Factory routes | 401 for anonymous; other methods/paths or disabled flags remain 503 |
| `/internal-academy-assessment.html` | 503 unless one internal workspace and both staff flags are configured; then static shell only |

## Owner / internal (not exposed)
| Path | App domain |
|---|---|
| `/operations`, `/operations/*`, `/swagger/*`, `/production.html`, `/brand-intake.html`, `/ai-workspace.html`, `/campaign-*.html` | 503 |
| `/api/wedding-planner/workspaces` (non-internal), `/api/bliss/*`, `/api/campaigns`, payments | 503 |
| `/.well-known/oauth-*`, `/oauth/*`, `/mcp` (Gemini MCP) | 503 unless MCP is explicitly enabled; owner approval requires an approved staff session. MCP public origin stays on Railway |
| `/api/internal/commercial-orders/readback`, `/api/internal/operations/inspection` | workload token only, no cookie access |
| `/webhooks/stripe/starter` | POST only when enabled; signature verified |
| `/health/ready`, `/health/posture` | 503 in restricted release |

Automated evidence: `Bliss.Tests/Api/AppDomainRouteTests.cs` drives the real `Program` pipeline with Host `app.alphacreativecontent.com`. `LoopbackIngressTests` uses a real Kestrel/YARP proxy.

## Additional exact public routes and assets

The tables above summarize route families, not the entire gate. An omitted path is not automatically a 503: the full method/path/feature-flag rules in `PublicAdvertiserRegistrationGate` are authoritative. The appended inventory covers every source HTML page and controller route; these additional static and middleware routes complete that inventory. Allowed routes still pass through authentication/controller checks. An unconfigured publishable login key produces 503. An absent static asset can reach the authenticated fallback and return 401; `/favicon.ico` is allow-listed but has no source file and returned 401 in both fixtures.

- `GET /preview-status`: 200 public JSON (`restrictedPreview=true`, `operational=false`); HEAD is not opened by the GET-only handler.
- `GET /api/advertisers/operator-review/starter-receipts`: unconditionally permitted at the gate, but the controller requires an issuer-bound staff session; anonymous requests return 401.
- GET/HEAD public assets: `/wedding-planner.css`, `/wedding-planner.js`, `/preview-lock.js`, `/assets/bliss-chapel-hero.jpg`, `/favicon.ico`, `/alpha-intake.css`, `/advertiser-registration.js`, `/advertiser-dashboard.js`, `/advertiser-campaign-drafts.js`, `/advertiser-placement-offers.js`, `/advertiser-operator-review.js`, `/creator-dashboard.css`, `/oauth-consent.css`, `/oauth-consent.bundle.js`, `/invitation-entry.js`, `/account-setup.bundle.js`.
- GET/HEAD creator assets, only with the existing creator-registration flags: `/creator-registration.js`, `/creator-dashboard.js`, `/creator-operator-review.js`, `/alpha-intake.js`.
- GET/HEAD staff assets, only with the existing staff-preparation flags: `/staff-creative-preparation.js`, `/staff-factory-artwork.js`, `/staff-illustration-economics.js`, `/alpha-brand-system.css`, `/ad-composer.js`, `/real-estate-showcase.js`.
- GET/HEAD `/internal-academy-assessment.js`: only when both staff flags and one internal assessment workspace are configured; the API still authorizes the exact workspace and identity.

## Feature-gated staff API exceptions

These routes are not blanket public APIs. The gate only permits the exact method/path when the existing flags allow it; controllers still enforce issuer, subject, role, workspace and per-record restrictions.

| Existing gate condition | Method | Exact additional route |
|---|---|---|
| Staff readiness | GET | `/api/internal/gemini-second-opinion/readiness`, `/api/internal/gemini-second-opinion/model` |
| Staff readiness and preparation | POST | `/api/internal/gemini-second-opinion/advise` |
| Staff readiness and preparation | GET | `/api/internal/gemini-second-opinion/receipt`, `/api/internal/commercial-orders/readback`, `/api/internal/operations/inspection` |
| Staff preparation | GET/POST as individually listed | Exact creative-preparation, creative-image, commercial-opportunities/proposal/fleet/placement and starter-video routes in the controller inventory below |
| Staff readiness and preparation | GET | Exact Factory artwork/gallery/geometry/preview paths with the required asset IDs/digests |
| Staff readiness and preparation and configured internal workspace | GET/POST as individually listed | Exact internal Academy/Brand DNA routes for that workspace; authenticated staff or assigned reviewer only |

The workload-token-only readback/inspection feeds reject browser cookies even for staff/owner. MCP discovery/authorization/registration/token routes and `/mcp` require their independent existing flags; the Stripe starter webhook requires its own flag and a valid signature. This change enables none of these flags.

## CORS, private content and acceptance limits

The pre-existing public catalog `/api/public/advertising-real-estate/catalog` deliberately sends `Access-Control-Allow-Origin: *` for a credential-free public projection. It sends no credential header. No private API CORS access is introduced.

Public dashboard/staff HTML is an existing static shell, not private account data. Private content remains controller/API-authorized. Restricted routes remain disabled, and `/creator-registration-preview.html` intentionally returns 404 before the gate.

The full source inventory below records local anonymous GET results in advertiser-only and creator/staff-enabled fixtures. It does not prove hosted configuration, browser rendering, actual OIDC completion, authenticated roles, POST/DELETE behavior or production acceptance. Do not enable disabled routes to obtain 200s. The owner-only [activation/rollback runbook](app-domain-activation-runbook.md) preserves the production approval gate.

## Complete source inventory and local anonymous snapshot

Local disposable `Program` pipeline with main prerequisite `3167ec6589179da7f09ff5f90847dd260c4291c3` incorporated. All 54 existing HTML pages and 384 controller method/routes (333 distinct templates) are inventoried. Columns compare advertiser-only with creator/staff flags enabled. GET probes use anonymous test authentication and in-memory storage; write methods and authenticated scenarios are inventory-only. These are not production statuses or hosted acceptance.

### Every source HTML page

| Path | Advertiser only | Creator/staff enabled |
|---|---:|---:|
| `/account-setup.html` | 200 | 200 |
| `/acquisition/balance.html` | 503 | 503 |
| `/acquisition/flow.html` | 503 | 503 |
| `/acquisition/grooming.html` | 503 | 503 |
| `/acquisition/index.html` | 503 | 503 |
| `/acquisition/inventory.html` | 503 | 503 |
| `/acquisition/laboratory.html` | 503 | 503 |
| `/acquisition/rotation.html` | 503 | 503 |
| `/acquisition/scale.html` | 503 | 503 |
| `/advertiser-account-privacy.html` | 200 | 200 |
| `/advertiser-account-rights.html` | 503 | 503 |
| `/advertiser-account-terms.html` | 200 | 200 |
| `/advertiser-dashboard.html` | 200 | 200 |
| `/advertiser-login.html` | 200 | 200 |
| `/advertiser-operator-review.html` | 200 | 200 |
| `/advertiser-registration.html` | 200 | 200 |
| `/advertiser-signin-preview.html` | 503 | 503 |
| `/advertising-bucharest.html` | 308 → corporate site | 308 → corporate site |
| `/advertising-medellin.html` | 308 → corporate site | 308 → corporate site |
| `/ai-workspace.html` | 503 | 503 |
| `/alpha-privacy.html` | 503 | 200 |
| `/alpha-terms.html` | 503 | 200 |
| `/ask-alpha-consent-preview.html` | 503 | 503 |
| `/brand-intake.html` | 503 | 503 |
| `/campaign-handoff.html` | 503 | 503 |
| `/campaign-measurement.html` | 503 | 503 |
| `/contact.html` | 200 | 200 |
| `/creator-account-privacy.html` | 503 | 200 |
| `/creator-account-terms.html` | 503 | 200 |
| `/creator-account.html` | 308 → corporate site | 308 → corporate site |
| `/creator-dashboard.html` | 503 | 200 |
| `/creator-login.html` | 200 | 200 |
| `/creator-operator-review.html` | 503 | 200 |
| `/creator-registration-preview.html` | 404 | 404 |
| `/creator-registration.html` | 503 | 200 |
| `/creator-signin-preview.html` | 503 | 503 |
| `/demonstrations/outreach.html` | 503 | 503 |
| `/demonstrations/prospect.html` | 503 | 503 |
| `/global-media.html` | 503 | 503 |
| `/index.html` | 200 | 200 |
| `/internal-academy-assessment.html` | 503 | 503 |
| `/join-advertiser.html` | 308 → corporate site | 308 → corporate site |
| `/join-creator.html` | 308 → corporate site | 200 |
| `/login.html` | 200 | 200 |
| `/oauth-consent.html` | 200 | 200 |
| `/operations/index.html` | 503 | 503 |
| `/privacy-request.html` | 308 → corporate site | 308 → corporate site |
| `/production.html` | 503 | 503 |
| `/real-estate-showcase.html` | 503 | 503 |
| `/services.html` | 200 | 200 |
| `/source-media/index.html` | 503 | 503 |
| `/staff-creative-preparation.html` | 503 | 200 |
| `/support-operator.html` | 503 | 503 |
| `/support.html` | 308 → corporate site | 308 → corporate site |
| `/swagger/index.html` | 503 | 503 |

### Static assets and non-controller probes

| Path | Advertiser only | Creator/staff enabled |
|---|---:|---:|
| `/` | 200 | 200 |
| `/account-setup.bundle.js` | 200 | 200 |
| `/ad-composer.js` | 503 | 200 |
| `/advertiser-campaign-drafts.js` | 200 | 200 |
| `/advertiser-dashboard.js` | 200 | 200 |
| `/advertiser-operator-review.js` | 200 | 200 |
| `/advertiser-placement-offers.js` | 200 | 200 |
| `/advertiser-registration.js` | 200 | 200 |
| `/alpha-brand-system.css` | 503 | 200 |
| `/alpha-intake.css` | 200 | 200 |
| `/alpha-intake.js` | 503 | 200 |
| `/api/auth/supabase-config` | 503 | 503 |
| `/assets/bliss-chapel-hero.jpg` | 200 | 200 |
| `/creator-dashboard.css` | 200 | 200 |
| `/creator-dashboard.js` | 503 | 200 |
| `/creator-operator-review.js` | 503 | 200 |
| `/creator-registration.js` | 503 | 200 |
| `/favicon.ico` | 401 | 401 |
| `/health/live` | 200 | 200 |
| `/health/posture` | 503 | 503 |
| `/health/ready` | 503 | 503 |
| `/internal-academy-assessment.js` | 503 | 503 |
| `/invitation-entry.js` | 200 | 200 |
| `/oauth-consent.bundle.js` | 200 | 200 |
| `/oauth-consent.css` | 200 | 200 |
| `/operations` | 503 | 503 |
| `/preview-lock.js` | 200 | 200 |
| `/preview-status` | 200 | 200 |
| `/real-estate-showcase.js` | 503 | 200 |
| `/staff-creative-preparation.js` | 503 | 200 |
| `/staff-factory-artwork.js` | 503 | 200 |
| `/staff-illustration-economics.js` | 503 | 200 |
| `/unknown-task13-route` | 503 | 503 |
| `/wedding-planner.css` | 200 | 200 |
| `/wedding-planner.js` | 200 | 200 |

### Every controller method/route

Parameterized GET paths use disposable IDs/digests; statuses show the gate/anonymous boundary, not existence of a real record. GET login and OAuth authorization flows were not started by this sweep. POST/DELETE actions were not submitted. These require authorized focused tests and hosted acceptance, not blanket business writes.

| Method | Source template | Anonymous GET: advertiser only / creator+staff |
|---|---|---|
| GET | `/.well-known/oauth-authorization-server` | 503 / 503 |
| GET | `/.well-known/oauth-protected-resource` | 503 / 503 |
| GET | `/.well-known/oauth-protected-resource/mcp` | 503 / 503 |
| GET | `/api/advertiser-opportunities` | 503 / 503 |
| GET | `/api/advertiser-programs` | 503 / 503 |
| GET | `/api/advertisers` | 503 / 503 |
| GET | `/api/advertisers/{id:guid}` | 503 / 503 |
| GET | `/api/advertisers/me` | 401 / 401 |
| GET | `/api/advertisers/my-campaign-drafts` | 401 / 401 |
| POST | `/api/advertisers/my-campaign-drafts` | Not submitted |
| POST | `/api/advertisers/my-campaign-drafts/creative-artwork` | Not submitted |
| POST | `/api/advertisers/my-campaign-drafts/creative-handoff-preview` | Not submitted |
| POST | `/api/advertisers/my-campaign-drafts/creative-provider-consent` | Not submitted |
| POST | `/api/advertisers/my-campaign-drafts/starter-offer` | Not submitted |
| GET | `/api/advertisers/my-placement-offers` | 401 / 401 |
| POST | `/api/advertisers/my-placement-offers` | Not submitted |
| GET | `/api/advertisers/operator-review` | 401 / 401 |
| POST | `/api/advertisers/operator-review` | Not submitted |
| GET | `/api/advertisers/operator-review/starter-receipts` | 401 / 401 |
| POST | `/api/advertisers/operator-review/starter-reconcile` | Not submitted |
| GET | `/api/advertisers/privacy-requests` | 503 / 503 |
| POST | `/api/advertisers/privacy-requests` | Not submitted |
| POST | `/api/advertisers/privacy-requests/{caseId:guid}/acknowledge` | Not submitted |
| POST | `/api/advertisers/privacy-requests/{caseId:guid}/finalize` | Not submitted |
| GET | `/api/advertisers/privacy-requests/operator-queue` | 503 / 503 |
| POST | `/api/advertisers/register` | Not submitted |
| GET | `/api/advertisers/registration-status` | 401 / 401 |
| GET | `/api/affiliate-networks` | 503 / 503 |
| POST | `/api/ask-alpha/visitor-consent/opt-in` | Not submitted |
| GET | `/api/ask-alpha/visitor-consent/readiness` | 503 / 503 |
| POST | `/api/ask-alpha/visitor-consent/withdraw` | Not submitted |
| GET | `/api/audit/export/{ledger}` | 503 / 503 |
| GET | `/api/audit/export/campaigns/{id:guid}` | 503 / 503 |
| GET | `/api/audit/export/creators/{id:guid}` | 503 / 503 |
| GET | `/api/audit/export/matches/{id:guid}` | 503 / 503 |
| POST | `/api/audit/verify` | Not submitted |
| GET | `/api/auth/login` | Not submitted |
| POST | `/api/auth/logout` | Not submitted |
| GET | `/api/auth/session` | 200 / 200 |
| GET | `/api/bliss/matches` | 503 / 503 |
| POST | `/api/bliss/matches` | Not submitted |
| GET | `/api/bliss/matches/{id:guid}` | 503 / 503 |
| POST | `/api/bliss/matches/{id:guid}/evaluate-rules` | Not submitted |
| GET | `/api/bliss/matches/{id:guid}/evaluation-runs` | 503 / 503 |
| GET | `/api/bliss/matches/{id:guid}/review-decisions` | 503 / 503 |
| GET | `/api/campaign-bindings/queue` | 503 / 503 |
| GET | `/api/campaign-placement-runs` | 503 / 503 |
| GET | `/api/campaign-placement-runs/{id:guid}` | 503 / 503 |
| POST | `/api/campaign-placements` | Not submitted |
| GET | `/api/campaigns` | 503 / 503 |
| GET | `/api/campaigns/{id:guid}` | 503 / 503 |
| GET | `/api/content-items` | 503 / 503 |
| GET | `/api/content-items/{id:guid}` | 503 / 503 |
| GET | `/api/creator-ingestions` | 503 / 503 |
| POST | `/api/creator-ingestions` | Not submitted |
| GET | `/api/creator-ingestions/{id:guid}` | 503 / 503 |
| GET | `/api/creators` | 503 / 503 |
| GET | `/api/creators/{id:guid}` | 503 / 503 |
| GET | `/api/creators/allocation-history` | 503 / 401 |
| GET | `/api/creators/campaign-invitations` | 503 / 401 |
| POST | `/api/creators/campaign-invitations` | Not submitted |
| POST | `/api/creators/compensation-response` | Not submitted |
| POST | `/api/creators/inventory/draft` | Not submitted |
| POST | `/api/creators/inventory/pause` | Not submitted |
| GET | `/api/creators/me` | 503 / 503 |
| GET | `/api/creators/operator-review` | 503 / 401 |
| POST | `/api/creators/operator-review` | Not submitted |
| POST | `/api/creators/operator-review/agreement-evidence` | Not submitted |
| GET | `/api/creators/operator-review/allocation-history` | 503 / 401 |
| POST | `/api/creators/operator-review/allocation-history` | Not submitted |
| GET | `/api/creators/operator-review/campaign-invitation` | 503 / 401 |
| POST | `/api/creators/operator-review/campaign-invitation` | Not submitted |
| GET | `/api/creators/operator-review/compensation-proposal` | 503 / 401 |
| POST | `/api/creators/operator-review/compensation-proposal` | Not submitted |
| POST | `/api/creators/operator-review/designed-preview-custody` | Not submitted |
| POST | `/api/creators/operator-review/designed-preview-hosted` | Not submitted |
| GET | `/api/creators/operator-review/designed-preview-review` | 503 / 401 |
| POST | `/api/creators/operator-review/factory-artwork` | Not submitted |
| POST | `/api/creators/operator-review/factory-private-video` | Not submitted |
| POST | `/api/creators/operator-review/factory-render-status` | Not submitted |
| POST | `/api/creators/operator-review/factory-submission` | Not submitted |
| POST | `/api/creators/operator-review/factory-visual-review` | Not submitted |
| POST | `/api/creators/operator-review/fictional-preview` | Not submitted |
| GET | `/api/creators/operator-review/fulfillment-manifest` | 503 / 401 |
| GET | `/api/creators/operator-review/inventory` | 503 / 401 |
| POST | `/api/creators/operator-review/inventory` | Not submitted |
| POST | `/api/creators/operator-review/payable-review` | Not submitted |
| GET | `/api/creators/operator-review/settlement-evidence` | 503 / 401 |
| POST | `/api/creators/operator-review/settlement-evidence` | Not submitted |
| GET | `/api/creators/operator-review/settlement-exception` | 503 / 401 |
| POST | `/api/creators/operator-review/settlement-exception` | Not submitted |
| POST | `/api/creators/operator-review/verify-channel` | Not submitted |
| POST | `/api/creators/register` | Not submitted |
| GET | `/api/creators/registration` | 503 / 401 |
| GET | `/api/data-provenances` | 503 / 503 |
| GET | `/api/demonstrations/{slug}` | 503 / 503 |
| GET | `/api/demonstrations/{slug}/concepts/{conceptId}/qr` | 503 / 503 |
| GET | `/api/demonstrations/{slug}/concepts/{conceptId}/source` | 503 / 503 |
| GET | `/api/demonstrations/{slug}/concepts/{conceptId}/video` | 503 / 503 |
| POST | `/api/demonstrations/{slug}/contact-roads` | Not submitted |
| POST | `/api/demonstrations/{slug}/decision-maker` | Not submitted |
| POST | `/api/demonstrations/{slug}/delivery` | Not submitted |
| POST | `/api/demonstrations/{slug}/economics-price` | Not submitted |
| POST | `/api/demonstrations/{slug}/events` | Not submitted |
| GET | `/api/demonstrations/{slug}/grooming` | 503 / 503 |
| POST | `/api/demonstrations/{slug}/grooming/research` | Not submitted |
| POST | `/api/demonstrations/{slug}/messages` | Not submitted |
| POST | `/api/demonstrations/{slug}/produce` | Not submitted |
| POST | `/api/demonstrations/{slug}/progression` | Not submitted |
| POST | `/api/demonstrations/{slug}/rematch` | Not submitted |
| POST | `/api/demonstrations/{slug}/suppression` | Not submitted |
| POST | `/api/demonstrations/{slug}/wedding-planner` | Not submitted |
| POST | `/api/demonstrations/abc-pharmacy/produce` | Not submitted |
| GET | `/api/demonstrations/balance` | 503 / 503 |
| GET | `/api/demonstrations/buying-roles` | 503 / 503 |
| GET | `/api/demonstrations/catalog` | 503 / 503 |
| GET | `/api/demonstrations/conversation-laboratory` | 503 / 503 |
| GET | `/api/demonstrations/creative-inventory` | 503 / 503 |
| POST | `/api/demonstrations/creative-inventory` | Not submitted |
| POST | `/api/demonstrations/discover` | Not submitted |
| POST | `/api/demonstrations/factory-batch` | Not submitted |
| POST | `/api/demonstrations/flow` | Not submitted |
| GET | `/api/demonstrations/library` | 503 / 503 |
| GET | `/api/demonstrations/rotation` | 503 / 503 |
| POST | `/api/demonstrations/rotation` | Not submitted |
| GET | `/api/demonstrations/scale-proof` | 503 / 503 |
| POST | `/api/demonstrations/source-media` | Not submitted |
| POST | `/api/demonstrations/source-media/studio-slice` | Not submitted |
| GET | `/api/economics/audience-snapshots` | 503 / 503 |
| GET | `/api/economics/audience-snapshots/{id:guid}` | 503 / 503 |
| GET | `/api/economics/campaign-performance` | 503 / 503 |
| POST | `/api/economics/campaign-performance` | Not submitted |
| GET | `/api/economics/campaign-performance/{id:guid}` | 503 / 503 |
| GET | `/api/economics/compensation-illustrations` | 503 / 503 |
| POST | `/api/economics/compensation-illustrations` | Not submitted |
| GET | `/api/economics/compensation-illustrations/{id:guid}` | 503 / 503 |
| GET | `/api/economics/compensation-rule-versions` | 503 / 503 |
| GET | `/api/economics/exchange-rates` | 503 / 503 |
| GET | `/api/economics/exchange-rates/{id:guid}` | 503 / 503 |
| GET | `/api/economics/historical-placements` | 503 / 503 |
| POST | `/api/economics/historical-placements` | Not submitted |
| GET | `/api/economics/historical-placements/{id:guid}` | 503 / 503 |
| GET | `/api/economics/industry-profiles` | 503 / 503 |
| GET | `/api/economics/industry-profiles/{id:guid}` | 503 / 503 |
| GET | `/api/economics/inventory-benchmarks` | 503 / 503 |
| GET | `/api/economics/inventory-benchmarks/{id:guid}` | 503 / 503 |
| GET | `/api/economics/market-profiles` | 503 / 503 |
| GET | `/api/economics/market-profiles/{id:guid}` | 503 / 503 |
| GET | `/api/economics/markets` | 503 / 503 |
| GET | `/api/economics/markets/{id:guid}` | 503 / 503 |
| GET | `/api/economics/observations` | 503 / 503 |
| GET | `/api/economics/observations/{id:guid}` | 503 / 503 |
| GET | `/api/economics/performance-snapshots` | 503 / 503 |
| GET | `/api/economics/performance-snapshots/{id:guid}` | 503 / 503 |
| GET | `/api/economics/pricing-models` | 503 / 503 |
| GET | `/api/economics/pricing-models/{id:guid}` | 503 / 503 |
| GET | `/api/economics/pricing-rule-versions` | 503 / 503 |
| GET | `/api/economics/quotes` | 503 / 503 |
| POST | `/api/economics/quotes` | Not submitted |
| GET | `/api/economics/quotes/{id:guid}` | 503 / 503 |
| POST | `/api/economics/quotes/{id:guid}/approvals` | Not submitted |
| POST | `/api/economics/quotes/{id:guid}/outcomes` | Not submitted |
| POST | `/api/economics/quotes/{id:guid}/versions` | Not submitted |
| GET | `/api/economics/recommendations` | 503 / 503 |
| POST | `/api/economics/recommendations` | Not submitted |
| GET | `/api/economics/recommendations/{id:guid}` | 503 / 503 |
| POST | `/api/economics/research-candidates/{id:guid}/review` | Not submitted |
| GET | `/api/economics/research-runs` | 503 / 503 |
| POST | `/api/economics/research-runs` | Not submitted |
| GET | `/api/economics/research-runs/{id:guid}` | 503 / 503 |
| POST | `/api/economics/research-runs/{id:guid}/candidates` | Not submitted |
| GET | `/api/economics/research-sources` | 503 / 503 |
| GET | `/api/economics/research-sources/{id:guid}` | 503 / 503 |
| POST | `/api/financials/mock-bound-webhooks` | Not submitted |
| POST | `/api/financials/mock-payments/reconcile` | Not submitted |
| POST | `/api/financials/mock-refunds` | Not submitted |
| POST | `/api/financials/mock-refunds/reconcile` | Not submitted |
| GET | `/api/financials/mock-review/cases/{operationId:guid}` | 503 / 503 |
| GET | `/api/financials/mock-review/cases/{operationId:guid}/campaign-dossier/{handoffId:guid}` | 503 / 503 |
| GET | `/api/financials/mock-review/cases/{operationId:guid}/campaign-evidence` | 503 / 503 |
| GET | `/api/financials/mock-review/cases/{operationId:guid}/evidence-export` | 503 / 503 |
| GET | `/api/financials/mock-review/cases/{operationId:guid}/note-retries/{retryKey:guid}` | 503 / 503 |
| GET | `/api/financials/mock-review/cases/{operationId:guid}/notes` | 503 / 503 |
| POST | `/api/financials/mock-review/notes` | Not submitted |
| GET | `/api/financials/mock-review/notes/{noteId:guid}` | 503 / 503 |
| GET | `/api/financials/mock-review/queue` | 503 / 503 |
| GET | `/api/financials/mock-review/recovery-context` | 503 / 503 |
| POST | `/api/financials/mock-status-webhooks` | Not submitted |
| POST | `/api/financials/mock-webhooks` | Not submitted |
| GET | `/api/financials/modules/{module}/operations` | 503 / 503 |
| POST | `/api/financials/payment-operations` | Not submitted |
| GET | `/api/internal/commercial-fleet-quote` | 503 / 401 |
| POST | `/api/internal/commercial-fleet-quote` | Not submitted |
| GET | `/api/internal/commercial-fleet-quote/review` | 503 / 401 |
| POST | `/api/internal/commercial-fleet-quote/review` | Not submitted |
| GET | `/api/internal/commercial-opportunities` | 503 / 401 |
| GET | `/api/internal/commercial-opportunities/creator-industry` | 503 / 401 |
| POST | `/api/internal/commercial-opportunities/creator-industry` | Not submitted |
| POST | `/api/internal/commercial-opportunities/creator-industry/revoke` | Not submitted |
| GET | `/api/internal/commercial-opportunities/creator-market-map` | 503 / 401 |
| POST | `/api/internal/commercial-opportunities/match-review` | Not submitted |
| GET | `/api/internal/commercial-opportunities/orders` | 503 / 401 |
| GET | `/api/internal/commercial-opportunities/reconsideration` | 503 / 401 |
| GET | `/api/internal/commercial-opportunities/reconsideration/auto-status` | 503 / 401 |
| POST | `/api/internal/commercial-opportunities/reconsideration/form` | Not submitted |
| GET | `/api/internal/commercial-opportunities/research-leads` | 503 / 401 |
| GET | `/api/internal/commercial-orders/readback` | 503 / 401 |
| POST | `/api/internal/commercial-placement-quote` | Not submitted |
| POST | `/api/internal/commercial-placement-quote/rate` | Not submitted |
| POST | `/api/internal/commercial-placement-quote/review` | Not submitted |
| POST | `/api/internal/commercial-proposal` | Not submitted |
| POST | `/api/internal/commercial-proposal/affiliate` | Not submitted |
| GET | `/api/internal/commercial-proposal/drafts` | 503 / 401 |
| POST | `/api/internal/commercial-proposal/fleet` | Not submitted |
| POST | `/api/internal/commercial-proposal/lead-generation` | Not submitted |
| POST | `/api/internal/commercial-proposal/offer` | Not submitted |
| POST | `/api/internal/commercial-proposal/offer/hold` | Not submitted |
| POST | `/api/internal/commercial-proposal/offer/hold/release` | Not submitted |
| GET | `/api/internal/commercial-proposal/offers` | 503 / 401 |
| GET | `/api/internal/commercial-proposal/slot-ledger` | 503 / 401 |
| POST | `/api/internal/creative-image-reservation` | Not submitted |
| POST | `/api/internal/creative-image-review` | Not submitted |
| POST | `/api/internal/creative-preparation` | Not submitted |
| GET | `/api/internal/creative-preparation/quality-rejections` | 503 / 401 |
| GET | `/api/internal/creative-preparation/queue` | 503 / 401 |
| POST | `/api/internal/creative-preparation/starter-checkout` | Not submitted |
| GET | `/api/internal/creative-preparation/starter-country-closure-report` | 503 / 401 |
| POST | `/api/internal/creative-preparation/starter-offer` | Not submitted |
| POST | `/api/internal/creative-preparation/starter-offer-provenance` | Not submitted |
| POST | `/api/internal/creative-preparation/starter-order-closure` | Not submitted |
| POST | `/api/internal/creative-preparation/starter-package-evidence` | Not submitted |
| POST | `/api/internal/creative-preparation/starter-package-file` | Not submitted |
| GET | `/api/internal/creative-preparation/starter-payment-status` | 503 / 401 |
| GET | `/api/internal/creative-readiness` | 503 / 401 |
| GET | `/api/internal/factory-artwork` | 503 / 401 |
| GET | `/api/internal/factory-artwork/{assetId:guid}/{variant}` | 503 / 503 |
| POST | `/api/internal/factory-artwork/{assetId:guid}/academy-candidate` | Not submitted |
| GET | `/api/internal/factory-artwork/{assetId:guid}/academy-candidate/{briefId:guid}` | 503 / 503 |
| GET | `/api/internal/factory-artwork/{assetId:guid}/previews` | 503 / 401 |
| GET | `/api/internal/factory-artwork/{assetId:guid}/previews/{file}` | 503 / 503 |
| GET | `/api/internal/factory-artwork/{assetId:guid}/quality` | 503 / 401 |
| GET | `/api/internal/factory-artwork/real-estate-geometry` | 503 / 401 |
| POST | `/api/internal/gemini-second-opinion/advise` | Not submitted |
| GET | `/api/internal/gemini-second-opinion/model` | 503 / 401 |
| GET | `/api/internal/gemini-second-opinion/readiness` | 503 / 401 |
| GET | `/api/internal/gemini-second-opinion/receipt` | 503 / 401 |
| POST | `/api/internal/gemini-second-opinion/reconcile` | Not submitted |
| GET | `/api/internal/operations/inspection` | 503 / 401 |
| POST | `/api/internal/starter-video/render-authorization` | Not submitted |
| POST | `/api/internal/starter-video/render-dispatch` | Not submitted |
| POST | `/api/internal/starter-video/render-exception` | Not submitted |
| GET | `/api/match-evaluation-runs` | 503 / 503 |
| GET | `/api/match-evaluation-runs/{id:guid}` | 503 / 503 |
| GET | `/api/match-formation-runs` | 503 / 503 |
| GET | `/api/match-formation-runs/{id:guid}` | 503 / 503 |
| GET | `/api/match-review-decisions` | 503 / 503 |
| POST | `/api/match-review-decisions` | Not submitted |
| GET | `/api/match-review-decisions/{id:guid}` | 503 / 503 |
| GET | `/api/match-reviews/queue` | 503 / 503 |
| GET | `/api/network-accesses` | 503 / 503 |
| GET | `/api/operations/academy` | 503 / 503 |
| GET | `/api/operations/academy/acceptance-voyages` | 503 / 503 |
| POST | `/api/operations/academy/acceptance-voyages` | Not submitted |
| POST | `/api/operations/academy/acceptance-voyages/{voyageKey}/human-review` | Not submitted |
| POST | `/api/operations/academy/acceptance-voyages/{voyageKey}/visual-review` | Not submitted |
| POST | `/api/operations/academy/curriculum` | Not submitted |
| POST | `/api/operations/academy/dna` | Not submitted |
| POST | `/api/operations/academy/generate` | Not submitted |
| GET | `/api/operations/academy/harborlight-review` | 503 / 503 |
| POST | `/api/operations/academy/harborlight-review` | Not submitted |
| POST | `/api/operations/academy/parity` | Not submitted |
| POST | `/api/operations/academy/production-brief` | Not submitted |
| POST | `/api/operations/academy/visual` | Not submitted |
| GET | `/api/operations/acceptance` | 503 / 503 |
| POST | `/api/operations/acceptance` | Not submitted |
| GET | `/api/operations/blueprint` | 503 / 503 |
| POST | `/api/operations/blueprint/adapt` | Not submitted |
| POST | `/api/operations/blueprint/ask` | Not submitted |
| GET | `/api/operations/blueprint/joint-acceptance` | 503 / 503 |
| GET | `/api/operations/blueprint/references/{referenceId}/image` | 503 / 503 |
| GET | `/api/operations/blueprint/showcases/{showcaseId}/image` | 503 / 503 |
| GET | `/api/operations/blueprint/unassigned/{*fileName}` | 503 / 503 |
| GET | `/api/operations/campaign-readiness` | 503 / 503 |
| GET | `/api/operations/creative` | 503 / 503 |
| POST | `/api/operations/creative` | Not submitted |
| GET | `/api/operations/discovery` | 503 / 503 |
| GET | `/api/operations/fuel` | 503 / 503 |
| GET | `/api/operations/handoff` | 503 / 503 |
| POST | `/api/operations/handoff` | Not submitted |
| GET | `/api/operations/hosted` | 503 / 503 |
| POST | `/api/operations/hosted` | Not submitted |
| GET | `/api/operations/learning` | 503 / 503 |
| POST | `/api/operations/learning` | Not submitted |
| GET | `/api/operations/ledger` | 503 / 503 |
| POST | `/api/operations/ledger/budget` | Not submitted |
| POST | `/api/operations/ledger/cost` | Not submitted |
| POST | `/api/operations/ledger/review` | Not submitted |
| GET | `/api/operations/measure` | 503 / 503 |
| POST | `/api/operations/measure` | Not submitted |
| GET | `/api/operations/metrics` | 503 / 503 |
| POST | `/api/operations/metrics` | Not submitted |
| GET | `/api/operations/mission-control/evidence` | 503 / 503 |
| POST | `/api/operations/mission-control/evidence` | Not submitted |
| GET | `/api/operations/mission-control/evidence/{evidenceId}` | 503 / 503 |
| POST | `/api/operations/mission-control/evidence/{evidenceId}/files` | Not submitted |
| POST | `/api/operations/mission-control/evidence/{evidenceId}/retest` | Not submitted |
| POST | `/api/operations/mission-control/evidence/{evidenceId}/review` | Not submitted |
| POST | `/api/operations/mission-control/retrieval-probe` | Not submitted |
| POST | `/api/operations/mission-control/upload-folder` | Not submitted |
| GET | `/api/operations/mission-control/validation-catalog` | 503 / 503 |
| POST | `/api/operations/mission-control/validation-catalog/run` | Not submitted |
| POST | `/api/operations/mission-control/validation-catalog/select` | Not submitted |
| GET | `/api/operations/models` | 503 / 503 |
| POST | `/api/operations/models` | Not submitted |
| GET | `/api/operations/rotation` | 503 / 503 |
| POST | `/api/operations/rotation` | Not submitted |
| GET | `/api/operations/routes` | 503 / 503 |
| POST | `/api/operations/routes/transmission` | Not submitted |
| GET | `/api/operations/tempo` | 503 / 503 |
| POST | `/api/operations/tempo` | Not submitted |
| GET | `/api/operations/tempo/fleets` | 503 / 503 |
| GET | `/api/operations/week` | 503 / 503 |
| POST | `/api/operations/week` | Not submitted |
| GET | `/api/program-accesses` | 503 / 503 |
| GET | `/api/public/advertising-real-estate/catalog` | 200 / 200 |
| GET | `/api/rule-versions` | 503 / 503 |
| GET | `/api/rule-versions/{id:guid}` | 503 / 503 |
| GET | `/api/runtime/status` | 503 / 503 |
| POST | `/api/runtime/throttle-check` | Not submitted |
| GET | `/api/wedding-planner/economics/recommendations/{requestId:guid}` | 503 / 503 |
| GET | `/api/wedding-planner/messages/{messageId:guid}` | 503 / 503 |
| GET | `/api/wedding-planner/sessions/{sessionId:guid}` | 503 / 503 |
| GET | `/api/wedding-planner/sessions/{sessionId:guid}/economics/recommendations` | 503 / 503 |
| POST | `/api/wedding-planner/sessions/{sessionId:guid}/economics/recommendations` | Not submitted |
| GET | `/api/wedding-planner/sessions/{sessionId:guid}/messages` | 503 / 503 |
| POST | `/api/wedding-planner/sessions/{sessionId:guid}/messages` | Not submitted |
| GET | `/api/wedding-planner/workspaces` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/ai/readiness` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/ai/runs` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/ai/runs` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/ai/runs/{runId:guid}` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/ai/runs/{runId:guid}/attach-candidate` | Not submitted |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/ai/runs/{runId:guid}/cancel` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/ai/runs/{runId:guid}/image` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/audit` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/brand-dna` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/brand-dna` | Not submitted |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/brand-dna/confirm` | Not submitted |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/handoff/campaigns` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/handoff/candidates/{candidateId:guid}/approvals` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/handoff/candidates/{candidateId:guid}/approvals` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/handoff/options` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/handoff/plans` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/handoff/plans` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/handoff/plans/{handoffId:guid}/ask-alpha-preflight` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/handoff/plans/{handoffId:guid}/funding-preflight` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/measurement` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/measurement/observations` | Not submitted |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/measurement/proposals` | Not submitted |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/measurement/proposals/{proposalId:guid}/reviews` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/briefs` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/briefs` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/briefs/{briefId:guid}` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/briefs/{briefId:guid}/candidates` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/briefs/{briefId:guid}/candidates/{candidateId:guid}/image` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/briefs/{briefId:guid}/candidates/{candidateId:guid}/reviews` | Not submitted |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/briefs/{briefId:guid}/geography-evidence` | Not submitted |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/references` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/review/briefs/{briefId:guid}` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/production/review/briefs/{briefId:guid}/candidates/{candidateId:guid}/image` | 503 / 503 |
| GET | `/api/wedding-planner/workspaces/{workspaceId:guid}/sessions` | 503 / 503 |
| POST | `/api/wedding-planner/workspaces/{workspaceId:guid}/sessions` | Not submitted |
| GET | `/demonstrations/{slug:regex(^[a-z0-9-]+$)}` | 503 / 503 |
| DELETE | `/mcp` | Not submitted |
| GET | `/mcp` | 503 / 503 |
| POST | `/mcp` | Not submitted |
| GET | `/oauth/authorize` | Not submitted |
| POST | `/oauth/authorize/approve` | Not submitted |
| POST | `/oauth/register` | Not submitted |
| POST | `/oauth/token` | Not submitted |
| GET | `/outreach/{slug:regex(^[a-z0-9-]+$)}` | 503 / 503 |
| POST | `/webhooks/stripe/starter` | Not submitted |
### Apex marketing/information build inventory (unchanged)

Vercel's `scripts/build-vercel-portal.mjs` builds `/` from `global-media.html` and includes `/index.html`, `/join-creator.html`, `/join-advertiser.html`, `/privacy-request.html`, `/advertising-medellin.html`, `/advertising-bucharest.html`, `/creator-account.html`, `/creator-login.html`, `/advertiser-login.html`, `/alpha-privacy.html`, `/alpha-terms.html`, `/advertiser-account-privacy.html`, `/advertiser-account-terms.html`, `/services.html`, `/contact.html`, `/support.html`, `/support-operator.html`, `/real-estate-showcase.html`. Source inclusion is not hosted status/rendering evidence. No apex build or route change is introduced here; verify apex continuity after an separately authorized release.
