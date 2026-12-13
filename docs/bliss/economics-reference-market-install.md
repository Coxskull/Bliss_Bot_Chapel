# Economics reference market: guarded one-row install (AGM-015 T01)

This adds exactly one reference row to production Bliss, the Tangub City market (`PH` / `PHP` / `PH-TANGUB-CITY`, fixed id `a1fa0215-ec01-4000-8000-0000000000a1`). Without it, no research run can be queued for the captured Tangub tariff. The row is not a benchmark, price or fixture.

## Preconditions (owner-gated, #575)
1. The owner has confirmed an existing **Pro** Railway plan and **retention of at most 30 days** for the manual backup. Total added storage cost must be **≤ USD 0.10**.
2. **One manual volume backup** of the Bliss Postgres service (`6aa78407-1632-48c9-8ea4-0289a7d36a5b`) has completed and been **read back in the backup list**.
3. Bliss main contains #915 and its deployment is SUCCESS.

## Backup receipt
Save it on the owner's machine as `bliss-pg18-<label>.volume-backup.json`. It holds no credentials or customer data.

```json
{
  "schema": "alpha-bliss-railway-volume-backup/v1",
  "projectId": "fb33c1b7-03fb-42c8-89b1-081951a738fd",
  "environmentId": "b67a9836-36bf-4083-93f7-00c867b13f39",
  "serviceId": "6aa78407-1632-48c9-8ea4-0289a7d36a5b",
  "backupId": "<id from the backup list>",
  "createdAtUtc": "<backup creation time, ISO 8601 UTC>",
  "listedAtUtc": "<time the backup was read back in the list, ISO 8601 UTC>",
  "backupListedAfterCreation": true,
  "retainUntilUtc": "<expiry or committed deletion time, at most createdAtUtc + 30 days>",
  "volumeUsedBytesAtBackup": 190267392,
  "ownerConfirmedExistingProPlan": true,
  "maxAdditionalStorageCostUsd": 0.10
}
```

The wrapper refuses the receipt if any of these fail:
- the service is wrong;
- the backup is older than 6 hours;
- it wasn't read back after creation;
- retention exceeds 30 days;
- the cost cap is above USD 0.10;
- the worst-case cost (whole used volume × USD 0.15 per GB-month × retention months) exceeds USD 0.10.

## Run (owner machine, Railway CLI logged in)
```powershell
pwsh -File scripts/economics-reference-guarded-install.ps1 -ReceiptPath .\bliss-pg18-<label>.volume-backup.json
```
The wrapper asks for the attestation `BLISS-ECONOMICS-REFERENCE-BACKUP-VERIFIED`. It then runs, over the existing SSH bridge, exactly `--migrate --economics-reference-market` with `BLISS_ECONOMICS_REFERENCE_RECOVERY_MANIFEST_SHA256` set to the receipt's SHA-256.

Expect `ECONOMICS_REFERENCE_MARKET=PASS`, or `ALREADY_PRESENT_VERIFIED` on a re-run, followed by `ECONOMICS_REFERENCE_INSTALL=PASS` and the receipt digest. Any other result changes nothing.

## Verify
With a staff session, `GET /api/economics/markets` should list exactly the one row above.

## Rollback
While nothing references it, delete the row by id. Restore from the volume backup only if broader damage is found.
