# Open-page UI review and validation

This is a presentation-only companion to AGM-571 app-domain activation. It is not an activation prerequisite and must not be merged or deployed without independent review and owner approval.

## Scope

The owner's “all 52 open pages” route scope resolves to these 23 distinct HTML documents currently open on the application host:

- Home: `index`.
- Account access: `account-setup`, `login`, `oauth-consent`.
- Advertisers: `advertiser-login`, `advertiser-registration`, `advertiser-dashboard`, `advertiser-operator-review`, `advertiser-account-privacy`, `advertiser-account-terms`.
- Creators: `creator-login`, `creator-registration`, `creator-dashboard`, `creator-operator-review`, `creator-account-privacy`, `creator-account-terms`, `join-creator`.
- Information: `alpha-privacy`, `alpha-terms`, `contact`, `services`.
- Staff: `internal-academy-assessment`, `staff-creative-preparation`.

Every document loads `/bliss-ui.css` after its existing styles. The shared layer uses the approved existing ALPHA wordmark, navy/gold palette, responsive navigation, consistent footers, keyboard focus and reduced-motion overrides. The favicon is derived from that wordmark. No external font or asset service is added.

Only the exact GET/HEAD paths `/bliss-ui.css` and `/assets/alpha-global-media-logo.svg` are added to the registration-only gate. `/favicon.ico` was already allowed. No page, API, POST route, feature flag, identity-provider setting, ingress setting or production variable is opened or changed. The existing gated `/alpha-brand-system.css` contract remains unchanged; the new shared layer is independent of that import.

Existing IDs, form/control attributes, scripts, link destinations, policy/consent language, security metadata and main content are preserved. The only main-content addition is an explicit label for the existing fictional MP4 picker. New main IDs on previously unanchored pages support skip links. The observed faint homepage timestamp is corrected in CSS.

The Vercel builder copies the shared stylesheet and favicon for the already-published informational/login pages. It does not publish any additional HTML document or protected workspace.

## Reproducible checks

```sh
node scripts/bliss-open-page-ui.test.mjs
BLISS_APPLICATION_ORIGIN=https://app.alphacreativecontent.com node scripts/build-vercel-portal.mjs
dotnet build BlissBotChapel.sln -c Release
dotnet test Bliss.Tests/bin/Release/net10.0/Bliss.Tests.dll --filter 'FullyQualifiedName~PublicAdvertiserRegistrationGateTests|FullyQualifiedName~AppDomainRouteTests|FullyQualifiedName~RestrictedPreviewGateContractTests'
node --test scripts/account-login.test.cjs scripts/placement-offers-ui.test.mjs scripts/creator-registration-preview-smoke.cjs
git diff --check
```

The shell contract also runs in existing portal-build CI. Release-pipeline tests verify exact assets serve, anonymous account/operator APIs remain 401, internal routes remain 503, and wrong-method/descendant asset requests stay denied.

## Browser evidence and limitations

Local browser validation uses the actual application in Development, with no production credentials or configured business database. It verifies all 23 documents at 1440×1000 and 390×844, with no horizontal overflow or hidden-state leaks. It checks keyboard skip/focus, repeated mobile-menu toggling and navigation, and reduced motion on all documents. No form is submitted, no external account is created, and no campaign/payment action is run.

Axe initially found a timestamp contrast issue and an unlabeled file picker; both were fixed and rechecked. The 23 rendered shells then had zero reported violations. Some contrast checks are marked incomplete (including decorative glyphs and disabled controls), so this is not full accessibility certification.

The local internal console may show Development-only operator UI and a database-unavailable message. This is not evidence of production access or a functioning staff workflow. Signed-in, pending, approved and reviewer acceptance still requires owner-provided test identities in the hosted application. No hosted UI change has been deployed.

Uncommitted screenshots and reports live in the session evidence directory `agm571-evidence/ui-after/`, including desktop/mobile contact sheets, per-page captures, layout results, accessibility results, interaction evidence and `ui-gate.trx`.
