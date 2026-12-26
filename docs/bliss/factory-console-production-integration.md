# Factory console in production: smallest secure integration (plan, P0)

Status: **plan only**. No code, configuration, deployment or data change is made by this document. It answers relay #575
comment 8081341560: integrate the Factory console into production using existing service code and staff authentication,
with no public staging proxy, no new spend, and no duplicate of the existing artwork interface.

## 1. What exists today (read from the code, not the hosts)

| Piece | Where | Authentication | Data |
|---|---|---|---|
| Factory admin console (`/console`, `/internal/admin/*`) | `railway-factory-staging/` (shipyard PR #670 head `13790f0e`), Railway service `alpha-hf-factory-engine-staging` | Pinned-key ES256/RS256 operator token, MFA-bound, **one allowed subject**, offline key mode (`admin-access.mjs`, `supabase-admin-access.mjs`) | Factory's own PostgreSQL (`alpha_factory` schema, 1-row STOP); the README forbids reusing the Bliss database |
| Factory owner channel (`/owner/*`) | same service | Bearer channel tokens with scopes (`read`, `illustrate`, `showcase`); Bliss holds `FACTORY_CHANNEL_TOKEN_BLISS` with scope `read` | Factory database |
| Production Bliss Factory interface | `StaffFactoryArtworkController`, `StaffFactoryAcademyImportController`, `staff-factory-artwork.js` on `/staff-creative-preparation.html` and the Academy assessment page | Bliss OIDC staff (`StaffCreativeReadinessController.IsStaff`) plus `StaffCreativePreparationRequested`; server-side channel token that never reaches the browser | Reads Factory artwork (`/owner/ad-jobs/*`); stores nothing except Academy imports under existing custody rules |

The production Bliss channel calls the Factory at `https://alpha-hf-factory-engine-staging.up.railway.app/`, a hard-coded
base address in `StaffFactoryArtworkController`. The Factory of record is therefore the **staging** service.

## 2. Recommended smallest integration: staff-only Factory view in Mission Control, read scope only

Mission Control gets one view, `#/factory`. It is backed by one Bliss controller:
- route: `GET /api/internal/factory-console/{reading}`;
- `{reading}` is an exact allowlist of Factory owner routes that the existing Bliss `read` scope can already reach.

| Reading | Factory route (GET, scope `read`) | Shows |
|---|---|---|
| `productivity` | `/owner/mission-productivity` | Mission productivity readback |
| `missions-preview` | `/owner/missions/preview` | Planned missions per Sailor (preview only) |
| `commercial-desk` | `/owner/commercial-desk` | Factory commercial desk readback |
| `mission-receipt` | `/owner/mission-receipts/{id}` | One receipt, opened from the productivity view |

The artwork library is **not** repeated. The view links to the existing Factory preparation page.

Security properties, all from existing mechanisms:
- **Staff only.** The controller requires `IsStaff` (issuer-bound operator or admin, approved subject) and the existing
  `StaffCreativePreparationRequested` switch. Optionally it also requires a new default-off switch,
  `Runtime:FactoryConsole:ReadAccessEnabled`. The production gate gets the same exact-route entry style as
  `/api/internal/factory-artwork`.
- **Not a proxy.** The route set is a fixed server-side allowlist. Query strings and arbitrary paths are refused. Each response
  is size-capped (256 KiB), JSON shape-checked, sent `no-store`, and never cached or persisted in Bliss.
- **Credential stays server-side.** The existing `read`-scope channel token is reused (`ReadChannel`). There is no new
  credential, no browser token and no Factory session cookie.
- **No writes.** Mission issuance (`POST /owner/missions`), inspections, prospect decisions and every
  `illustrate`-scope route stay unreachable. The `read` scope cannot call them, and Bliss exposes no such route.
- **No spend.** Read routes perform no provider calls. STOP and budget remain enforced inside the Factory.

Not adopted:
- Embedding or reverse-proxying `/console`. That is a public staging proxy and would mix two identity systems.
- Sharing the Factory operator MFA token with Bliss. The Factory pins one subject offline; Bliss staff are a different identity population.

## 3. Owner decisions and exact configuration before the view can go live

1. **Factory of record.** Either:
   - (a) accept the staging service as the Factory of record for read-only staff visibility, as production Bliss already
     does for artwork; or
   - (b) deploy a production Factory service in its own Railway project, then move the base address from a constant to
     configuration (`Factory:BaseAddress`, default the current host).

   Option (b) needs: an isolated PostgreSQL with the Factory migrations applied under the README's migration acceptance steps; STOP set; the
   owner channel tokens re-issued; and no `DATABASE_URL` shared with Bliss.
2. **Switch.** If adopted, the owner sets `Runtime:FactoryConsole:ReadAccessEnabled=true` on bliss-bot. It is default-off; Claude never sets it.
3. **Channel scope.** No change. `FACTORY_CHANNEL_SCOPE_BLISS` stays `read`. Granting `illustrate` to Bliss is out of scope.
4. **Data isolation (required in both options).**
   - Factory data stays in the Factory database.
   - Bliss stores no Factory console payloads.
   - Bliss logs record only route, status and timing, never bodies.
   - The Factory's tenant guard (`tenant=ALPHA_INTERNAL`, `release=HELD`, `delivery=NOT_SENT`) is re-checked on any artwork-linked field.

## 4. Implementation slice (after decision 1)

One draft PR in Bliss:
- the controller with the allowlist and shape checks;
- a gate entry;
- `frontend/operations/factory.js` plus the view and nav item;
- tests: staff 200 with a stubbed channel; non-staff 403; anonymous 401; switch off 503; non-allowlisted reading 404;
  oversized or invalid upstream 503; no write verb accepted; the token never appears in a response;
- a Mission Control browser check.

Estimated effort: one session, on the included subscription.
