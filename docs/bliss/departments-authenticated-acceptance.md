# Departments: authenticated acceptance checklist (P0)

Who runs it: the owner, or a relay signed in as an approved staff principal, in a normal browser on production. Claude
does not sign in or call hosted endpoints, so these results must come from that session. For every department, record:
the time, the account role (staff, advertiser, creator or anonymous), the HTTP status, the visible outcome and any record ID.

Prerequisites:
- the owner-controlled switches `Runtime:StaffConsole:ReadAccessEnabled`, `Runtime:StaffConsole:WriteAccessEnabled` and
  `Runtime:ExecutiveOverview:StaffAccessEnabled` are set as the owner intends;
- Global STOP and the financial controls are unchanged.

A write below is a synthetic, clearly labelled TEST record. Nothing in this checklist sends, pays, publishes or contacts anyone.

## 1. Access boundary (apex short links redirect to the application, #980)

| Check | Expected |
|---|---|
| Anonymous `https://alphacreativecontent.com/operations` | 307 to the app, then the sign-in page (`/api/auth/login?returnUrl=%2Foperations`) |
| Anonymous `/production.html` (via `/academy`) | 401 |
| Signed-in non-staff `/operations` | Access-denied page showing the subject and reason code |
| Signed-in staff `/operations` | Mission Control loads; the sidebar shows **Departments** (#982) |
| Any department page with the read switch off | Registration-only 503 |

## 2. Department walkthrough (signed-in staff)

| Department | Open | Functional action | Readback that proves persistence |
|---|---|---|---|
| Mission Control | `/operations#/overview` | Views load with 0 console errors | Executive overview shows 5/5 readings |
| Planner intake | `/brand-intake.html` | Open a TEST workspace, save brand DNA, confirm | Reload: history versions 1 and 2, status CONFIRMED |
| Academy production | `/production.html` | Create a brief from the confirmed brand, submit a candidate, record an instructor review | Reload: brief history lists the candidate and the review; the review is not campaign-ready |
| Academy assessment | `/internal-academy-assessment.html` | Open the assigned assessment workspace | The assessment list renders for the assigned reviewer |
| Factory preparation | `/staff-creative-preparation.html` | Search the Private Factory artwork library and open one held asset; run **Check Factory geometry parity** | The asset previews as HELD / NOT_SENT; parity shows MATCH or a stated difference list |
| Creative handoff | `/campaign-handoff.html` | Record advertiser, QA and inventory-fit approvals, then plan the handoff | Reload: the plan is listed; `campaignActivated=false`, delivery NOT_SENT |
| Campaign evidence | `/campaign-measurement.html` | Record a LOCAL_VALIDATION observation, a proposal and an independent review | Reload: the observation and proposal are listed; the proposal is still PROPOSED |
| Commercial Desk | `/commercial-desk.html` | Open the staff desk | Quotation issuance and acceptance remain disabled by switch |
| Financial review | `/operations/financial-review/` | Open the review (the SPA is built into the image; if it shows a note form, add a TEST note) | Readings render; no cash or payment state changes |
| AI planning | `/ai-workspace.html` | Open the workspace | Spend remains governed by ControlledAi; no provider call without the release switch |

The HTTP-level automated equivalent of the Planner, Academy, handoff and measurement rows is
`Bliss.Tests/Api/EndToEndPlannerAcceptanceMissionTests` (#981). The Fleet-to-Chapel chain is
`EndToEndChapelAcceptanceMissionTests` (#981). Those are engineering tests. This checklist is the operational evidence.

## 3. Known gaps (no change made here)

- **Factory console.** The full Henry Ford Industrial Sailor Factory console runs only on the Railway staging service.
  Production Bliss has the Factory artwork library, geometry parity, previews and the Factory-to-Academy import, as listed
  above. A production Factory console needs an owner deployment decision.
- **Fleet.** There is no standalone Fleet application. Fleet is Mission Control's lanes and tempo view (`/fleet`).
