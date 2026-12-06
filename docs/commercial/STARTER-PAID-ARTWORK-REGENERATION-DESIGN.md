# Starter paid artwork: bounded regeneration after a recorded rejection

Status: **implemented, not activated** (AGM-019 Task 5). Code paths: `PaidStarterCorrectionPlan` (plan and tally),
`PaidStarterReservation.ReserveRetry`, `PaidStarterExecution.Parse`/`ProviderInput` (round 1), and
`PaidStarterArtworkReview.FindRetry`/`FindRun`/`Approved`/`RetryStillBound`, plus the staff action `RESERVE_PAID_STARTER_RETRY`.
Every retry needs the operator's explicit per-retry budget approval and the original's billing reconciled. Execution still
requires the existing separately pinned dispatch run, so nothing is generated or charged by this code alone.
AGM-MCIOI-013 #02/#03; blueprint ACA-6 ("rejected work teaches QA").

## Problem

A paid Starter order has two image outputs (`static_or_carousel_creative_1`, `_2`). Each gets exactly one paid
generation: `PaidStarterReservation.Key(offer, reconciliation, output)` is a unique idempotency key. When staff
QA records REVISE or FAIL (now with ACA-6 rejection reasons, #759), there is no way to try again. Staff can
upload a replacement PNG manually, but:

- the rejection reasons are not used to improve the next attempt;
- the Treatment C video needs one PASS square 1024² generated artwork, so if both outputs fail the video
  cannot be produced from the Factory.

## Proposal: at most one retry per output, only on a recorded rejection

1. **Eligibility.** The output's latest QA is REVISE or FAIL, carries 1–6 ACA-6 reasons, and the original run is
   `SUCCEEDED_PENDING_REVIEW`. No retry after PASS, none without reasons, none after a retry already exists.
2. **Key.** The retry uses a separate key `Key(offer, reconciliation, output) + ":retry-1"`. The original run and
   its QA record stay immutable. Exactly one retry key exists per output. With two outputs that is at most two
   originals plus two individually approved retries: **four paid image generations per order at most**.
3. **Spend.** The retry goes through the existing reservation path unchanged: `operatorBudgetApproved=true` for
   this exact retry, current consent and grant, `ControlledAi` daily and total caps, and the reservation recorded
   before dispatch. No cap is raised, and no automatic retry is made on provider error.
4. **Prompt.** It uses the same approved brief and recipe. The only addition is a fixed, code-owned correction
   line per recorded reason, for example `FLAT_LIGHTING` becomes "use directional key light with visible contrast",
   and `GEOGRAPHIC_AUTHENTICITY=FAIL` repeats the brief's market and culture constraints. Staff free text never
   enters the prompt. The added text is part of the run's input digest, so the retry is auditable.
5. **QA.** The retry gets its own immutable QA with the same four gates (Geographic authenticity included) and
   reasons. Package, video and delivery selection use the retry only if it PASSes. Otherwise manual upload remains.
6. **Learning.** Each rejected original and its reasons stay stored as rejected work (`PositiveReference=false`).
   A read-only staff tally of reasons per niche and market is the first quality-intelligence report.

## What changes in code (when approved)

- `PaidStarterReservation`: a retry key and an eligibility check against `PaidStarterArtworkReview.Read`.
- `PaidStarterArtworkReview.Find` and package source selection: prefer a PASSed retry, else the PASSed original.
  Every current call site resolves "the approved run for this output" through one helper.
- `PaidStarterExecution`: a correction-line map keyed by the 16 codes plus the geography gate, held in source.
- Tests: no retry without reasons, after PASS, or as a second retry; caps and consent still enforced; original
  records unchanged; video and package pick only a PASSed run.

## Cost bound

At most one additional image reservation per output, at the configured `ImageReservationUsd`, and only after
explicit operator budget approval for that specific retry. Two outputs make at most two retries per order, so an
order has at most four paid image generations in total (two originals and two retries). Nothing here is activated.
