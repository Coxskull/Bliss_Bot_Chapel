# app.alphacreativecontent.com route manifest (Task 13 P0)

Hosts:
- `alphacreativecontent.com` (apex): the Vercel marketing site. Unchanged by this fix.
- `app.alphacreativecontent.com`: the existing Railway Bliss service, reached through the loopback ingress alias `Runtime:LoopbackIngress:AdditionalPublicHosts`.
- `bliss-bot-production-5eb8.up.railway.app`: still accepted. It stays the deployment origin and the rollback path. There are no redirects to or from it.

Access on the app domain is decided by the existing `PublicAdvertiserRegistrationGate`, then cookie/OIDC authentication, then the controllers. Their checks are boundary checks, issuer-bound staff checks and per-record checks. Any path not listed below returns `503` JSON (non-operational). An unknown Host returns an empty `400` from the ingress.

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
| `/health/live` | 200 | GET/HEAD only, any host |
| `/api/auth/session` | 200 | anonymous: `accessAllowed=false`, no CSRF token |
| `/api/auth/supabase-config` | 200 | publishable key only |
| `/api/public/advertising-real-estate/catalog` | 200 | no price/identity |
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
| `/api/internal/creative-readiness`, `/api/internal/creative-preparation/*`, `/api/internal/commercial-*`, `/api/internal/factory-artwork/*` | 401 (flag-gated, otherwise 503) |
| `/internal-academy-assessment.html` + workspace routes | 503 unless one internal workspace is configured, then 401 or 403 |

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
