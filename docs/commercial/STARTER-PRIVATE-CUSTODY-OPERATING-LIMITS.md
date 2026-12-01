# Starter package private file custody — initial operating limits

2026-12-01. Reuses the existing production Bliss /data persistent volume (configured 500 MB). No storage purchase or new service. Railway service disk metric was about 0.0446 GB; this is not direct mounted free-space evidence.

- Default OFF: BLISS_STARTER_PACKAGE_FILE_CUSTODY remains unset until authenticated acceptance and retention are verified.
- Private package data allocation: at most 128 MiB, reserving at least 100 MiB free for shared runtime data. Writes check mounted filesystem availability, reject unexpected directory entries/symlinks, and serialize with an exclusive lock. An idempotent read of an existing verified copy does not allocate more space.
- One package has at most two PNGs and an MP4, each <=8 MiB, plus three UTF-8 TXT files <=128 KiB each. Original and one revised package may coexist. Do not infer unlimited order capacity.
- Confirm actual /data mount ownership, free space, lock behavior and private tenant isolation in the hosted environment using fictional accepted/reconciled fixtures only. Do not create fake paid orders in production. Do not expose customer files in logs, CI artifacts or public web directories.
- Customer file retention, lawful deletion requests, backup/restore coverage, expired copy access and audit evidence preservation require an approved procedure consistent with existing privacy policy. No automatic deletion or undocumented retention duration is introduced here. When quota is exhausted, stop uploads and use approved manual private delivery until an authorized retention review or storage change.
- This is a bounded private copy feature for an already reported handoff, not an automated commercial delivery or current live Stripe confirmation.
