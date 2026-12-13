# Linking a customer's budget to a verified opportunity (staff procedure, AGM-015 T02)

Customers state budgets on their own saved campaigns (draft, `UNVERIFIED` opportunities) from the advertiser
dashboard. Quotes are written against separate `VERIFIED` opportunities. A staff member links one exact customer
statement to one verified opportunity of the same advertiser, so the Commercial Desk can check that opportunity's
quotes against the customer's budget.

Linking promotes nothing. The draft stays `DRAFT/UNVERIFIED`. No quote, order, payment or benchmark status changes, and
quote issuance stays as configured.

## Requirements
- The installed budget table (`commercial.customer_budget_statements`).
- Staff access through **one** of these lanes:
  - **Commercial review lane (least privilege, recommended).** Set two things on the bliss-bot service:
    - `Runtime:CommercialReview:StaffAccessEnabled=true` (Railway variable
      `Runtime__CommercialReview__StaffAccessEnabled=true`); the default is off.
    - This lane's own allowlist, `Runtime:CommercialReview:ApprovedSubjects` (Railway variables
      `Runtime__CommercialReview__ApprovedSubjects__0=<staff subject>`, `__1`, …). It fails closed: with the switch on
      and no listed subject, nothing opens. It never reads or extends any other approved-subject list.

    It also needs the existing `Authentication:Enabled=true` and `Authentication:SupabaseEnabled=true`. A listed subject
    must also carry an issuer-assigned staff role from the Alpha identity provider:
    - Any staff role (`bliss.operator`, `bliss.reviewer`, `bliss.admin`) may use the review GET and the Commercial Desk
      **preview**.
    - Only `bliss.operator` or `bliss.admin` may **link or unlink**.
    - An identity carrying any advertiser or creator scope or marker is refused, even if it also has a staff role.
    - This lane opens only those three paths and the preview. It never opens quote issuance, offers, payments,
      creative preparation or any other staff function, and it changes no approved-subject list.
  - **Pre-existing approved-staff lane.** The subject is in `Authentication:ApprovedTestSubjects` and
    `Authentication:ApprovedRegistrationOperatorSubjects`, with `Authentication:StaffCreativeReadinessRequested` and
    `Authentication:StaffCreativePreparationRequested` both true. This lane is unchanged.

The service redeploys when a variable changes. Turning the switch off closes the lane again; no data changes either way.

## Procedure
Use the browser console of a signed-in staff tab on the Bliss app. The CSRF token comes from the staff session itself;
never paste credentials.

1. **Review.** Run
   `await (await fetch('/api/internal/customer-budget-links?advertiserId=<ADVERTISER_ID>', {credentials:'same-origin'})).json()`.
   It lists the advertiser's recent statements (amount in minor units, currency, market, source campaign) and its
   VERIFIED, ACTIVE opportunities. For each opportunity it shows the latest link decision and its re-validated
   `linkState`.
2. **Link** the statement you reviewed, repeating its exact amount, currency and market:
   ```js
   const s = await (await fetch('/api/auth/session', {credentials:'same-origin'})).json();
   await (await fetch('/api/internal/customer-budget-links', {method:'POST', credentials:'same-origin',
     headers:{'Content-Type':'application/json','X-CSRF-TOKEN':s.csrfToken},
     body: JSON.stringify({statementId:'<STATEMENT_ID>', targetOpportunityId:'<VERIFIED_OPPORTUNITY_ID>',
       expectedAmountMinor:<AMOUNT_MINOR>, expectedCurrency:'<CUR>', expectedMarketCountry:'<CC>',
       budgetReviewed:true, idempotencyKey:crypto.randomUUID()})})).json();
   ```
3. **Unlink**, if needed: `POST /api/internal/customer-budget-links/unlink` with
   `{targetOpportunityId, linkId, rationale, idempotencyKey}`. A rationale is required.

## Refusals (nothing is written)
- `BUDGET_REVIEW_REQUIRED` or `LINK_SCOPE_REQUIRED`: a required review flag or ID is missing.
- `STATEMENT_NOT_FOUND`: no statement has that ID.
- `STATEMENT_CHANGED`: the amount, currency or market differs from the stored statement.
- `STATEMENT_SUPERSEDED`: the customer has stated a newer budget for that campaign; review the newer one.
- `TARGET_OPPORTUNITY_NOT_FOUND`: the opportunity doesn't exist or belongs to another advertiser.
- `TARGET_OPPORTUNITY_NOT_VERIFIED_ACTIVE`: the opportunity isn't verified and active.
- `TARGET_IS_STATEMENT_SCOPE`: the target is the statement's own campaign opportunity.
- `MARKET_MISMATCH`: the target's recorded market differs from the statement's market.
- `CUSTOMER_CONSENT_NOT_CURRENT`: the customer's membership is no longer active with its original consent.
- `IDEMPOTENCY_KEY_REUSED`: the key was already used for a different decision.

## Read-time states
Every read re-validates the link. Only `CURRENT` makes the linked statement the budget. The desk preview shows the
state as `customerBudgetLink`, and the review page shows it as `linkState`.

| State | Meaning |
| --- | --- |
| `CURRENT` | The pinned statement is used as the budget. |
| `REVIEW_REQUIRED_CUSTOMER_CONSENT` | The customer's membership or original consent is no longer current. |
| `REVIEW_REQUIRED_TARGET_NOT_ELIGIBLE` | The target is no longer VERIFIED and ACTIVE, or its market changed. |
| `REVIEW_REQUIRED_NEWER_STATEMENT` | The customer stated a newer budget. Link the newer statement after review. |
| `REVIEW_REQUIRED_PIN_MISMATCH` | The stored facts no longer match the pin. |

In every `REVIEW_REQUIRED_*` state the budget is withheld (`NOT_EVALUATED`) and no record changes. A link decision
newer than any direct statement on the opportunity never falls back to an older statement it had superseded. Links
are append-only audit events (`WeddingPlannerAuditEvents`, action `CUSTOMER_BUDGET_LINK`). The customer subject is
stored only as a digest.
