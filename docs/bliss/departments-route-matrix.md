# Departments: canonical URLs and access (P0 milestone 1)

Corporate site: `https://alphacreativecontent.com` (Vercel). Application: `https://app.alphacreativecontent.com` (Railway, bliss-bot).

Every department opens on the **application origin**, through a temporary (307) Vercel redirect. Session cookies, CSRF
tokens and the OIDC callback therefore stay on one origin: there is no proxy, and no cookie is shared across origins.
The corporate index is `https://alphacreativecontent.com/departments.html`.

| Apex path | Opens | Who | Production gate entry |
|---|---|---|---|
| `/operations` | `/operations` (29-view console) | staff | Executive switch: static console, sign-in redirect, access-denied page |
| `/mission-control` | `/operations#/status` | staff | same, plus console reads (`Runtime:StaffConsole:ReadAccessEnabled`) |
| `/executive` | `/operations#/executive` | staff | Executive switch (5 readings) |
| `/fleet` | `/operations#/tempo` | staff | console reads; record lane with `…WriteAccessEnabled` |
| `/factory` | `/staff-creative-preparation.html` | staff | `StaffCreativePreparationRequested` (existing) |
| `/academy` | `/internal-academy-assessment.html` | staff or assigned reviewer | internal assessment workspace (existing) |
| `/commercial-desk` | `/commercial-desk.html` | staff | **this PR**: department pages under the read switch. APIs keep `CommercialReview` and staff-preparation entries |
| `/financial-review` | `/operations/financial-review/` | staff | **this PR**: SPA and hashed assets; `/api/financials/mock-review/*` reads. Notes writes not opened |
| `/planner` | `/production.html` (plus brand intake, handoff, measurement) | staff | **this PR**: pages; reads up to depth 9 under `/api/wedding-planner` |
| `/ai-workspace` | `/ai-workspace.html` | staff | #977 (read and write switches); spend governed by ControlledAi |
| `/advertiser` | `/advertiser-dashboard.html` | advertiser account | public allowlist (existing); controllers enforce identity |
| `/creator` | `/creator-dashboard.html` | creator account | creator registration switch (existing) |
| `/sign-in` | `/login.html` | anyone | public (existing) |

Anonymous visitors to staff pages get 401 (the console entry pages redirect to sign-in instead). Signed-in non-staff
accounts get 403 (the console entry pages show the access-denied page with subject and reason). With a switch off, the
registration-only 503 is unchanged.

## Remaining gaps for milestone 2 (not opened here)

- **Planner workspace writes:** brand DNA, production briefs, candidates, reviews, handoff plans and approvals, measurement proposals.
- **Commercial Desk:** custom-quote preview is covered by `CommercialReview`. Issue and reconcile stay closed by design (issuance is never listed).
- **Financial review notes** (`POST /api/financials/mock-review/notes`).
