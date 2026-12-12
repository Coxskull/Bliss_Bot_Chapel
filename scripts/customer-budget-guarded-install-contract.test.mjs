// AGM-015 T02: the owner-run guarded path for ONLY the customer budget statements table reuses the reviewed recovery
// receipt validation of the custom-quote path unchanged (off-host custody, isolated Docker/WSL restore, six-hour
// freshness, archive digest, owner attestation) and runs exactly one remote mode. It is never run by CI or an agent.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = path => readFileSync(path, 'utf8');
const owner = read('scripts/customer-budget-guarded-install.ps1');
const reference = read('scripts/custom-quote-guarded-incremental.ps1');
const app = read('Bliss.Api/Program.cs');
const command = read('Bliss.Api/Runtime/MigrationCommand.cs');
const store = read('Bliss.Api/Operations/CustomerBudgetStatements.cs');

for (const exact of [
  'BLISS_CUSTOMER_BUDGET_RECOVERY_MANIFEST_SHA256',
  'BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST',
  'BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME',
  'BLISS-CUSTOMER-BUDGET-CURRENT-RECOVERY-VERIFIED',
  'alpha-bliss-pg18-recovery/v1',
  'Get-FileHash -LiteralPath $archivePath -Algorithm SHA256',
  'Get-Command railway.cmd',
  'set -euo pipefail',
  'exec /usr/local/bin/bliss-railway-entrypoint --migrate --customer-budget-statements',
  'CUSTOMER_BUDGET_STATEMENTS_SCHEMA=PASS',
  'CUSTOMER_BUDGET_STATEMENTS_SCHEMA=ALREADY_PRESENT_VERIFIED',
  'CUSTOMER_BUDGET_EF_MIGRATIONS=UNCHANGED',
  'CUSTOMER_BUDGET_QUOTE_ISSUANCE_AND_PAYMENTS=UNCHANGED_DISABLED',
  'CUSTOMER_BUDGET_EXISTING_RECORDS=UNCHANGED'
]) assert.ok(owner.includes(exact), 'owner script requires ' + exact);

assert.match(owner, /\$captured -lt \$now\.AddHours\(-6\)/);
assert.match(owner, /\$raw = @\(& \$railway\.Source ssh -p \$project -s bliss-bot -e production -- bash -c \$runner 2>&1\)/);
// Exactly one remote command, and it is the one-table mode: never a bare --migrate or another mode.
assert.equal((owner.match(/bliss-railway-entrypoint/g) || []).length, 1);
assert.doesNotMatch(owner, /--migrate\s*$/m);
for (const other of ['--custom-quote-incremental', '--custom-quote-rollback', '--gemini-engineering-incremental',
  '--creator-industry-incremental', '--task4-creator-incremental', '--initial-install-empty-hosted-db', '--economics-reference-market'])
  assert.ok(!owner.includes(other), 'owner script must not invoke ' + other);
assert.ok(!/CUSTOM_QUOTE|custom-quote-incremental/.test(owner.replace('custom-quote path', '')), 'no custom-quote marker leaks');

// Recovery validation identical to the reviewed custom-quote script (only marker prefix, phrase and variable differ).
const normalize = text => text.replace(/\r\n/g, '\n')
  .replace(/CUSTOMER_BUDGET_STATEMENTS_SCHEMA|CUSTOM_QUOTE_SCHEMA/g, 'X_SCHEMA')
  .replace(/CUSTOMER_BUDGET_|CUSTOM_QUOTE_/g, 'X_')
  .replace(/BLISS-CUSTOMER-BUDGET-CURRENT-RECOVERY-VERIFIED|BLISS-CUSTOM-QUOTE-CURRENT-RECOVERY-VERIFIED/g, 'X_ACK')
  .split('\n');
const validation = lines => lines.slice(lines.findIndex(l => l.includes('$ErrorActionPreference = ')), lines.findIndex(l => l.includes('$remote = @')));
assert.deepEqual(validation(normalize(owner)), validation(normalize(reference)));
// The remote identity guard is the same as well.
const remote = lines => lines.slice(lines.findIndex(l => l.includes('$remote = @')), lines.findIndex(l => l.includes('export ')));
assert.deepEqual(remote(normalize(owner)), remote(normalize(reference)));

// Application side: exact two-argument mode, restricted-preview exception, own recovery variable, fixed markers, and a
// one-table, append-only, additive installer (no EF migrator, no other object).
assert.ok(command.includes('"--customer-budget-statements"'));
assert.ok(command.includes('args.Length == 2 && args.Contains(Argument, StringComparer.Ordinal)'));
assert.ok(app.includes('BLISS_CUSTOMER_BUDGET_RECOVERY_MANIFEST_SHA256'));
assert.ok(app.includes('&& !economicsReferenceMarket && !customerBudgetStatements)'));
assert.ok(app.includes('const string prefix = "CUSTOMER_BUDGET_STATEMENTS_SCHEMA";'));
assert.ok(app.includes('"=ALREADY_PRESENT_VERIFIED"') && app.includes('"=REFUSED_OR_NOT_VERIFIED"'));
assert.ok(!store.includes('IMigrator') && !store.includes('Database.Migrate'), 'the installer never uses the EF migrator');
assert.ok(store.includes("customer_budget_statements is append-only"));
assert.ok(!/\b(DROP|ALTER|TRUNCATE|DELETE|UPDATE)\s+(TABLE|FROM)?\s*(public|commercial)\.(?!customer_budget_statements)/i.test(store),
  'no statement touches another object');
console.log('customer budget guarded install contract: PASS');
