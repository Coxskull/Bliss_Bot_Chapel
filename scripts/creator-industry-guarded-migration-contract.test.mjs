// The owner-run guarded path for ONLY the reviewed CreatorIndustryEvidence remediation reuses the reviewed recovery
// receipt validation (off-host custody, isolated restore, six-hour freshness, archive digest, owner attestation) and
// never runs a broad migration or the legacy --creator-industry-incremental mode.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = path => readFileSync(path, 'utf8');
const owner = read('scripts/creator-industry-guarded-incremental.ps1');
const reference = read('scripts/gemini-engineering-guarded-incremental.ps1');
const app = read('Bliss.Api/Program.cs');
const command = read('Bliss.Api/Runtime/MigrationCommand.cs');
const runner = read('Bliss.Api/Runtime/CreatorIndustryReviewedMigration.cs');

for (const exact of [
  'BLISS_CREATOR_INDUSTRY_RECOVERY_MANIFEST_SHA256',
  'BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST',
  'BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME',
  'BLISS-CREATOR-INDUSTRY-CURRENT-RECOVERY-VERIFIED',
  'alpha-bliss-pg18-recovery/v1',
  'isolatedRestorePublicTableCount',
  'offhostRemoteChecksum',
  'Get-FileHash -LiteralPath $archivePath -Algorithm SHA256',
  'Get-Command railway.cmd',
  'set -euo pipefail',
  'exec /usr/local/bin/bliss-railway-entrypoint --migrate --creator-industry-reviewed',
  'CREATOR_INDUSTRY_REVIEWED_SCHEMA=COMMITTED_READBACK_UNAVAILABLE',
  'CREATOR_INDUSTRY_REVIEWED_SCHEMA=ALREADY_PRESENT_VERIFIED',
  'CREATOR_INDUSTRY_REVIEWED_DATA_BACKFILL=NONE'
]) assert.ok(owner.includes(exact), 'owner script requires ' + exact);

assert.match(owner, /\$captured -lt \$now\.AddHours\(-6\)/);
assert.match(owner, /\$raw = @\(& \$railway\.Source ssh -p \$project -s bliss-bot -e production -- bash -c \$runner 2>&1\)/);
assert.doesNotMatch(owner, /gemini|custom.quote/i);
// Exactly one remote command, and it is the reviewed one-migration mode: never a bare --migrate, rollback or another mode.
assert.equal((owner.match(/bliss-railway-entrypoint/g) || []).length, 1);
assert.doesNotMatch(owner, /--migrate\s*$/m);
for (const other of ['--creator-industry-reviewed-rollback', '--creator-industry-incremental', '--custom-quote-incremental',
  '--gemini-engineering-incremental', '--task4-creator-incremental', '--initial-install-empty-hosted-db'])
  assert.ok(!owner.includes(other + "\n") && !owner.includes(other + "'") && !owner.includes(other + ' '), 'owner script must not invoke ' + other);

// Same recovery validation as the reviewed reference script (only the marker prefix, flag, variable and phrase differ).
const normalize = text => text.replace(/\r\n/g, '\n')
  .replace(/GEMINI_ENGINEERING_SCHEMA_MIGRATION|CREATOR_INDUSTRY_REVIEWED_SCHEMA_MIGRATION/g, 'X_MIGRATION')
  .replace(/GEMINI_ENGINEERING_|CREATOR_INDUSTRY_REVIEWED_/g, 'X_')
  .replace(/BLISS-GEMINI-CURRENT-RECOVERY-VERIFIED|BLISS-CREATOR-INDUSTRY-CURRENT-RECOVERY-VERIFIED/g, 'X_ACK')
  .replace(/BLISS_GEMINI_RECOVERY_MANIFEST_SHA256|BLISS_CREATOR_INDUSTRY_RECOVERY_MANIFEST_SHA256/g, 'X_RECOVERY')
  .split('\n');
const validation = lines => lines.slice(lines.findIndex(l => l.includes('$ErrorActionPreference = ')), lines.findIndex(l => l.includes('$remote = @')));
assert.deepEqual(validation(normalize(owner)), validation(normalize(reference)));

// The application side: exact two-argument mode, restricted-preview exception, own recovery variable, receipt lines.
assert.ok(command.includes('"--creator-industry-reviewed"'));
assert.ok(app.includes('BLISS_CREATOR_INDUSTRY_RECOVERY_MANIFEST_SHA256'));
assert.ok(app.includes('&& !industryReviewed && !industryReviewedRollback'));
assert.ok(app.includes('"CREATOR_INDUSTRY_REVIEWED_SCHEMA"'));
assert.ok(runner.includes('LOCK TABLE public.\\"__EFMigrationsHistory\\" IN SHARE ROW EXCLUSIVE MODE'));
assert.ok(!runner.includes('IMigrator'), 'the runner never uses the EF migrator');
console.log('creator-industry guarded migration contract: PASS');
