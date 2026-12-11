# Country-native public pricing correction

Owner policy: [issue #891](https://github.com/Coxskull/Bliss_Bot_Chapel/issues/891), activated 2026-12-11 after bounded advertiser acceptance. New services require a customized proposal based on country, market evidence, preferred currency, customer budget, objectives and scope. No universal price, minimum, fixed tier or exchange-rate-only pricing applies. Missing evidence requires information, not invented prices.

## Public-removal scope

Current homepage and app widget prompts, illustration next steps, services/SEO, EN/ES/RO inquiry pages, dashboard and workspace guidance now request customized proposals. New links use `service=custom`; old `service=starter` links still open the free inquiry but prefill customized policy. Existing market/currency validation and explicit contact/marketing choices are unchanged. Countries outside the supported inquiry market list use Contact for market review; this does not claim worldwide inventory or new backend market support.

Guided pricing reads the published country-native policy instead of a universal numeric catalog amount. A stale fixed-price catalog fails closed. The existing Edge function's canonical AI instructions no longer advertise the old amount; monetary model responses, including that amount, are withheld while verified usage still settles. Ordinary explanatory AI, consent, budgets and provider gates remain intact. Deploying this source requires owner-controlled Edge and website releases; no paid acceptance call is needed for this policy change.

Frontend new legacy offer acceptance and staff offer/checkout issuance are retired. Existing accepted-order readback, historical exact-amount/currency validation, acceptance downloads, refund/support and fulfillment evidence remain. Historical accounting fixtures, scripts and genuine accepted contracts are not rewritten. Original blueprint figures in the staff historical model are retained, not advertised as current prices.

## Backend coordination and live-link limits

Claude owns the separate backend retirement gate and individualized quote/payment architecture. Frontend removal alone cannot prevent direct calls to old APIs. Release must include the reviewed server gate before claiming no new legacy issuance. Quote-specific checkout remains unavailable until exact quote/customer/order/version/amount/currency/expiry and provider receipt integrity are verified.

The old reusable Stripe link is referenced in legacy backend receipt/readback code. No Stripe object is deleted or deactivated here. Previously distributed links may remain reachable externally, even after new issuance is blocked; owners must reconcile genuine prior orders before any separate safe retirement. This change does not prove external link deactivation or make a charge.

## Validation and release

Run `node --test scripts/country-native-public-pricing.test.mjs`, current Ask Alpha routing/offline receipt tests, public portal build, and adjacent historical order/save/cost checks. Browser checks must cover desktop/mobile public pages, customized and legacy inquiry URLs, country/currency prefill, explicit consent, guided pricing, and accepted-order versus unaccepted-offer readback with synthetic responses only. CI, independent review and owner-controlled deployment are required. No Factory merge/deploy, customer writes, live payment, outreach, new infrastructure, spend or STOP change.

Local evidence: 46 pricing/routing/offline/historical order, ledger-view and acceptance-record tests and 15 focused Gemini provider tests passed. Real Chromium checks at 1440 and 390 px covered EN/ES/RO public pages, guided country pricing, three market/currency prefills, legacy and unknown-market URLs, retired acceptance versus historical accepted-order readback, and disabled staff issuance. The real inquiry form rejected unchecked contact consent and mismatched currency, then preserved the exact customer budget and marketing choice in one synthetic receipt. Browser sessions were closed. No hosted pricing release or real provider/payment acceptance is claimed.
