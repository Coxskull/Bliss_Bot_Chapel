# ALPHA GLOBAL MEDIA — existing Bliss Railway PostgreSQL 18 only.
# AGM-015 T01: run ONLY the one-row economics reference installer (Tangub City, PH, PHP; Bliss #915) after the
# owner-authorized manual Railway volume backup of the Bliss Postgres service is COMPLETED and read back
# (#575-7659489235 / 7660312058: existing Pro plan, retention <= 30 days, added storage cost <= USD 0.10).
# No EF migrator, no other migration, no benchmark or price data, no signup, payment or Factory STOP change.
# Never disclose credentials, connection strings or raw SSH output.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string] $ReceiptPath)
$ErrorActionPreference = 'Stop'
$project = 'fb33c1b7-03fb-42c8-89b1-081951a738fd'
$envId = 'b67a9836-36bf-4083-93f7-00c867b13f39'
$postgres = '6aa78407-1632-48c9-8ea4-0289a7d36a5b'
$application = '8b22ff53-ccf5-4341-a473-ff146ca497f1'
# Receipt of the completed manual volume backup, written by whoever took it from the Railway backup list read-back
# (backup id, creation time, size, expiry). Only the receipt's SHA-256 leaves this machine.
if (-not (Test-Path -LiteralPath $ReceiptPath -PathType Leaf) -or
    (Split-Path -Leaf $ReceiptPath) -cnotmatch '^bliss-pg18-[a-zA-Z0-9-]+\.volume-backup\.json$') {
    throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_VOLUME_BACKUP_RECEIPT_FILE_REQUIRED'
}
try { $m = Get-Content -LiteralPath $ReceiptPath -Raw | ConvertFrom-Json }
catch { throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_BAD_VOLUME_BACKUP_RECEIPT' }
if ($m.schema -cne 'alpha-bliss-railway-volume-backup/v1' -or
    $m.projectId -cne $project -or $m.environmentId -cne $envId -or $m.serviceId -cne $postgres -or
    [string]::IsNullOrWhiteSpace([string]$m.backupId) -or ([string]$m.backupId) -cnotmatch '^[A-Za-z0-9_-]{6,128}$' -or
    $m.backupListedAfterCreation -ne $true -or
    $m.ownerConfirmedExistingProPlan -ne $true -or
    [double]$m.maxAdditionalStorageCostUsd -gt 0.10 -or [double]$m.maxAdditionalStorageCostUsd -le 0 -or
    [long]$m.volumeUsedBytesAtBackup -le 0 -or [long]$m.volumeUsedBytesAtBackup -gt 1073741824) {
    throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_VOLUME_BACKUP_UNVERIFIED'
}
try {
    $created = [DateTimeOffset]::Parse([string]$m.createdAtUtc)
    $listed = [DateTimeOffset]::Parse([string]$m.listedAtUtc)
    $retainUntil = [DateTimeOffset]::Parse([string]$m.retainUntilUtc)
} catch { throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_BAD_BACKUP_TIMESTAMPS' }
$now = [DateTimeOffset]::UtcNow
# Fresh (within six hours, like the existing incrementals), read back after creation, and retained at most 30 days.
if ($created -lt $now.AddHours(-6) -or $created -gt $now.AddMinutes(5) -or
    $listed -lt $created -or $listed -gt $now.AddMinutes(5) -or
    $retainUntil -le $now -or $retainUntil -gt $created.AddDays(30)) {
    throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_STALE_OR_OUT_OF_POLICY_BACKUP'
}
# Bounded cost: the whole used volume, fully diverged, at USD 0.15 per GB-month for the retention period.
$months = ($retainUntil - $created).TotalDays / 30.0
$worstCase = ([double]$m.volumeUsedBytesAtBackup / 1e9) * 0.15 * [Math]::Ceiling($months)
if ($worstCase -gt 0.10) { throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_BACKUP_COST_BOUND' }
$railway = Get-Command railway.cmd -ErrorAction SilentlyContinue
if ($null -eq $railway) { throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_RAILWAY_CLI_REQUIRED' }
& $railway.Source whoami *> $null
if ($LASTEXITCODE -ne 0) { throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_RAILWAY_OWNER_LOGIN_REQUIRED' }
Write-Output 'ECONOMICS_REFERENCE_BACKUP=COMPLETED_RAILWAY_VOLUME_BACKUP_RECEIPT_VERIFIED'
Write-Output 'ECONOMICS_REFERENCE_TARGET=EXISTING_BLISS_PRODUCTION_PG18'
Write-Output 'ECONOMICS_REFERENCE_SIGNUP_PAYMENTS_AND_GLOBAL_STOP=UNCHANGED'
$ack = (Read-Host 'Type BLISS-ECONOMICS-REFERENCE-BACKUP-VERIFIED if the listed backup was completed for the Bliss Postgres volume before this change').Trim()
if ($ack -cne 'BLISS-ECONOMICS-REFERENCE-BACKUP-VERIFIED') {
    throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_OWNER_BACKUP_ATTESTATION'
}
$receiptHash = (Get-FileHash -LiteralPath $ReceiptPath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($receiptHash -cnotmatch '^[0-9a-f]{64}$') { throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_EVIDENCE_DIGEST' }
$remote = @'
set -euo pipefail
if [ "$RAILWAY_PROJECT_ID" != "fb33c1b7-03fb-42c8-89b1-081951a738fd" ] ||
   [ "$RAILWAY_ENVIRONMENT_ID" != "b67a9836-36bf-4083-93f7-00c867b13f39" ] ||
   [ "$RAILWAY_SERVICE_ID" != "8b22ff53-ccf5-4341-a473-ff146ca497f1" ] ||
   [ "$ASPNETCORE_ENVIRONMENT" != "Production" ]; then
    echo "ECONOMICS_REFERENCE_MARKET=REFUSED_REMOTE_IDENTITY_OR_FLAGS"
    exit 2
fi
[ -n "$BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST" ] &&
[ "$BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME" = "bliss" ] || exit 2
export BLISS_ECONOMICS_REFERENCE_RECOVERY_MANIFEST_SHA256=__RECOVERY_DIGEST__
exec /usr/local/bin/bliss-railway-entrypoint --migrate --economics-reference-market
'@
$remote = $remote.Replace('__RECOVERY_DIGEST__', $receiptHash).Replace("`r`n", "`n").Replace("`r", "")
# Same verified Windows PowerShell SSH bridge as the existing incrementals: only the reviewed source is encoded.
$remote64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($remote))
$runner = 'set -o pipefail; printf %s ' + $remote64 + ' | base64 -d | bash'
$raw = @()
$exit = 1
$previousPreference = $ErrorActionPreference
try {
    $ErrorActionPreference = 'Continue'
    $raw = @(& $railway.Source ssh -p $project -s bliss-bot -e production -- bash -c $runner 2>&1)
    $exit = $LASTEXITCODE
} catch {
    $exit = 1
} finally {
    $ErrorActionPreference = $previousPreference
}
$passed = @($raw | Where-Object {
    ([string]$_).Trim() -ceq 'ECONOMICS_REFERENCE_MARKET=PASS' -or
    ([string]$_).Trim() -ceq 'ECONOMICS_REFERENCE_MARKET=ALREADY_PRESENT_VERIFIED'
}).Count
if ($exit -ne 0 -or $passed -ne 1) {
    # Fixed allowlist only: raw SSH/database output can contain private context.
    $safeMarkers = @($raw | ForEach-Object {
        $line = ([string]$_).Trim()
        if ($line -cin @('ECONOMICS_REFERENCE_MARKET=REFUSED_REMOTE_IDENTITY_OR_FLAGS', 'ECONOMICS_REFERENCE_MARKET=REFUSED_OR_NOT_VERIFIED', 'ECONOMICS_REFERENCE_MARKET=PASS', 'ECONOMICS_REFERENCE_MARKET=ALREADY_PRESENT_VERIFIED', 'ECONOMICS_REFERENCE_MARKET=COMMITTED_READBACK_UNAVAILABLE')) { $line }
    } | Select-Object -Unique)
    if ($safeMarkers.Count -gt 0) { $safeMarkers | Write-Output }
    else { Write-Output 'ECONOMICS_REFERENCE_REMOTE_STAGE=TRANSPORT_OR_UNCLASSIFIED' }
    Write-Output ('ECONOMICS_REFERENCE_REMOTE_EXIT=' + [int]$exit)
    throw 'ECONOMICS_REFERENCE_MARKET=NOT_VERIFIED; NOTHING_ELSE_CHANGED'
}
Write-Output 'ECONOMICS_REFERENCE_INSTALL=PASS'
Write-Output ('ECONOMICS_REFERENCE_RECOVERY_RECEIPT_SHA256=' + $receiptHash)
Write-Output 'ECONOMICS_REFERENCE_PENDING_MIGRATIONS=UNCHANGED'
Write-Output 'ECONOMICS_REFERENCE_SIGNUP_PAYMENTS_AND_GLOBAL_STOP=UNCHANGED'
