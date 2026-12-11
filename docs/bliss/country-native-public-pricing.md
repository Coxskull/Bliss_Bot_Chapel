# Country-native public pricing correction

Owner policy: [issue #891](https://github.com/Coxskull/Bliss_Bot_Chapel/issues/891), activated 2026-12-11 after bounded advertiser acceptance. New services require a customized proposal based on country, market evidence, preferred currency, customer budget, objectives and scope. No universal price, minimum, fixed tier or exchange-rate-only pricing applies. Missing evidence requires information, not invented prices.

## Public-removal scope

Current homepage and app widget prompts, illustration next steps, services/SEO, EN/ES/RO inquiry pages, dashboard and workspace guidance now request customized proposals. New links use `service=custom`; old `service=starter` links still open the free inquiry but prefill customized policy. Existing market/currency validation and explicit contact/marketing choices are unchanged. Countries outside the supported inquiry market list use Contact for market review; this does not claim worldwide inventory or new backend market support.

Guided pricing reads the published country-native policy instead of a universal numeric catalog amount. A stale fixed-price catalog fails closed. The existing Edge function's canonical AI instructions no longer advertise the old amount; monetary model responses, including that amount, are withheld while verified usage still settles. Ordinary explanatory AI, consent, budgets and provider gates remain intact. Deploying this source requires owner-controlled Edge and website releases; no paid acceptance call is needed for this policy change.

Frontend new legacy offer acceptance and staff offer/checkout issuance are retired. Existing accepted-order readback, historical exact-amount/currency validation, acceptance downloads, refund/support and fulfillment evidence remain. Historical accounting fixtures, scripts and genuine accepted contracts are not rewritten. Original blueprint figures in the staff historical model are retained, not advertised as current prices.

## Backend coordination and live-link limits

Server-side retirement shipped separately in [#895](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/895) (main `5cf14a8`). `LegacyStarterIssuanceRetired` defaults to true and returns 410 `LEGACY_FIXED_PRICE_RETIRED` only for a NEW staff offer, a NEW customer acceptance or NEW checkout instructions. Existing offers, identical acceptance replays, recovery of already issued instructions, STATUS, receipts, reconciliation and fulfillment are unchanged. This matches the frontend here: only STATUS and the historical package actions are sent. Rollback is the configuration flag. Hosted gate verification belongs to Claude. The individualized quote contract ([#893](https://github.com/Coxskull/Bliss_Bot_Chapel/pull/893)) has no runtime wiring, and quote-specific checkout stays unavailable.

The old reusable Stripe link is still referenced in legacy receipt/readback code. No Stripe object is deleted or deactivated here. Previously distributed links may remain reachable. Owners must reconcile genuine prior orders before any separate safe retirement.

## Release paths (owner-controlled)

1. **Apex website (`alphacreativecontent.com`, Vercel):** built from `main` by `scripts/build-vercel-portal.mjs` with `BLISS_APPLICATION_ORIGIN=https://app.alphacreativecontent.com`. The merge produces a production deployment, which must be READY and aliased to apex/www.
2. **App website and API (`app.alphacreativecontent.com`, Railway):** deploys the merged `main` commit. It serves `frontend/public` and the #895 gate.
3. **Edge `alpha-public-intake`:** not deployed by a merge. Build with `node scripts/ask-alpha-chat-edge-bundle.mjs <empty-dir>`. The bundle uses the v61 baseline, and only `ask-alpha.mjs` differs (sha256 `c669b36f…a6f9503a`). Production v62 (ACTIVE since 2026-12-11T02:02Z) contains main's prior `ask-alpha.mjs`: it still has the old fixed-price fact and the 149-only amount filter. So the Edge release is required before claiming that AI answers are retired. Deploy only that bundle, not the whole directory. No migration, secret or flag change is needed, and no paid acceptance call is required.

Pre-merge readback (2026-12-11): the live apex `services.html` and app `advertiser-dashboard.html` still show the fixed price. This is expected until release.
## Validation and release

Run `node --test scripts/country-native-public-pricing.test.mjs`, current Ask Alpha routing/offline receipt tests, public portal build, and adjacent historical order/save/cost checks. Browser checks must cover desktop/mobile public pages, customized and legacy inquiry URLs, country/currency prefill, explicit consent, guided pricing, and accepted-order versus unaccepted-offer readback with synthetic responses only. CI, independent review and owner-controlled deployment are required. No Factory merge/deploy, customer writes, live payment, outreach, new infrastructure, spend or STOP change.

Local evidence: 46 pricing/routing/offline/historical order, ledger-view and acceptance-record tests and 15 focused Gemini provider tests passed. Real Chromium checks at 1440 and 390 px covered EN/ES/RO public pages, guided country pricing, three market/currency prefills, legacy and unknown-market URLs, retired acceptance versus historical accepted-order readback, and disabled staff issuance. The real inquiry form rejected unchecked contact consent and mismatched currency, then preserved the exact customer budget and marketing choice in one synthetic receipt. Browser sessions were closed. No hosted pricing release or real provider/payment acceptance is claimed.
