// AGM-015 T01: the owner-run guarded path for ONLY the one-row economics reference installer (#915) requires a completed,
// read-back Railway volume backup of the Bliss Postgres service (fresh, retained <= 30 days, cost-bounded <= USD 0.10),
// an owner attestation, the pinned production identity, and runs exactly one remote mode.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const owner = readFileSync('scripts/economics-reference-guarded-install.ps1', 'utf8');
const app = readFileSync('Bliss.Api/Program.cs', 'utf8');
const command = readFileSync('Bliss.Api/Runtime/MigrationCommand.cs', 'utf8');
const installer = readFileSync('Bliss.Api/Runtime/EconomicsReferenceMarketInstaller.cs', 'utf8');

for (const exact of [
  "'alpha-bliss-railway-volume-backup/v1'",
  "$postgres = '6aa78407-1632-48c9-8ea4-0289a7d36a5b'",
  "$project = 'fb33c1b7-03fb-42c8-89b1-081951a738fd'",
  "$envId = 'b67a9836-36bf-4083-93f7-00c867b13f39'",
  '$m.serviceId -cne $postgres',
  '$m.backupListedAfterCreation -ne $true',
  '$m.ownerConfirmedExistingProPlan -ne $true',
  '[double]$m.maxAdditionalStorageCostUsd -gt 0.10',
  '$created -lt $now.AddHours(-6)',
  '$retainUntil -gt $created.AddDays(30)',
  '$listed -lt $created',
  "if ($worstCase -gt 0.10) { throw 'ECONOMICS_REFERENCE_MARKET=REFUSED_BACKUP_COST_BOUND' }",
  'BLISS-ECONOMICS-REFERENCE-BACKUP-VERIFIED',
  'Get-FileHash -LiteralPath $ReceiptPath -Algorithm SHA256',
  'Get-Command railway.cmd',
  'set -euo pipefail',
  '[ "$ASPNETCORE_ENVIRONMENT" != "Production" ]',
  '[ "$BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME" = "bliss" ] || exit 2',
  'export BLISS_ECONOMICS_REFERENCE_RECOVERY_MANIFEST_SHA256=__RECOVERY_DIGEST__',
  'exec /usr/local/bin/bliss-railway-entrypoint --migrate --economics-reference-market',
  'ECONOMICS_REFERENCE_MARKET=COMMITTED_READBACK_UNAVAILABLE',
]) assert.ok(owner.includes(exact), 'owner script requires ' + exact);

assert.match(owner, /\$raw = @\(& \$railway\.Source ssh -p \$project -s bliss-bot -e production -- bash -c \$runner 2>&1\)/);
// Exactly one remote command, the one-row mode; never a bare --migrate or another installer.
assert.equal((owner.match(/bliss-railway-entrypoint/g) || []).length, 1);
assert.doesNotMatch(owner, /--migrate\s*$/m);
for (const other of ['--custom-quote-incremental', '--gemini-engineering-incremental', '--creator-industry-incremental',
  '--task4-creator-incremental', '--initial-install-empty-hosted-db', '--custom-quote-incremental-rollback'])
  assert.ok(!owner.includes(other), 'owner script must not invoke ' + other);
// Raw SSH output is never printed: only the fixed allowlist of markers.
assert.doesNotMatch(owner, /Write-Output \$raw|\$raw \| Write-Output/);

// The application side it targets.
assert.ok(command.includes('"--economics-reference-market"'));
assert.ok(app.includes('BLISS_ECONOMICS_REFERENCE_RECOVERY_MANIFEST_SHA256'));
assert.ok(app.includes('&& !economicsReferenceMarket)'));
assert.ok(installer.includes('MarketCode = "PH-TANGUB-CITY"') && installer.includes('CurrencyCode = "PHP"'));
assert.ok(!installer.includes('Migrate('), 'the installer never uses the EF migrator');
console.log('economics reference guarded install contract: PASS');
