// Issue #891: the owner-run guarded path for ONLY the custom-quote schema migration reuses the reviewed recovery
// receipt validation (off-host custody, isolated restore, six-hour freshness, archive digest, owner attestation) and
// never runs a broad migration.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = path => readFileSync(path, 'utf8');
const owner = read('scripts/custom-quote-guarded-incremental.ps1');
const reference = read('scripts/gemini-engineering-guarded-incremental.ps1');
const app = read('Bliss.Api/Program.cs');
const command = read('Bliss.Api/Runtime/MigrationCommand.cs');
const runner = read('Bliss.Api/Runtime/CustomQuoteIncrementalMigration.cs');

for (const exact of [
  'BLISS_CUSTOM_QUOTE_RECOVERY_MANIFEST_SHA256',
  'BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST',
  'BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME',
  'BLISS-CUSTOM-QUOTE-CURRENT-RECOVERY-VERIFIED',
  "alpha-bliss-pg18-recovery/v1",
  'isolatedRestorePublicTableCount',
  'offhostRemoteChecksum',
  'Get-FileHash -LiteralPath $archivePath -Algorithm SHA256',
  '2026-11-21T07:07:25Z',
  'Get-Command railway.cmd',
  'set -euo pipefail',
  'exec /usr/local/bin/bliss-railway-entrypoint --migrate --custom-quote-incremental',
  'CUSTOM_QUOTE_SCHEMA=COMMITTED_READBACK_UNAVAILABLE',
  'CUSTOM_QUOTE_UNRELATED_PENDING_MIGRATIONS=UNCHANGED',
  'CUSTOM_QUOTE_ISSUANCE_AND_PAYMENTS=UNCHANGED_DISABLED'
]) assert.ok(owner.includes(exact), 'owner script requires ' + exact);

assert.match(owner, /\$captured -lt \$now\.AddHours\(-6\)/);
assert.match(owner, /\$raw = @\(& \$railway\.Source ssh -p \$project -s bliss-bot -e production -- bash -c \$runner 2>&1\)/);
assert.doesNotMatch(owner, /gemini/i);
// Exactly one remote command, and it is the one-migration mode: never a bare --migrate or another mode.
assert.equal((owner.match(/bliss-railway-entrypoint/g) || []).length, 1);
assert.doesNotMatch(owner, /--migrate\s*$/m);
for (const other of ['--gemini-engineering-incremental', '--creator-industry-incremental', '--task4-creator-incremental', '--initial-install-empty-hosted-db'])
  assert.ok(!owner.includes(other), 'owner script must not invoke ' + other);

// Same recovery validation as the reviewed reference script (only the marker prefix, flag, variable and phrase differ).
const normalize = text => text.replace(/\r\n/g, '\n')
  .replace(/GEMINI_ENGINEERING_SCHEMA_MIGRATION|CUSTOM_QUOTE_SCHEMA_MIGRATION/g, 'X_MIGRATION')
  .replace(/GEMINI_ENGINEERING_|CUSTOM_QUOTE_/g, 'X_')
  .replace(/BLISS-GEMINI-CURRENT-RECOVERY-VERIFIED|BLISS-CUSTOM-QUOTE-CURRENT-RECOVERY-VERIFIED/g, 'X_ACK')
  .replace(/BLISS_GEMINI_RECOVERY_MANIFEST_SHA256|BLISS_CUSTOM_QUOTE_RECOVERY_MANIFEST_SHA256/g, 'X_RECOVERY')
  .split('\n');
const validation = lines => lines.slice(lines.findIndex(l => l.includes('$ErrorActionPreference = ')), lines.findIndex(l => l.includes('$remote = @')));
assert.deepEqual(validation(normalize(owner)), validation(normalize(reference)));

// The application side: exact two-argument mode, restricted-preview exception, own recovery variable, receipt lines.
assert.ok(command.includes('"--custom-quote-incremental"'));
assert.ok(app.includes('BLISS_CUSTOM_QUOTE_RECOVERY_MANIFEST_SHA256'));
assert.ok(app.includes('&& !customQuoteIncremental && !customQuoteRollback'));
assert.ok(app.includes('"=COMMITTED_READBACK_UNAVAILABLE"'));
assert.ok(runner.includes('LOCK TABLE public.\\"__EFMigrationsHistory\\" IN SHARE ROW EXCLUSIVE MODE'));
assert.ok(!runner.includes('IMigrator'), 'the runner never uses the EF migrator');
console.log('custom-quote guarded migration contract: PASS');
// The CreatorIndustryEvidence guarded path is pinned by its own contract; run it from the step CI already executes.
await import('./creator-industry-guarded-migration-contract.test.mjs');
