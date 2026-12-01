# Starter private delivery — proposed operator acceptance procedure

2026-12-01. This procedure is proposed for review; it does not enable custody, authorize deletion, record a payment or establish a new retention policy. Reuse the existing isolated Bliss environment and existing storage only. No new subscriptions.

## Hosted acceptance
- Confirm the environment is isolated from production accounts, live Stripe, creator outreach and paid provider calls. Confirm existing persistent test storage and authorized operator and fictional tenant identities. If unavailable, stop hosted acceptance rather than substitute the production database.
- Enable custody only in the isolated acceptance environment after its configuration is verified. Run scripts/check-starter-custody-readiness.sh as the existing unprivileged application user inside that container. The script reads only mount, directory mode, owner and available space; it writes nothing. A PASS is a minimum one-file preflight, not full-package capacity or functional acceptance.
- Use one fictional accepted and reconciled order with a complete approved brief. Use the existing signed synthetic test receipt mechanisms only; never create a real payment or mark a real unpaid order paid.
- Record six distinct manifest entries: two PNGs, one MP4 and three UTF-8 TXT files. Compare original and retrieved SHA-256 digests, ensure identical retries do not allocate additional copies, and verify altered hash, unapproved revision, wrong tenant, anonymous and operator-role violations are denied. Do not log private files, filenames containing customer information, credentials or payment identifiers.
- Restart the isolated container and verify the same hashes and access denial. Restore an authorized test backup to isolated storage and verify the same hashes. A successful restart alone is not a backup test. Record bounded receipt identifiers and aggregate outcomes.
- Keep the production flag unset until these results and the retention procedure are accepted. Existing approved manual private delivery is the fallback.

## Proposed retention operating process (owner/privacy review required)
- For each authorized order, maintain a private minimal register with offer/evidence identifiers, custody purpose, responsible operator, applicable policy version, approved review/expiry date, hold status, access decision and backup expiry status. Never place media or personal details in the register or engineering issue.
- At the review date, assess fulfillment, current customer access needs, legal obligations and legal holds. A privacy request enters the existing verified rights-request process; do not treat a request alone as deletion authorization. Restrict access when appropriate under the approved policy.
- A deletion decision must identify exact authorized scope, current manifest/revision dependencies, legal holds, backup copies and audit evidence that must be preserved. Require explicit authorized review. No automated deletion, recursive cleanup or production data changes are authorized by this document.
- Track the authorized outcome and backup expiry/restore handling without retaining the deleted media in an audit record. If scope or authority is uncertain, hold the decision for privacy review and use the existing manual delivery route.
- Keep the existing 128 MiB custody cap, 100 MiB reserve and per-file limits. Never use a storage increase as an implicit retention decision.

No fixed retention duration is proposed: applicable customer terms, legal obligations and privacy review must establish it. This document is not evidence of successful hosted acceptance.
